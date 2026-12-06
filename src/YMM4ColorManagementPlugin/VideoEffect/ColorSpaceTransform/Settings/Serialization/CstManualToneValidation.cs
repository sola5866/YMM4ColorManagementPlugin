#if YMM4_CST_ADAPTER_WIRE
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Projection
#else
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization
#endif
{

    // 保存された手動値は、現在無効な設定でも有効にしたときに有限の係数へ変換できることを確認する。
    // 実行計画の作成やカラーマネジメント機能との接続は呼び出し側が担当する。
    internal static class CstManualToneValidation
    {
        internal static void ValidateRgbClip(double outputNits)
        {
            if (!double.IsFinite(outputNits) || outputNits < 0)
            {
                throw new ArgumentException("cst-rgb-clip-invalid-peak");
            }

            var output = (float)(outputNits / 100);
            if (!float.IsFinite(output) || outputNits > 0 && output <= 0)
            {
                throw new ArgumentException("cst-rgb-clip-peak-outside-float32");
            }
        }

        internal static void Validate(double peakNits, double outputNits, double kneeNits,
            double scale, double channelMix)
        {
            if (!double.IsFinite(peakNits) || peakNits <= 0 || !double.IsFinite(outputNits) || outputNits < 0
                || !double.IsFinite(kneeNits) || kneeNits < 0 || !double.IsFinite(scale) || scale < 0
                || !double.IsFinite(channelMix) || channelMix < 0 || channelMix > 1)
            {
                throw new ArgumentException("cst-mobius-invalid-parameters");
            }

            if (outputNits == 0)
            {
                ValidateRgbClip(0);
                return;
            }
            var peak = scale * (peakNits / 100);
            var output = outputNits / 100;
            var knee = kneeNits / 100;
            if (!double.IsFinite(peak))
            {
                throw new ArgumentException("cst-mobius-scaled-peak-overflow");
            }

            if (65504d * scale * 1.00001 > float.MaxValue)
            {
                throw new ArgumentException("cst-mobius-scale-outside-float32");
            }

            var mode = peak <= output ? 0 : knee >= output ? 1 : 2;
            var coefficient = mode == 2 ? (peak - output) / (peak - knee) : 0;
            static float F(double value)
            {
                var result = (float)value;
                if (!float.IsFinite(result) || value != 0 && result == 0)
                {
                    throw new ArgumentException("cst-mobius-parameters-outside-float32");
                }

                return result;
            }
            var p = mode == 2 ? F(peak) : 0;
            var o = mode != 0 ? F(output) : 0;
            var k = mode == 2 ? F(knee) : 0;
            _ = F(scale);
            var c = F(coefficient);
            _ = F(channelMix);
            if (mode == 2 && (k >= o || o >= p || c <= 0))
            {
                throw new ArgumentException("cst-mobius-interval-outside-float32");
            }
        }
    }
}
