// 復号面のサンプリングに使う埋め込み HLSL を、実行時のコンパイル用に読み込む。
using System.IO;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Shaders
{
    internal static class D3D11CanonicalShaderBytecode
    {
        private const string ResourcePrefix =
            "YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Shaders.";

        internal static string LoadSource(string fileName)
        {
            using var resource = typeof(D3D11CanonicalShaderBytecode).Assembly
                .GetManifestResourceStream(ResourcePrefix + fileName)
                ?? throw new InvalidOperationException($"Embedded native sampler is missing: {fileName}");
            using var reader = new StreamReader(resource);
            return reader.ReadToEnd();
        }

    }
}
