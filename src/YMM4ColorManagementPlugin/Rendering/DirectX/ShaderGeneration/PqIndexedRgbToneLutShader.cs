namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    internal static class PqIndexedRgbToneLutShader
    {
        // マッピングシェーダーの仮数・指数の補助処理を使い、有限の乗算済み成分を
        // peak * alpha で制限してからアルファ乗算を戻す。
        internal const string Source = """
Texture3D<float4> CstToneLutTexture : register(t2);
SamplerState CstToneLutSampler : register(s0);

float CstLutPq(float relativeTo10000)
{
    float p = pow(relativeTo10000, 2610.0 / 16384.0);
    return pow((3424.0 / 4096.0 + (2413.0 / 128.0) * p) /
               (1.0 + (2392.0 / 128.0) * p), 2523.0 / 32.0);
}

float CstLutFraction(float component, float2 limit)
{
    uint bits = asuint(component);
    if ((bits & 0x80000000u) != 0 || bits == 0) return 0;
    float2 v = Parts(component);
    if (AtLeastParts(v, limit)) return 1;
    return Result(Div(v, limit));
}

float4 CstLutMap(float4 c, float peak, float white)
{
    if ((asuint(c.a) & 0x7fffffffu) == 0) return 0;
    float2 alpha = Parts(c.a);
    float2 limit = Mul(Parts(peak), alpha);
    float3 fractions = float3(CstLutFraction(c.r, limit), CstLutFraction(c.g, limit), CstLutFraction(c.b, limit));
    float relativePeak = peak / 100;
    float black = CstLutPq(0);
    float3 coords = float3(CstLutPq(fractions.r * relativePeak), CstLutPq(fractions.g * relativePeak),
                           CstLutPq(fractions.b * relativePeak));
    coords = saturate((coords - black) / (CstLutPq(relativePeak) - black));
    uint width, height, depth;
    CstToneLutTexture.GetDimensions(width, height, depth);
    float3 rgb = CstToneLutTexture.SampleLevel(CstToneLutSampler, (coords * (width - 1) + 0.5) / width, 0).rgb;
    float2 scale = Mul(Parts(white), alpha);
    return float4(Result(Mul(Parts(rgb.r), scale)), Result(Mul(Parts(rgb.g), scale)), Result(Mul(Parts(rgb.b), scale)), c.a);
}
""";
    }
}
