cbuffer Constants : register(b0)
{
    float sdrWhiteNits;
    float transferMode;     // 0 = PQ (ST 2084), 1 = HLG (ARIB STD-B67)
    float colorRange;       // 0 = Limited (TV), 1 = Full (PC)
    float colorPrimaries;   // 0 = BT.2020, 1 = Display P3, 2 = Rec.709
};

Texture2D<float> YTexture : register(t0);
Texture2D<float2> UVTexture : register(t1);
RWTexture2D<float4> OutputTexture : register(u0);
SamplerState LinearClampSampler : register(s0);

static const float PQ_M1 = 0.1593017578125;
static const float PQ_M2 = 78.84375;
static const float PQ_C1 = 0.8359375;
static const float PQ_C2 = 18.8515625;
static const float PQ_C3 = 18.6875;

static const float P010Scale = 65535.0 / 64.0;

float HlgInverseOetf(float e)
{
    const float a = 0.17883277;
    const float b = 0.28466892;
    const float c = 0.55991073;
    e = saturate(e);
    if (e <= 0.5)
        return (e * e) / 3.0;
    return (exp((e - c) / a) + b) / 12.0;
}

float PqToLinearNits(float pq)
{
    float n = saturate(pq);
    if (n <= 0.0)
        return 0.0;
    float n_m2 = pow(n, 1.0 / PQ_M2);
    float num = max(n_m2 - PQ_C1, 0.0);
    float den = max(PQ_C2 - PQ_C3 * n_m2, 0.000001);
    return pow(num / den, 1.0 / PQ_M1) * 10000.0;
}

float SrgbEncodeChannel(float x)
{
    float ax = abs(x);
    float enc = (ax <= 0.0031308)
        ? 12.92 * ax
        : 1.055 * pow(ax, 1.0 / 2.4) - 0.055;
    return (x < 0.0) ? -enc : enc;
}

float3 LinearToPipelineSrgb(float3 c)
{
    return float3(
        SrgbEncodeChannel(c.r),
        SrgbEncodeChannel(c.g),
        SrgbEncodeChannel(c.b));
}

float3 BT2020ToRec709(float3 c)
{
    float3x3 m = float3x3(
         1.6604910, -0.5876411, -0.0728499,
        -0.1245505,  1.1328999, -0.0083494,
        -0.0181508, -0.1005789,  1.1187297
    );
    return mul(m, c);
}

float3 DisplayP3ToRec709(float3 c)
{
    float3x3 m = float3x3(
         1.2249401, -0.2249401,  0.0000000,
        -0.0420569,  1.0420569,  0.0000000,
        -0.0196376, -0.0786361,  1.0982737
    );
    return mul(m, c);
}

[numthreads(8,8,1)]
void main(uint3 id : SV_DispatchThreadID)
{
    uint w, h;
    YTexture.GetDimensions(w, h);
    if (id.x >= w || id.y >= h) return;

    float yStored = YTexture.Load(int3(id.xy, 0));
    float2 uvCoord = (float2(id.xy) + 0.5) / float2(w, h);
    float2 uvStored = UVTexture.SampleLevel(LinearClampSampler, uvCoord, 0);

    float y10 = yStored * P010Scale;
    float cb10 = uvStored.x * P010Scale;
    float cr10 = uvStored.y * P010Scale;

    float y;
    float cb;
    float cr;
    if (colorRange > 0.5)
    {
        y = saturate(y10 / 1023.0);
        cb = (cb10 - 512.0) / 1023.0;
        cr = (cr10 - 512.0) / 1023.0;
    }
    else
    {
        y = saturate((y10 - 64.0) / 876.0);
        cb = (cb10 - 512.0) / 896.0;
        cr = (cr10 - 512.0) / 896.0;
    }

    float3 rgbSignal;
    if (colorPrimaries < 0.5)
    {
        // BT.2020 NCL
        rgbSignal.r = y + 1.474600 * cr;
        rgbSignal.g = y - 0.164553 * cb - 0.571353 * cr;
        rgbSignal.b = y + 1.881400 * cb;
    }
    else
    {
        // Rec.709 / Display P3 YCbCr
        rgbSignal.r = y + 1.574800 * cr;
        rgbSignal.g = y - 0.187324 * cb - 0.468124 * cr;
        rgbSignal.b = y + 1.855600 * cb;
    }
    rgbSignal = saturate(rgbSignal);

    float3 linearRgb;
    if (transferMode < 0.5)
    {
        linearRgb = float3(
            PqToLinearNits(rgbSignal.r),
            PqToLinearNits(rgbSignal.g),
            PqToLinearNits(rgbSignal.b)) / max(1.0, sdrWhiteNits);
    }
    else
    {
        linearRgb = float3(
            HlgInverseOetf(rgbSignal.r),
            HlgInverseOetf(rgbSignal.g),
            HlgInverseOetf(rgbSignal.b));
        linearRgb *= 1000.0 / max(1.0, sdrWhiteNits);
    }

    if (colorPrimaries < 0.5)
        linearRgb = BT2020ToRec709(linearRgb);
    else if (colorPrimaries < 1.5)
        linearRgb = DisplayP3ToRec709(linearRgb);

    float3 pipelineRgb = LinearToPipelineSrgb(linearRgb);
    OutputTexture[id.xy] = float4(pipelineRgb, 1.0);
}
