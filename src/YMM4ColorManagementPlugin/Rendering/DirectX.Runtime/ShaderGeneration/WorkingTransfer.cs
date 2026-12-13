using System.Numerics;
using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.ColorModel.Compilation.Scalar;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;

/// <summary>作業色への変換と線形 RGB への復号で使う、計画ごとに不変の係数と区間表。</summary>
internal sealed class WorkingTransfer
{
    private static readonly ConditionalWeakTable<GpuEncodingProgram, WorkingTransfer> conversions = new();
    private static readonly ConditionalWeakTable<ColorEncodingPlan, WorkingTransfer> decoders = new();
    private static readonly Lazy<string> functions = new(() =>
        TransferFunctionHlsl.Source + TransferFunctionHlsl.ReadSource("GraphTransfers.hlsli"));

    private readonly Lazy<string> pixel;
    private readonly Lazy<string> compute;
    internal string PixelSource => pixel.Value;
    internal string ComputeSource => compute.Value;
    internal Vector4[] Constants { get; } = new Vector4[18];
    internal FixedGraphCurves.Tables? Curves { get; }

    internal static bool CanConvert(GpuEncodingProgram program)
        => ColorEncodingConversionProgram.CanDraw(program)
            && program is { UsesStableRgb: true, HasInverse: true, ToneLut: null, ConversionDecoder: { UsesStableRgb: true } before }
            && GpuEncodingProgram.HasSharedTransfer(before.Plan) && GpuEncodingProgram.HasSharedTransfer(program.Plan);

    internal static WorkingTransfer ForConversion(GpuEncodingProgram program)
        => conversions.GetValue(program, static p => CanConvert(p)
            ? new(p.ConversionDecoder!.Plan, p.Plan)
            : throw new NotSupportedException("working-transfer-unsupported"));

    internal static WorkingTransfer ForLinearDecode(ColorEncodingPlan plan)
        => decoders.GetValue(plan, static p => GpuEncodingProgram.HasSharedTransfer(p)
            ? new(p, null)
            : throw new NotSupportedException("ordinary-drawing-program-unsupported"));

    private WorkingTransfer(ColorEncodingPlan source, ColorEncodingPlan? target)
    {
        var decode = Bind(source, inverse: false);
        var encode = target is null ? null : Bind(target, inverse: true);
        // 作業色変換にはマッピングがないため、b0 の LUT と逆行列の領域を定義域と線形単位に使う。
        Constants[8] = new((float)source.Transfer.DomainMinimum, (float)source.Transfer.DomainMaximum,
            (float)(target?.Transfer.DomainMinimum ?? 0), (float)(target?.Transfer.DomainMaximum ?? 0));
        Constants[9] = new((float)(source.Transfer.Red.LinearUnitNits ?? 0), (float)(target?.Transfer.Red.LinearUnitNits ?? 0), 0, 0);
        if (decode is not null || encode is not null)
        {
            Curves = new(decode, encode, 0);
            Constants[17] = new(decode?.Count ?? 0, encode?.Count ?? 0, 0, 0);
        }

        pixel = new(() => BuildPixel(source, target));
        compute = new(() => "#define WORKING_COMPUTE 1\n" + PixelSource + ComputeEntry);
    }

    private FixedGraphCurveTable? Bind(ColorEncodingPlan plan, bool inverse)
    {
        var first = inverse ? 4 : 0;
        var matrix = inverse ? plan.CanonicalToRgb.Values : plan.RgbToCanonical.Values;
        var hlg = plan.Transfer.Hlg;
        var curve = plan.Transfer.Red;
        var exponent = curve.Gamma is { } gamma ? ScalarEncodingPreparation.Float(inverse ? 1 / gamma : gamma) : 0;
        Constants[first] = new(matrix[0], matrix[1], matrix[2], plan.ScaleTo100Nits);
        Constants[first + 1] = new(matrix[3], matrix[4], matrix[5], hlg?.PeakNits ?? 0);
        Constants[first + 2] = new(matrix[6], matrix[7], matrix[8], hlg?.SystemGamma ?? 0);
        Constants[first + 3] = new(hlg?.RedLuma ?? 0, hlg?.GreenLuma ?? 0, hlg?.BlueLuma ?? 0, exponent);
        return curve.SampledTransfer is { } sampled ? FixedGraphCurveTable.Prepare(sampled, inverse) : null;
    }

    private static string BuildPixel(ColorEncodingPlan source, ColorEncodingPlan? target)
    {
        var decode = Stage(source, inverse: false, excludeNan: target is null);
        var encode = target is null ? "" : Stage(target, inverse: true, excludeNan: false);
        var body = target is null ? "return WorkingDecode(inputValue, result);" : """
            float4 canonical;
            WorkingDecode(inputValue, canonical);
            return WorkingEncode(canonical, result);
            """;
        return functions.Value + decode + encode + $$"""

            uint Ymm4EncodingApply(float4 inputValue, out float4 result)
            {
                {{body}}
            }

            """;
    }

    private static string Stage(ColorEncodingPlan plan, bool inverse, bool excludeNan)
    {
        var curve = plan.Transfer.Red;
        var direction = inverse ? "Encode" : "Decode";
        var unit = curve.LinearUnitNits is not null;
        var reject = plan.Transfer.RejectOutsideDomain;
        var hlg = plan.Transfer.Hlg is not null;
        // 線形の乗算済み RGB はアルファで割らず、共通グラフと同じ精度で行列を適用する。
        if (curve.Function == TransferFunctionKind.Linear && !unit && !reject && !hlg)
        {
            var matrix = inverse ? plan.CanonicalToRgb.Values : plan.RgbToCanonical.Values;
            var identity = RgbMappingShaderSource.Identity(matrix) ? "Identity" : "";
            return $$"""

                uint Working{{direction}}(float4 v, out float4 result)
                {
                    {{(excludeNan ? "v.rgb = (asuint(v.rgb) & 0x7fffffffu) > 0x7f800000u ? 0.0 : v.rgb;" : "")}}
                    return {{direction}}Linear{{identity}}Apply(v, result);
                }

                """;
        }

        var function = curve.Function switch
        {
            TransferFunctionKind.Gamma or TransferFunctionKind.Sampled => direction + curve.Function,
            TransferFunctionKind.Pq when unit && !inverse => "cm_scalar_DecodePqLegacy",
            _ => "cm_scalar_" + direction + curve.Function
        };
        // 線形 RGB を取り出すときだけ NaN の寄与を除く。符号値 0 の復号結果は 0 とは限らない。
        var channel = $$"""

            float WorkingChannel{{direction}}(float x)
            {
                {{(excludeNan ? "if ((asuint(x) & 0x7fffffffu) > 0x7f800000u) return 0.0;" : "")}}
                {{(reject && !inverse ? "if (!isfinite(x) || x < GraphLutValues.x || x > GraphLutValues.y) return asfloat(0x7fc00000u);" : "")}}
                precise float relative = {{(unit && inverse ? "x / GraphBack0.y" : "x")}};
                precise float value = {{function}}(relative);
                {{(reject && inverse ? "if (!isfinite(value) || value < GraphLutValues.z || value > GraphLutValues.w) return asfloat(0x7fc00000u);" : "")}}
                return {{(unit && !inverse ? "value * GraphBack0.x" : "value")}};
            }

            """;
        if (!hlg)
        {
            return channel + (inverse
                ? "DEFINE_ENCODE_STAGE(WorkingChannelEncode, WorkingEncodeRgb, WorkingEncode)\n"
                : "DEFINE_DECODE_STAGE(WorkingChannelDecode, WorkingDecodeRgb, WorkingDecode)\n");
        }

        return channel + (inverse ? """
            uint WorkingEncode(float4 v, out float4 result)
            {
                if (all(v == 0.0)) { result = v; return 0u; }
                precise float3 rgb = mul(float3x3(GraphTarget0.xyz,GraphTarget1.xyz,GraphTarget2.xyz), v.rgb / v.a);
                precise float3 scene = EncodeHlg_hlg_inverse_ootf(rgb,GraphTarget1.w,GraphTarget2.w);
                precise float3 encoded = float3(WorkingChannelEncode(scene.r),WorkingChannelEncode(scene.g),WorkingChannelEncode(scene.b));
                result = float4(encoded * v.a, v.a);
                return 0u;
            }

            """ : """
            uint WorkingDecode(float4 v, out float4 result)
            {
                if (all(v == 0.0)) { result = v; return 0u; }
                float3 rgb = v.rgb / v.a;
                precise float3 scene = float3(WorkingChannelDecode(rgb.r),WorkingChannelDecode(rgb.g),WorkingChannelDecode(rgb.b));
                precise float3 decoded = DecodeHlg_hlg_ootf(scene,GraphSource1.w,GraphSource2.w);
                precise float3 outputRgb = mul(float3x3(GraphSource0.xyz,GraphSource1.xyz,GraphSource2.xyz),decoded) * v.a;
                result = float4(outputRgb, v.a);
                return 0u;
            }

            """);
    }

    private const string ComputeEntry = """
        Texture2D<float4> Ymm4EncodingInput : register(t0);
        RWTexture2D<float4> Ymm4EncodingOutput : register(u0);
        [numthreads(8,8,1)]
        void Ymm4EncodingMain(uint3 id : SV_DispatchThreadID)
        {
            uint width, height;
            Ymm4EncodingOutput.GetDimensions(width, height);
            if (id.x >= width || id.y >= height) return;
            float4 result;
            Ymm4EncodingApply(Ymm4EncodingInput.Load(int3(id.xy, 0)), result);
            Ymm4EncodingOutput[id.xy] = result;
        }
        """;
}
