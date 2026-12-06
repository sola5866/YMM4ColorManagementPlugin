namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    // 単体の数値変換に使う固定シェーダー。定数の順序は ColorSpaceTransformShader の定数バッファーと共有する。
    internal static class AnalyticTransformShaderSource
    {
        // 規格どおりの ST 2084 曲線は [0, 1] に適用する。範囲を制限しない浮動小数点処理では、
        // 負の領域は奇関数として延長し、1 を超える領域は端点の接線で延長する。
        // これにより符号化ビューとの往復で作業 RGB が意図せずクリップされない。
        public const string Source = """
Texture2D InputTexture : register(t0);
SamplerState InputSampler : register(s0);
Texture2D CanonicalInputTexture : register(t1);
SamplerState CanonicalInputSampler : register(s1);

cbuffer Constants : register(b0)
{
    float SourceCurve;
    float DestinationCurve;
    float SourceGamma;
    float DestinationGamma;
    float SourceScale;
    float DestinationScale;
    float ToneMapping;
    float GamutMapping;
    float M11;
    float M12;
    float M13;
    float M21;
    float M22;
    float M23;
    float M31;
    float M32;
    float M33;
    float P11;
    float P12;
    float P13;
    float P21;
    float P22;
    float P23;
    float P31;
    float P32;
    float P33;
    float MappingPeakScale;
    float SourceHlgGamma;
    float DestinationHlgGamma;
    float FailClosed;
    float PassThrough;
    float Padding;
};

float signedPow(float value, float exponent)
{
    return sign(value) * pow(abs(value), exponent);
}

float decodePqUnit(float value)
{
    const float m1 = 2610.0 / 16384.0;
    const float m2 = 2523.0 / 32.0;
    const float c1 = 3424.0 / 4096.0;
    const float c2 = 2413.0 / 128.0;
    const float c3 = 2392.0 / 128.0;
    float p = pow(value, 1.0 / m2);
    return pow(max(p - c1, 0.0) / max(c2 - c3 * p, 0.0000001), 1.0 / m1);
}

float encodePqUnit(float value)
{
    const float m1 = 2610.0 / 16384.0;
    const float m2 = 2523.0 / 32.0;
    const float c1 = 3424.0 / 4096.0;
    const float c2 = 2413.0 / 128.0;
    const float c3 = 2392.0 / 128.0;
    float p = pow(value, m1);
    return pow((c1 + c2 * p) / (1.0 + c3 * p), m2);
}




float decodePq(float value)
{
    const float endpointSlope = 0.1046662331;
    float magnitude = abs(value);
    float decoded = magnitude <= 1.0
        ? decodePqUnit(magnitude)
        : 1.0 + (magnitude - 1.0) / endpointSlope;
    return sign(value) * decoded;
}

float encodePq(float value)
{
    const float endpointSlope = 0.1046662331;
    float magnitude = abs(value);
    float encoded = magnitude <= 1.0
        ? encodePqUnit(magnitude)
        : 1.0 + (magnitude - 1.0) * endpointSlope;
    return sign(value) * encoded;
}

float decodeHlg(float value)
{
    const float a = 0.17883277;
    const float b = 0.28466892;
    const float c = 0.55991073;
    float magnitude = abs(value);
    float endpoint = (exp((1.0 - c) / a) + b) / 12.0;
    float slope = exp((1.0 - c) / a) / (12.0 * a);
    float decoded = magnitude > 1.0 ? endpoint + (magnitude - 1.0) * slope
        : magnitude <= 0.5 ? magnitude * magnitude / 3.0 : (exp((magnitude - c) / a) + b) / 12.0;
    return sign(value) * decoded;
}

float encodeHlg(float value)
{
    const float a = 0.17883277;
    const float b = 0.28466892;
    const float c = 0.55991073;
    float magnitude = abs(value);
    float endpoint = (exp((1.0 - c) / a) + b) / 12.0;
    float slope = exp((1.0 - c) / a) / (12.0 * a);
    float encoded = magnitude > endpoint ? 1.0 + (magnitude - endpoint) / slope
        : magnitude <= (1.0 / 12.0) ? sqrt(3.0 * magnitude) : a * log(12.0 * magnitude - b) + c;
    return sign(value) * encoded;
}

float decodeChannel(float value, float curve, float gamma, float hlgGamma)
{
    if (curve < 0.5) return value;
    if (curve < 1.5) return abs(value) < 0.081 ? value / 4.5 : sign(value) * pow((abs(value) + 0.099) / 1.099, 1.0 / 0.45);
    if (curve < 2.5) return abs(value) <= 0.04045 ? value / 12.92 : sign(value) * pow((abs(value) + 0.055) / 1.055, 2.4);
    if (curve < 3.5) return signedPow(value, gamma);
    if (curve < 4.5) return decodePq(value);
    return value;
}

float encodeChannel(float value, float curve, float gamma, float hlgGamma)
{
    if (curve < 0.5) return value;
    if (curve < 1.5) return abs(value) < 0.018 ? 4.5 * value : sign(value) * (1.099 * pow(abs(value), 0.45) - 0.099);
    if (curve < 2.5) return abs(value) <= 0.0031308 ? 12.92 * value : sign(value) * (1.055 * pow(abs(value), 1.0 / 2.4) - 0.055);
    if (curve < 3.5) return signedPow(value, 1.0 / gamma);
    if (curve < 4.5) return encodePq(value);
    return value;
}

float3 decodeRgb(float3 encoded, float curve, float gamma, float hlgGamma)
{
    if (curve < 4.5) return float3(
        decodeChannel(encoded.r, curve, gamma, hlgGamma),
        decodeChannel(encoded.g, curve, gamma, hlgGamma),
        decodeChannel(encoded.b, curve, gamma, hlgGamma));
    float3 scene = float3(decodeHlg(encoded.r), decodeHlg(encoded.g), decodeHlg(encoded.b));
    float sceneLuma = dot(abs(scene), float3(0.2627, 0.6780, 0.0593));
    float ootf = sceneLuma == 0.0 ? 1.0 : pow(abs(sceneLuma), hlgGamma - 1.0);
    return scene * ootf;
}

float3 encodeRgb(float3 linearRgb, float curve, float gamma, float hlgGamma)
{
    if (curve < 4.5) return float3(
        encodeChannel(linearRgb.r, curve, gamma, hlgGamma),
        encodeChannel(linearRgb.g, curve, gamma, hlgGamma),
        encodeChannel(linearRgb.b, curve, gamma, hlgGamma));
    float displayLuma = dot(abs(linearRgb), float3(0.2627, 0.6780, 0.0593));
    float inverseOotf = displayLuma == 0.0 ? 1.0 : pow(abs(displayLuma), 1.0 / hlgGamma - 1.0);
    float3 scene = linearRgb * inverseOotf;
    return float3(encodeHlg(scene.r), encodeHlg(scene.g), encodeHlg(scene.b));
}

float4 main(
    float4 pos : SV_POSITION,
    float4 posScene : SCENE_POSITION,
    float4 uv0 : TEXCOORD0,
    float4 uv1 : TEXCOORD1) : SV_Target
{
    if (FailClosed > 0.5) return 0;
    if (PassThrough > 1.5) return CanonicalInputTexture.Sample(CanonicalInputSampler, uv1.xy);
    float4 c = InputTexture.Sample(InputSampler, uv0.xy);
    if (PassThrough > 0.5) return c;
    float alpha = saturate(c.a);
    if (alpha == 0.0) return 0;
    float3 encoded = c.rgb / alpha;
    float3 linearRgb = decodeRgb(encoded, SourceCurve, SourceGamma, SourceHlgGamma) * SourceScale;
    if (ToneMapping > 0.5) linearRgb = clamp(linearRgb, 0.0, MappingPeakScale);
    float3 converted = float3(
        M11 * linearRgb.r + M12 * linearRgb.g + M13 * linearRgb.b,
        M21 * linearRgb.r + M22 * linearRgb.g + M23 * linearRgb.b,
        M31 * linearRgb.r + M32 * linearRgb.g + M33 * linearRgb.b);
    if (GamutMapping > 0.5) converted = clamp(converted, 0.0, MappingPeakScale);
    converted = float3(
        P11 * converted.r + P12 * converted.g + P13 * converted.b,
        P21 * converted.r + P22 * converted.g + P23 * converted.b,
        P31 * converted.r + P32 * converted.g + P33 * converted.b);
    converted /= DestinationScale;
    float3 output = encodeRgb(converted, DestinationCurve, DestinationGamma, DestinationHlgGamma);
    return float4(output * alpha, alpha);
}
""";
    }
}
