// SDR (extended sRGB / Rec.709 transfer curve) -> linear scRGB,
// with optional real-time SDR tone-map preview and nit luminance heatmap modes.
cbuffer Constants : register(b0)
{
    float SdrWhiteScale;
    float PreviewMode;    // 0 = HDR, 1 = SDR ToneMap, 2 = Luminance Heatmap
    float ToneMapOp;      // 0 = BT.2390, 1 = SoftShoulder, 2 = Hable, 3 = ACES
    float SourcePeakNits; // e.g. 1000.0
    float ExposureEv;     // e.g. 0.0
    float3 _padding;
};

Texture2D<float4> InputTexture : register(t0);

SamplerState InputSampler : register(s0)
{
    Filter = MIN_MAG_MIP_LINEAR;
    AddressU = CLAMP;
    AddressV = CLAMP;
};

static const float PqM1 = 2610.0 / 16384.0;
static const float PqM2 = 2523.0 / 32.0;
static const float PqC1 = 3424.0 / 4096.0;
static const float PqC2 = 2413.0 / 128.0;
static const float PqC3 = 2392.0 / 128.0;

float ExtendedSrgbToLinear(float x)
{
    float ax = abs(x);
    float lin = (ax <= 0.04045)
        ? ax / 12.92
        : pow((ax + 0.055) / 1.055, 2.4);
    return (x < 0.0) ? -lin : lin;
}

float NitsToPq(float nits)
{
    float x = clamp(nits / 10000.0, 0.0, 1.0);
    if (x <= 0.0)
        return 0.0;
    float p = pow(x, PqM1);
    return clamp(pow((PqC1 + PqC2 * p) / (1.0 + PqC3 * p), PqM2), 0.0, 1.0);
}

float PqToNits(float pq)
{
    float n = clamp(pq, 0.0, 1.0);
    if (n <= 0.0)
        return 0.0;
    float nM2 = pow(n, 1.0 / PqM2);
    float num = max(nM2 - PqC1, 0.0);
    float den = max(PqC2 - PqC3 * nM2, 1e-6);
    return pow(num / den, 1.0 / PqM1) * 10000.0;
}

float Rec709Luminance(float3 c)
{
    return dot(c, float3(0.2126, 0.7152, 0.0722));
}

float3 GamutCompressRec709(float3 c)
{
    float y = Rec709Luminance(c);
    if (y <= 0.0)
        return 0.0.xxx;

    float minC = min(c.r, min(c.g, c.b));
    if (minC < 0.0)
    {
        float t = y / max(y - minC, 1e-6);
        c = lerp(float3(y, y, y), c, t);
    }

    return max(c, 0.0.xxx);
}

float3 Rec709ToBt2020(float3 c)
{
    return float3(
        0.6274040 * c.r + 0.3292820 * c.g + 0.0433136 * c.b,
        0.0690970 * c.r + 0.9195400 * c.g + 0.0113623 * c.b,
        0.0163910 * c.r + 0.0880130 * c.g + 0.8955950 * c.b
    );
}

float3 Bt2020ToRec709(float3 c)
{
    return float3(
        1.6604910 * c.r - 0.5876411 * c.g - 0.0728499 * c.b,
        -0.1245505 * c.r + 1.1328999 * c.g - 0.0083494 * c.b,
        -0.0181508 * c.r - 0.1005789 * c.g + 1.1187297 * c.b
    );
}

float HablePartial(float x)
{
    const float A = 0.15;
    const float B = 0.50;
    const float C = 0.10;
    const float D = 0.20;
    const float E = 0.02;
    const float F = 0.30;
    return ((x * (A * x + C * B) + D * E) / (x * (A * x + B) + D * F)) - (E / F);
}

float AcesCurve(float x)
{
    return (x * (2.51 * x + 0.03)) / (x * (2.43 * x + 0.59) + 0.14);
}

float ToneMapChannel(float xLinear, float safeSdrWhite, float safePeakNits)
{
    if (xLinear <= 0.0)
        return 0.0;

    float peakRatio = max(1.01, safePeakNits / safeSdrWhite);

    if (ToneMapOp > 0.5 && ToneMapOp < 1.5)
    {
        const float k = 0.80;
        const float h = 0.20;
        if (xLinear <= k)
            return xLinear;
        float d = xLinear - k;
        return clamp(k + h * (d / (d + h)), 0.0, 1.0);
    }
    else if (ToneMapOp >= 1.5 && ToneMapOp < 2.5)
    {
        const float bias = 2.0;
        float whiteScale = 1.0 / max(HablePartial(peakRatio * bias), 1e-6);
        return clamp(HablePartial(xLinear * bias) * whiteScale, 0.0, 1.0);
    }
    else if (ToneMapOp >= 2.5)
    {
        const float bias = 0.6;
        float whiteScale = 1.0 / max(AcesCurve(peakRatio * bias), 1e-6);
        return clamp(AcesCurve(xLinear * bias) * whiteScale, 0.0, 1.0);
    }
    else
    {
        float lw = NitsToPq(safePeakNits);
        float maxLum = NitsToPq(safeSdrWhite) / max(lw, 1e-6);
        float ks = clamp(1.5 * maxLum - 0.5, 0.0, 0.95);
        float e1 = NitsToPq(xLinear * safeSdrWhite) / max(lw, 1e-6);
        float e2;
        if (e1 <= ks)
        {
            e2 = e1;
        }
        else if (e1 >= 1.0)
        {
            e2 = maxLum;
        }
        else
        {
            float t = (e1 - ks) / max(1.0 - ks, 1e-6);
            float t2 = t * t;
            float t3 = t2 * t;
            e2 = (2.0 * t3 - 3.0 * t2 + 1.0) * ks
               + (t3 - 2.0 * t2 + t) * (1.0 - ks)
               + (-2.0 * t3 + 3.0 * t2) * maxLum;
        }
        return clamp(PqToNits(e2 * lw) / safeSdrWhite, 0.0, 1.0);
    }
}

float3 ComputeHeatmapSrgb(float nits, float safeSdrWhite)
{
    if (nits <= safeSdrWhite)
    {
        float v = saturate(nits / safeSdrWhite) * 0.45;
        return float3(v, v, v);
    }
    else if (nits <= 400.0)
    {
        float t = saturate((nits - safeSdrWhite) / max(400.0 - safeSdrWhite, 1.0));
        return lerp(float3(0.0, 0.72, 0.90), float3(0.05, 0.88, 0.28), t);
    }
    else if (nits <= 700.0)
    {
        float t = saturate((nits - 400.0) / 300.0);
        return lerp(float3(0.05, 0.88, 0.28), float3(1.0, 0.92, 0.05), t);
    }
    else if (nits <= 1000.0)
    {
        float t = saturate((nits - 700.0) / 300.0);
        return lerp(float3(1.0, 0.92, 0.05), float3(1.0, 0.45, 0.0), t);
    }
    else if (nits <= 4000.0)
    {
        float t = saturate((nits - 1000.0) / 3000.0);
        return lerp(float3(1.0, 0.12, 0.05), float3(0.95, 0.0, 0.85), t);
    }
    else
    {
        return float3(1.0, 0.80, 1.0);
    }
}

float4 main(
    float4 pos : SV_POSITION,
    float4 posScene : SCENE_POSITION,
    float4 uv0 : TEXCOORD0
) : SV_Target
{
    float4 src = InputTexture.Sample(InputSampler, uv0.xy);
    float a = saturate(src.a);

    float3 srgb = (a > 0.000001) ? src.rgb / a : 0.0.xxx;
    float3 linearRgb = float3(
        isfinite(srgb.r) ? ExtendedSrgbToLinear(srgb.r) : 0.0,
        isfinite(srgb.g) ? ExtendedSrgbToLinear(srgb.g) : 0.0,
        isfinite(srgb.b) ? ExtendedSrgbToLinear(srgb.b) : 0.0
    );

    if (PreviewMode >= 0.5 && PreviewMode < 1.5)
    {
        // Mode 1: Real-time SDR tone-map preview
        float exposureScale = exp2(clamp(ExposureEv, -4.0, 4.0));
        float3 exposed = linearRgb * exposureScale;
        float safeSdrWhite = max(1.0, max(0.01, SdrWhiteScale) * 80.0);
        float safePeakNits = max(SourcePeakNits, safeSdrWhite + 1.0);

        float3 bt2020 = max(Rec709ToBt2020(exposed), 0.0.xxx);
        float3 tm2020 = float3(
            ToneMapChannel(bt2020.r, safeSdrWhite, safePeakNits),
            ToneMapChannel(bt2020.g, safeSdrWhite, safePeakNits),
            ToneMapChannel(bt2020.b, safeSdrWhite, safePeakNits)
        );
        float3 mapped709 = saturate(GamutCompressRec709(Bt2020ToRec709(tm2020)));
        return float4(mapped709 * SdrWhiteScale * a, a);
    }
    else if (PreviewMode >= 1.5)
    {
        // Mode 2: False-color nit luminance heatmap
        float safeSdrWhite = max(1.0, max(0.01, SdrWhiteScale) * 80.0);
        float nits = max(0.0, Rec709Luminance(linearRgb)) * safeSdrWhite;
        float3 fcSrgb = ComputeHeatmapSrgb(nits, safeSdrWhite);
        float3 fcLin = float3(
            ExtendedSrgbToLinear(fcSrgb.r),
            ExtendedSrgbToLinear(fcSrgb.g),
            ExtendedSrgbToLinear(fcSrgb.b)
        );
        return float4(fcLin * SdrWhiteScale * a, a);
    }

    // Mode 0: Normal HDR scRGB preview
    return float4(linearRgb * SdrWhiteScale * a, a);
}
