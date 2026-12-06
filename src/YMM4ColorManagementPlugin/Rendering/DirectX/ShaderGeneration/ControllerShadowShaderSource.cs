namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    // 最終画素の薄い影を取り除く工程と、表示用の背景へ影を合成する工程のシェーダーを保持する。
    internal static class ControllerShadowShaderSource
    {
        // 入力は最終の画素グリッドへ変換済みで、フィルターも適用されている。
        internal const string Cutoff = """
Texture2D InputTexture : register(t0);
SamplerState InputSampler : register(s0);
float4 main(float4 pos : SV_POSITION, float4 scene : SCENE_POSITION, float4 uv : TEXCOORD0) : SV_Target
{

    float4 shadow = InputTexture.Sample(InputSampler, uv.xy);
    if (isfinite(shadow.a) && abs(shadow.a) <= (1.0 / 65536.0)) return float4(0,0,0,0);
    return shadow;
}
""";
        // FXC は既定の浮動小数点最適化で isnan を取り除く場合がある。
        // シーンは表示先の画素グリッドに配置してサンプル済み。
        // シーンへコントローラー表示を重ねる前に、FP16 専用の格納規則を適用する。
        // 合成の演算に入る前に、最終サンプルそのものへ方針を適用する。
        internal const string Multiply = """
Texture2D Shadow : register(t0);
Texture2D Background : register(t1);
SamplerState ShadowSampler : register(s0);
SamplerState BackgroundSampler : register(s1);

float DisplayComponent(float value, float lower, float upper)
{

    uint bits = asuint(value);
    uint magnitude = bits & 0x7fffffffu;
    if (magnitude < 0x7f800000u) return value;
    if (magnitude > 0x7f800000u) return 0.0;
    return (bits & 0x80000000u) != 0u ? lower : upper;
}

float4 main(float4 pos : SV_POSITION, float4 scene : SCENE_POSITION, float4 uv0 : TEXCOORD0, float4 uv1 : TEXCOORD1) : SV_Target
{
    float4 s = Shadow.Sample(ShadowSampler, uv0.xy);
    float4 d = Background.Sample(BackgroundSampler, uv1.xy);


    d = float4(DisplayComponent(d.r, -65504.0, 65504.0),
               DisplayComponent(d.g, -65504.0, 65504.0),
               DisplayComponent(d.b, -65504.0, 65504.0),
               DisplayComponent(d.a, 0.0, 1.0));

    if (isfinite(s.a) && abs(s.a) <= (1.0 / 65536.0)) return d;
    return float4(s.rgb*d.rgb + s.rgb*(1-d.a) + d.rgb*(1-s.a), s.a+d.a-s.a*d.a);
}
""";
    }
}
