using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.ColorModel.Presets;

namespace YMM4ColorManagementPlugin.ColorModel.Compilation
{
    /// <summary>基準信号の復号値からシーン相対の係数を求めます。</summary>
    internal static class SceneTransferReference
    {
        public static double Coefficient(TransferDefinition curve, double signal)
        {
            var gamma = SharedColorPresetCatalog.ResolveParameters(curve, null);
            var coefficient = TransferCurveFunctions.Decode(curve.Kind, signal, gamma ?? 1);
            if (!double.IsFinite(coefficient) || coefficient <= 0)
            {
                throw new System.IO.InvalidDataException("cst-scene-reference-invalid");
            }

            return coefficient;
        }
    }
}
