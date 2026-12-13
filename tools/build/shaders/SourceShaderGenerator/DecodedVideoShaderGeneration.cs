using System.IO;
using System.Resources;
using System.Text;
using Vortice.D3DCompiler;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Shaders;

namespace YMM4ColorManagementPlugin.SourceShaderGenerator
{
    internal static class DecodedVideoShaderGeneration
    {
        private const string EntryPoint = "Ymm4EncodingMain";
        private const string Profile = "cs_5_0";

        internal static void Write(string shaderDirectory, string output)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            var temporary = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var writer = new ResourceWriter(temporary))
                {
                    WriteDecodedShaders(writer, shaderDirectory);
                    writer.Generate();
                }

                File.Move(temporary, output, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }

        private static void WriteDecodedShaders(ResourceWriter writer, string directory)
        {
            string Read(string relative) => File.ReadAllText(Path.Combine(directory, relative));

            var constants = Read("ShaderConstants.hlsli");
            var codes = Read("SampleCodes.hlsli");
            var chroma = Read("ChromaCoordinates.hlsli");
            var yuv = Read("ReconstructDecodedYuv.hlsli");
            var rgb = Read("RangeExpansion.hlsli");
            var semiPlanar = string.Join('\n', constants, codes, chroma, yuv, Read("SemiPlanarYuv.hlsl"));
            var packedYuv = string.Join('\n', constants, codes, yuv, Read("PackedYuv.hlsl"));
            var packedRgb = string.Join('\n', constants, codes, rgb, Read("PackedRgb.hlsl"));
            var planarYuv = string.Join('\n', constants, chroma, yuv, Read("PlanarYuv.hlsl"));
            var planarRgb = string.Join('\n', constants, rgb, Read("PlanarRgb.hlsl"));
            var entry = Read("ReconstructOpaqueSourceRgb.hlsli");
            const string YuvReconstruction = "#define Ymm4ReconstructSourceRgb Ymm4ReconstructDecodedYuv";
            const string RgbReconstruction = "#define Ymm4ReconstructSourceRgb ExpandRgbRange";
            const string StraightAlpha = "#define YMM4_STRAIGHT_ALPHA";

            Add(VideoInputShaderKey.DecodedSemiPlanar, string.Join('\n', semiPlanar, YuvReconstruction, entry));
            Add(VideoInputShaderKey.DecodedPackedYuv, string.Join('\n', packedYuv, YuvReconstruction, entry));
            Add(VideoInputShaderKey.DecodedPackedRgb, string.Join('\n', packedRgb, RgbReconstruction, StraightAlpha, entry));
            Add(VideoInputShaderKey.DecodedPlanarYuv, string.Join('\n', planarYuv, YuvReconstruction, StraightAlpha, entry));
            Add(VideoInputShaderKey.DecodedPlanarRgb, string.Join('\n', planarRgb, RgbReconstruction, entry));

            void Add(string key, string source)
            {
                // 既存の実行時コンパイルと同じ UTF-8 入力、エントリー、プロファイルを渡す。
                var result = Compiler.Compile(Encoding.UTF8.GetBytes(source), null!, null!, EntryPoint,
                    "DecodedVideo.hlsl", Profile, out var blob, out var error);
                using (blob)
                using (error)
                {
                    if (result.Failure)
                    {
                        throw new InvalidDataException($"{key}: {(error is null ? result.Code.ToString() : Encoding.UTF8.GetString(error.AsBytes()).TrimEnd('\0'))}");
                    }

                    writer.AddResource(key, blob.AsBytes());
                }
            }
        }
    }
}
