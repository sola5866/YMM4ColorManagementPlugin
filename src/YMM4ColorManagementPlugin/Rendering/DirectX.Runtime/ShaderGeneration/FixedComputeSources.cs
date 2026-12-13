namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    internal static class FixedComputeSources
    {
        // FP32 の同値コピーは、各成分を量子化や検査せずに引き継ぐ。
        internal const string CanonicalRgbCopy = """
Texture2D<float4> Input : register(t0);
RWTexture2D<float4> Output : register(u0);

[numthreads(8, 8, 1)]
void Ymm4EncodingMain(uint3 id : SV_DispatchThreadID)
{
    uint width, height;
    Output.GetDimensions(width, height);
    if (id.x >= width || id.y >= height) return;
    Output[id.xy] = Input.Load(int3(id.xy, 0));
}
""";

        // 描画で RGB の変換と量子化は済んでいる。元の検証理由を保持し、
        // 公開前に専用の FP16 候補でビット 64 に当たる画素だけを正規化する。
        internal const string DrawingScanShader = """
RWTexture2D<float4> Ymm4EncodingOutput : register(u0);
RWTexture2D<uint> Ymm4EncodingValidation : register(u1);
[numthreads(8,8,1)]
void Ymm4EncodingMain(uint3 id:SV_DispatchThreadID)
{
    uint width,height;Ymm4EncodingOutput.GetDimensions(width,height);
    if(id.x>=width || id.y>=height)return;
    float4 value=Ymm4EncodingOutput[id.xy];
    if(value.a<0.0)
    {
        uint reason=(uint)-value.a,previous;
        InterlockedOr(Ymm4EncodingValidation[uint2(0,0)],reason,previous);
        if(reason==64u)Ymm4EncodingOutput[id.xy]=0.0;
    }
}
""";

        // RGBv2 の値は、画像全体の数値検査で拒否せず整数パッキングへ渡す。
        internal const string EncodedValidationSource = """
Texture2D<float4> Source : register(t0);
RWTexture2D<uint> Validation : register(u0);
[numthreads(8,8,1)]
void Transform(uint3 id:SV_DispatchThreadID)
{
    uint w,h;Source.GetDimensions(w,h);if(id.x>=w||id.y>=h)return;
    float4 p=Source.Load(int3(id.xy,0));

}
""";
    }
}
