using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Numerics;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Mathematics
{
    /// <summary>基準カラースペースの黒を入力として、作業用 RGB の黒を表す符号値を求めます。</summary>
    internal static class ColorEncodingBlackLevel
    {
        internal static Vector3 Resolve(ColorEncodingPlan plan) => new(Channel(plan.Transfer.Red), Channel(plan.Transfer.Green), Channel(plan.Transfer.Blue));
        private static float Channel(ChannelCurvePlan curve)
        {
            if (curve.Kind == ChannelCurveKind.Identity)
            {
                return 0;
            }

            if (curve.Kind != ChannelCurveKind.BuiltIn || !curve.HasInverse || curve.Function == TransferFunctionKind.Sampled)
            {
                throw new NotSupportedException("working-black-scalar-required");
            }
            // 黒は行列・線形倍率・逆 HLG OOTF を通してもゼロなので、符号化の式に x = 0 を代入できる。
            var value = (float)TransferCurveFunctions.Encode(curve.Function, 0, curve.Gamma ?? 1);
            if (!float.IsFinite(value))
            {
                throw new NotSupportedException("working-black-unrepresentable");
            }

            return value;
        }
    }
}
