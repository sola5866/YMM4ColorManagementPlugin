// 明示した出力の伝達方式に合わせて白、ピーク輝度、HLG のシステムガンマを解決する。
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Color;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Planning
{
    internal static class CstOutputChoice
    {
        internal static (string Gamut, string Transfer, double Gamma, bool Scene, double White, double Peak, double? HlgGamma)
            Resolve(CstSettingsDocument.OutputDocument output, double referenceWhite, double? projectWhite)
        {
            var transfer = output.TransferId!;
            if (CstColorDefinitions.Transfer(transfer) is { Output: false })
            {
                throw new NotSupportedException("cst-output-choice-unsupported");
            }
            if (!CstColorDefinitions.IsAllowed(output.GamutId, transfer, input: false))
            {
                throw new NotSupportedException("cst-encoding-unsupported:" + output.GamutId + "/" + transfer);
            }

            var hlg = CstColorDefinitions.HasRole(transfer, CstTransferRole.Hlg);
            var pq = CstColorDefinitions.HasRole(transfer, CstTransferRole.Pq);
            var white = hlg || pq ? 100 : CstColorDefinitions.HasRole(transfer, CstTransferRole.Linear) ? output.LinearUnitNits!.Value
                : output.ReferenceWhiteMode == nameof(CstWhiteLuminanceMode.Automatic) ? projectWhite ?? referenceWhite : output.ReferenceWhiteNits!.Value;
            var peak = pq ? 10000 : hlg ? output.HlgPeakNits!.Value : white;
            if (!double.IsFinite(white) || white <= 0 || !double.IsFinite(peak) || peak <= 0)
            {
                throw new ArgumentException("cst-output-luminance-invalid");
            }

            double? hlgGamma = !hlg ? null
                : output.HlgSystemGammaMode == nameof(CstHlgGammaMode.Automatic)
                    ? HlgDisplayParameters.SystemGammaFromPeak(peak) : output.HlgSystemGamma!.Value;
            return (output.GamutId!, transfer, transfer == "gamma" ? output.Gamma!.Value : 1,
                hlg, white, peak, hlgGamma);
        }
    }
}
