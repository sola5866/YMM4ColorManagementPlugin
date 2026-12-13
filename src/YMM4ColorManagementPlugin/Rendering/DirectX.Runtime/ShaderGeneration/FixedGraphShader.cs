using System.Numerics;
using System.Runtime.InteropServices;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Compilation.Scalar;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;

/// <summary>グラフで共有するバイトコードと、描画ごとの変換方式を用意します。</summary>
internal static class FixedGraphShader
{
    private const string ResourceName = "YMM4ColorManagementPlugin.Rendering.DirectX.Shaders.FixedGraph.cso";
    private static readonly Lazy<ColorEncodingDrawing.PreparedProgram> program = new(() =>
        ColorEncodingDrawing.PreparedProgram.ForFixedGraphTransform(
            ShaderBytecodeResource.Read(typeof(FixedGraphShader).Assembly, ResourceName)));

    internal static ColorEncodingDrawing.PreparedProgram Program => program.Value;

    internal static float GammaExponent(TransferFunction transfer, bool inverse)
    {
        if (transfer.DecodingExponent is not { } exponent)
        {
            return 0;
        }

        return ScalarEncodingPreparation.Float(inverse ? 1.0 / exponent : exponent);
    }

    internal static Vector4 Selectors(RgbConversionPreparation preparation,
        TransferFunction source, IReadOnlyList<float> sourceMatrix, TransferFunction target, IReadOnlyList<float> targetMatrix,
        AlphaMode alpha)
    {
        var mapping = (preparation.Tone is null ? 0 : 1)
            | (preparation.Gamut is null ? 0 : 2)
            | (preparation.GamutMapsToBlack ? 4 : 0);
        if (source.Kind == TransferFunctionKind.Linear && RgbMappingShaderSource.Identity(sourceMatrix))
        {
            mapping |= GraphTransferSelectors.SourceIdentity;
        }
        if (target.Kind == TransferFunctionKind.Linear && RgbMappingShaderSource.Identity(targetMatrix))
        {
            mapping |= GraphTransferSelectors.TargetIdentity;
        }
        return new(GraphTransferSelectors.Get(source.Kind), GraphTransferSelectors.Get(target.Kind),
            alpha == AlphaMode.Opaque ? 1 : 0, mapping);
    }
}

internal sealed record FixedGraphCurveTable(TransferFunction Transfer, int Count, byte[] Texels)
{
    internal static FixedGraphCurveTable? Prepare(TransferFunction transfer, bool inverse)
    {
        if (transfer.Kind != TransferFunctionKind.Sampled)
        {
            return null;
        }

        var samples = transfer.DecodeSamples;
        var count = samples.Count - 1;
        var segments = new Vector4[count];
        var first = samples[0];
        var x = ScalarEncodingPreparation.Float(inverse ? first.Linear : first.Encoded);
        var y = ScalarEncodingPreparation.Float(inverse ? first.Encoded : first.Linear);
        for (int index = 0; index < count; index++)
        {
            var next = samples[index + 1];
            var nextX = ScalarEncodingPreparation.Float(inverse ? next.Linear : next.Encoded);
            var nextY = ScalarEncodingPreparation.Float(inverse ? next.Encoded : next.Linear);
            // 従来の式と同じ FP32 の節点から傾きを求め、テーブルにも同じ精度で保存します。
            var slope = ScalarEncodingPreparation.PositiveFloat(((double)nextY - y) / ((double)nextX - x));
            segments[index] = new(x, y, slope, 0);
            x = nextX;
            y = nextY;
        }

        return new(transfer, count, MemoryMarshal.AsBytes(segments.AsSpan()).ToArray());
    }
}

/// <summary>グラフの登録ごとに、復号と符号化で使う節点テーブルを保持します。</summary>
internal sealed class FixedGraphCurves
{
    internal sealed record Tables(FixedGraphCurveTable? Source, FixedGraphCurveTable? Target, int Revision);

    private Tables tables = new(null, null, 0);
    internal Tables Current => Volatile.Read(ref tables);

    internal Vector4 Update(TransferFunction source, TransferFunction target)
    {
        var current = Current;
        var sourceTable = current.Source?.Transfer == source ? current.Source : FixedGraphCurveTable.Prepare(source, inverse: false);
        var targetTable = current.Target?.Transfer == target ? current.Target : FixedGraphCurveTable.Prepare(target, inverse: true);
        if (!ReferenceEquals(sourceTable, current.Source) || !ReferenceEquals(targetTable, current.Target))
        {
            current = new(sourceTable, targetTable, current.Revision ^ 1);
            Volatile.Write(ref tables, current);
        }

        // 曲線の点数が同じ場合も、変更を D2D のプロパティへ通知します。
        return new(sourceTable?.Count ?? 0, targetTable?.Count ?? 0, current.Revision, 0);
    }
}
