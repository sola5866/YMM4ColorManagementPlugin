// ICC の正規化符号値を TRC と行列で復号し、必要なら互換用 sRGB に変換する。
cbuffer IccDecodeConstants : register(b0)
{
    float4 MatrixRed, MatrixGreen, MatrixBlue;
    float4 RedA, RedB, GreenA, GreenB, BlueA, BlueB;
    float4 Options;
};

Texture2D<float4> CurveSamples : register(t1);

float ReadSample(uint index, uint channel)
{
    return CurveSamples.Load(int3(index % 256u, index / 256u, 0))[channel];
}

float DecodeCurve(float code, float4 first, float4 second, uint channel)
{
    code = saturate(code);
    uint mode = (uint)first.x;
    if (mode == 0u)
    {
        return code;
    }
    if (mode == 1u)
    {
        return pow(code, first.y);
    }
    if (mode == 2u)
    {
        uint last = (uint)first.y - 1u;
        float position = code * last;
        uint index = min((uint)position, last - 1u);
        return lerp(ReadSample(index, channel), ReadSample(index + 1u, channel), position - index);
    }

    // 曲線の前半は定数または直線。浮動小数点の丸めで累乗の底が負にならないようにする。
    if (code < second.y)
    {
        return second.x * code + second.w;
    }
    return pow(max(first.z * code + first.w, 0.0), first.y) + second.z;
}

float EncodeSrgb(float value)
{
    value = saturate(value);
    return value <= 0.0031308 ? 12.92 * value : 1.055 * pow(value, 1.0 / 2.4) - 0.055;
}

uint Ymm4EncodingApply(float4 source, out float4 result)
{
    float alpha = Options.x != 0.0 ? 1.0 : source.a;
    if (alpha <= 0.0)
    {
        result = 0.0;
        return 0u;
    }

    float3 code = source.rgb / alpha;
    float3 rgb = float3(DecodeCurve(code.r, RedA, RedB, 0u),
        DecodeCurve(code.g, GreenA, GreenB, 1u), DecodeCurve(code.b, BlueA, BlueB, 2u));
    rgb = float3(dot(MatrixRed.xyz, rgb), dot(MatrixGreen.xyz, rgb), dot(MatrixBlue.xyz, rgb));
    if (Options.y != 0.0)
    {
        rgb = float3(EncodeSrgb(rgb.r), EncodeSrgb(rgb.g), EncodeSrgb(rgb.b));
    }

    result = float4(rgb * alpha, alpha);
    return 0u;
}
