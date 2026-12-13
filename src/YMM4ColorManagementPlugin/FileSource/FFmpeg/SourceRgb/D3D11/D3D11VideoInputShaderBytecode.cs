using System.Collections.Concurrent;
using System.Globalization;
using System.Resources;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Shaders
{
    internal static class D3D11VideoInputShaderBytecode
    {
        private static readonly ResourceManager Resources = new(
            "YMM4ColorManagementPlugin.FileSource.FFmpeg.DecodedVideoShaders", typeof(D3D11VideoInputShaderBytecode).Assembly);
        private static readonly ConcurrentDictionary<string, byte[]> Bytecode = new(StringComparer.Ordinal);

        // 作業領域はバイトコードの参照でシェーダーを識別するため、同じキーには同じ配列を返す。
        internal static byte[] Get(string key) => Bytecode.GetOrAdd(key, static name =>
            Resources.GetObject(name, CultureInfo.InvariantCulture) as byte[]
            ?? throw new InvalidOperationException($"Embedded video input shader is missing: {name}"));
    }
}
