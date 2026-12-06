using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Globalization;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    /// <summary>指定の範囲へ収めた不透明な出力を符号化するコンピュートシェーダーを組み立てます。出力方針と定数は呼び出し側が指定します。</summary>
    internal static class BoundedColorEncodingShaderSource
    {
        public static string Build(GpuEncodingProgram program, bool hdr, bool hlg, IReadOnlyList<double> lumaWeights,
            GpuEncodingProgram? inputDecoder = null, bool float32 = false, bool alreadyEncoded = false)
        {
            ArgumentNullException.ThrowIfNull(program);
            if (program.TableLayout is not null || !program.HasInverse || hlg != (program.Plan.Transfer.Hlg is not null)
                || new[] { program.Plan.Transfer.Red, program.Plan.Transfer.Green, program.Plan.Transfer.Blue }.Any(c => c.Kind != ChannelCurveKind.ScalarAst || !ReferenceEquals(c.EncodeAst, program.Plan.Transfer.Red.EncodeAst)))
            {
                throw new NotSupportedException("bounded-output-requires-shared-scalar-encoding");
            }

            string matrix = "float3x3(" + string.Join(',', program.Plan.CanonicalToRgb.Values.Select(v => v.ToString("R", CultureInfo.InvariantCulture))) + ")";
            if (lumaWeights.Count != 3 || lumaWeights.Any(v => !double.IsFinite(v) || v <= 0))
            {
                throw new ArgumentException("Invalid output luminance weights.", nameof(lumaWeights));
            }

            string weights = "float3(" + string.Join(',', lumaWeights.Select(v => v.ToString("R", CultureInfo.InvariantCulture))) + ")";
            // Writer からは D65 白色点の BT.709 または BT.2020 の出力定義が渡る。
            string encode = hlg
                ? $"float3 scene={program.FunctionPrefix}_hlg_inverse_ootf(n,{program.Plan.Transfer.Hlg!.PeakNits.ToString("R", CultureInfo.InvariantCulture)},{program.Plan.Transfer.Hlg!.SystemGamma.ToString("R", CultureInfo.InvariantCulture)});\n    float3 encoded={program.FunctionPrefix}_encode_scene(scene);"
                : $"float3 encoded={program.FunctionPrefix}_encode_scene(n/{(hdr ? program.Plan.ScaleTo100Nits.ToString("R", CultureInfo.InvariantCulture) : "(White/100.0)")});";
            var inputSource = inputDecoder is null ? "" : inputDecoder.QualifySource(ColorEncodingGpuProgramBuilder.BuildShader(inputDecoder, ColorEncodingDirection.Decode, false,
                stageOnly: true, storagePolicy: ColorEncodingNumericStorage.Rgb32), "input")
                .Replace("Ymm4Encoding", "Ymm4Input", StringComparison.Ordinal);
            var decode = inputDecoder is null ? "" : "float4 decoded;Ymm4InputApply(p,decoded);p=decoded;";
            var bypass = alreadyEncoded ? "Encoded[id.xy]=float4(p.rgb,1);return;" : "";
            var storage = float32 ? "encoded" : "float3(f16tof32(f32tof16(encoded.r)),f16tof32(f32tof16(encoded.g)),f16tof32(f32tof16(encoded.b)))";
            return BoundedOutputShaderBody.Build(program.HlslSource + inputSource, matrix, encode, decode, storage, bypass);
        }
    }
}
