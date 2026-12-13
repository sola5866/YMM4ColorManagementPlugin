namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.VideoOutput
{
    internal static class StandardVideoQuantizationShaderSource
    {
        // 0.5 は自動丸めで 127 になる場合があるため、書込み前に 128/255 に丸める。
        // 量子化でアルファだけが 0 になった画素の拡張 RGB 符号値も消す。
        internal const string Source = """
            Texture2D<float4> Input : register(t0);
            RWTexture2D<float4> Output : register(u0);
            [numthreads(8, 8, 1)]
            void Quantize(uint3 id : SV_DispatchThreadID)
            {
                uint width, height;
                Output.GetDimensions(width, height);
                if (id.x >= width || id.y >= height) return;
                float4 rounded = floor(saturate(Input.Load(int3(id.xy, 0))) * 255.0 + 0.5) / 255.0;
                Output[id.xy] = rounded.a == 0.0 ? 0.0 : rounded;
            }
            """;
    }
}
