using YMM4ColorManagementPlugin.ColorModel.Compilation.Scalar;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Compilation
{
    /// <summary>入力テーブルを FP32 に変換し、補間と逆変換に使えることを検証して数値計画を作ります。</summary>
    internal static class TableEncodingPreparation
    {
        internal static ColorEncodingPlan Compile(EncodingReference reference, EncodingParameters parameters,
            RgbPrimariesDefinition primaries, CurveTableDefinition definition, bool requireInverse)
        {
            if (parameters.TransferParameters.Count != 0 || parameters.SceneUnitNits is not null || parameters.HlgPeakNits is not null || parameters.HlgSystemGamma is not null)
            {
                throw ColorEncodingCompiler.Error("table-parameters-unexpected");
            }

            if (requireInverse && !definition.HasInverse)
            {
                throw ColorEncodingCompiler.Error("inverse-unavailable");
            }

            var channels = definition.Channels.Select(channel => (IReadOnlyList<float>)channel.Select(ScalarEncodingPreparation.Float).ToArray()).ToArray();
            foreach (var channel in channels)
            {
                foreach (var point in channel)
                {
                    RequireNormalOrZero(point);
                }

                for (var i = 1; i < channel.Count; i++)
                {
                    var difference = channel[i] - channel[i - 1];
                    if (!float.IsFinite(difference))
                    {
                        throw ColorEncodingCompiler.Error("table-float32-difference-overflow");
                    }

                    RequireNormalOrZero(difference);
                    // 元の値が増加していても、丸めで隣接点が同じ値になると逆変換できない。
                    if (definition.HasInverse && channel[i] <= channel[i - 1])
                    {
                        throw ColorEncodingCompiler.Error("table-float32-inverse-collapse");
                    }
                }
            }
            var minimum = ScalarEncodingPreparation.Float(definition.Domain.Minimum);
            var maximum = ScalarEncodingPreparation.Float(definition.Domain.Maximum);
            if (minimum >= maximum || !float.IsFinite(maximum - minimum))
            {
                throw ColorEncodingCompiler.Error("domain-float32-collapse");
            }

            RequireNormalOrZero(minimum);
            RequireNormalOrZero(maximum);
            RequireNormalOrZero(maximum - minimum);
            var scale = ScalarEncodingPreparation.PositiveFloat(parameters.SdrWhiteNits / 100);
            _ = ScalarEncodingPreparation.PositiveFloat(1.0 / scale);
            RequireNormalOrZero(scale);
            RequireNormalOrZero((float)(1.0 / scale));
            var (forward, inverse) = ScalarEncodingPreparation.PrepareMatrices(primaries);
            var table = new CurveTableData(channels);
            var transfer = new TransferPlan(new(ChannelCurveKind.Table, tableChannel: 0),
                new(ChannelCurveKind.Table, tableChannel: 1), new(ChannelCurveKind.Table, tableChannel: 2),
                minimum, maximum, true, ExtensionMode.Reject, table);
            return new(reference, parameters, new Lazy<string>(() => EncodingProgramIdentity.Create(reference, parameters)),
                definition.HasInverse, new(forward), new(inverse), scale, transfer);
        }
        private static void RequireNormalOrZero(float value)
        {
            // Shader Model 5 の演算でゼロになる非正規化数は、テーブルの定数として受け付けない。
            if (value != 0 && !float.IsNormal(value))
            {
                throw ColorEncodingCompiler.Error("table-float32-subnormal");
            }
        }
    }
}
