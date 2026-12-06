// SDR -> HDR inverse tone-mapping highlight expander.
// Expands high-luminance SDR pixels (> threshold) up toward PeakBoost * SDR_white cleanly
// without boosting darks, midtones, or skin tones.
cbuffer Constants : register(b0)
{
    float peakBoost;       // >= 1.0 (e.g. 2.0 = 2x SDR white)
    float threshold;       // 0.05..0.99 (e.g. 0.65)
    float knee;            // 0.0..1.0 soft exponent factor
    float saturationBoost; // 0.5..2.0
};

Texture2D<float4> InputTexture : register(t0);

SamplerState InputSampler : register(s0)
{
    Filter = MIN_MAG_MIP_LINEAR;
    AddressU = CLAMP;
    AddressV = CLAMP;
};

float ExtendedSrgbToLinear(float x)
{
    float ax = abs(x);
    float lin = (ax <= 0.04045)
        ? ax / 12.92
        : pow((ax + 0.055) / 1.055, 2.4);
    return (x < 0.0) ? -lin : lin;
}

float ExtendedSrgbEncode(float x)
{
    float ax = abs(x);
    float enc = (ax <= 0.0031308)
        ? 12.92 * ax
        : 1.055 * pow(ax, 1.0 / 2.4) - 0.055;
    return (x < 0.0) ? -enc : enc;
}

float Rec709Luminance(float3 c)
{
    return dot(c, float3(0.2126, 0.7152, 0.0722));
}

float4 main(
    float4 pos : SV_POSITION,
    float4 posScene : SCENE_POSITION,
    float4 uv0 : TEXCOORD0
) : SV_Target
{
    float4 src = InputTexture.Sample(InputSampler, uv0.xy);
    float a = saturate(src.a);
    if (a <= 0.000001)
        return float4(0.0, 0.0, 0.0, 0.0);

    float3 srgb = src.rgb / a;
    float3 lin = float3(
        ExtendedSrgbToLinear(srgb.r),
        ExtendedSrgbToLinear(srgb.g),
        ExtendedSrgbToLinear(srgb.b)
    );

    float y = max(0.0, Rec709Luminance(lin));
    float thresh = clamp(threshold, 0.05, 0.99);
    float safeBoost = max(1.0, peakBoost);

    if (y > thresh && safeBoost > 1.0001)
    {
        float t = saturate((y - thresh) / max(1.0 - thresh, 0.001));
        float exponent = lerp(1.2, 3.2, saturate(knee));
        float r = pow(t, exponent);
        float gain = 1.0 + (safeBoost - 1.0) * r;
        lin *= gain;

        float yOut = max(0.0, Rec709Luminance(lin));
        float sat = lerp(1.0, max(0.0, saturationBoost), r);
        lin = max(lerp(float3(yOut, yOut, yOut), lin, sat), 0.0.xxx);
    }

    float3 outRgb = float3(
        ExtendedSrgbEncode(lin.r),
        ExtendedSrgbEncode(lin.g),
        ExtendedSrgbEncode(lin.b)
    );

    return float4(outRgb * a, a);
}
