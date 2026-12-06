using YMM4ColorManagementPlugin.ColorModel.Compilation.Scalar;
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

            if (curve.Kind != ChannelCurveKind.ScalarAst || curve.EncodeAst is null)
            {
                throw new NotSupportedException("working-black-scalar-required");
            }
            // 黒は行列・線形倍率・逆 HLG OOTF を通してもゼロなので、符号化の式に x = 0 を代入できる。
            ScalarNode Constant(ScalarAstNode node) => node.Op == "x" ? new("constant", false, 0) :
                new(node.Op, node.Boolean, node.Number, node.Children.Select(Constant).ToArray());
            var folded = ScalarConstantFolder.Fold(Constant(curve.EncodeAst));
            if (folded.Op != "constant" || !float.IsFinite((float)folded.Number))
            {
                throw new NotSupportedException("working-black-unrepresentable");
            }

            return (float)folded.Number;
        }
    }
}
