cbuffer Constants : register(b0)
{
    float exposure;
    float gamma;
    float contrast;
    float saturation;
    float maxLuminanceNits; // <= 0: disabled
    float highlightRolloff; // 0..1
    float temperature;      // -100..+100
    float sdrWhiteNits;     // e.g. 200.0
};

Texture2D<float4> InputTexture : register(t0);

SamplerState InputSampler : register(s0)
{
    Filter = MIN_MAG_MIP_LINEAR;
    AddressU = CLAMP;
    AddressV = CLAMP;
};

float GetLuma(float3 c)
{
    return dot(c, float3(0.2126, 0.7152, 0.0722));
}

float3 SignPreservingPow(float3 c, float expVal)
{
    float3 ac = max(abs(c), 0.000001);
    float3 p = pow(ac, expVal);
    return float3(
        c.r < 0.0 ? -p.r : p.r,
        c.g < 0.0 ? -p.g : p.g,
        c.b < 0.0 ? -p.b : p.b
    );
}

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

float3 GamutCompressRec709(float3 c)
{
    float y = GetLuma(c);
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

    // Un-premultiply before color math, then re-premultiply afterwards.
    float3 rgb = src.rgb / a;

    // Exposure: 2^EV.
    rgb *= exp2(exposure);

    // Saturation around Rec.709 luminance.
    float luma = GetLuma(rgb);
    rgb = lerp(float3(luma, luma, luma), rgb, saturation);

    // Contrast around 0.5 pivot.
    float contrastOffset = (1.0 - contrast) * 0.5;
    rgb = rgb * contrast + contrastOffset;

    // Sign-preserving gamma for wide-gamut scRGB compatibility.
    float safeGamma = max(gamma, 0.1);
    rgb = SignPreservingPow(rgb, 1.0 / safeGamma);

    // Optional HDR-specific temperature, soft-knee roll-off, and peak nit limiter in linear space.
    if (abs(temperature) > 0.001 || maxLuminanceNits > 0.0 || highlightRolloff > 0.001)
    {
        float3 lin = float3(
            ExtendedSrgbToLinear(rgb.r),
            ExtendedSrgbToLinear(rgb.g),
            ExtendedSrgbToLinear(rgb.b)
        );

        if (abs(temperature) > 0.001)
        {
            float t = clamp(temperature / 100.0, -1.0, 1.0);
            float yBefore = max(0.0, GetLuma(lin));
            lin *= float3(1.0 + 0.25 * t, 1.0 - 0.03 * abs(t), 1.0 - 0.25 * t);
            float yAfter = max(1e-6, GetLuma(lin));
            if (yBefore > 1e-6)
                lin *= (yBefore / yAfter);
        }

        if (maxLuminanceNits > 0.0 || highlightRolloff > 0.001)
        {
            float safeSdrWhite = max(1.0, sdrWhiteNits);
            float effectiveMaxNits = (maxLuminanceNits > 0.0) ? max(maxLuminanceNits, safeSdrWhite) : 1000.0;
            float limitScale = effectiveMaxNits / safeSdrWhite;
            float kneeFrac = (highlightRolloff > 0.001) ? lerp(0.85, 0.45, saturate(highlightRolloff)) : 0.90;
            float kneeStart = limitScale * kneeFrac;
            float head = max(limitScale - kneeStart, 1e-4);

            float3 bt2020 = max(Rec709ToBt2020(lin), 0.0.xxx);
            if (bt2020.r > kneeStart) { float d = bt2020.r - kneeStart; bt2020.r = kneeStart + head * (d / (d + head)); }
            if (bt2020.g > kneeStart) { float d = bt2020.g - kneeStart; bt2020.g = kneeStart + head * (d / (d + head)); }
            if (bt2020.b > kneeStart) { float d = bt2020.b - kneeStart; bt2020.b = kneeStart + head * (d / (d + head)); }
            lin = GamutCompressRec709(Bt2020ToRec709(bt2020));
        }

        rgb = float3(
            ExtendedSrgbEncode(lin.r),
            ExtendedSrgbEncode(lin.g),
            ExtendedSrgbEncode(lin.b)
        );
    }

    return float4(rgb * a, a);
}
