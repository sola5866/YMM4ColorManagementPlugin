// 観測済みの素材の色情報とトーン計画の成否を、エフェクトの編集画面へ渡せる値にまとめる。
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Observations;
using YMM4ColorManagementPlugin.PluginApi.Effects;
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Observations
{
    internal sealed partial class CstManagedState
    {
        private CstInputDisplay CaptureInputDisplay()
        {
            var input = ObservedInput;
            var source = input.Sources.Count == 1 ? input.Sources[0] : null;
            var recorded = source?.VideoColor is { } video
                ? $"frame={video.Primaries.Frame}/{video.Transfer.Frame}/{video.Matrix.Frame}/{video.Range.Frame}; codec={video.Primaries.Codec}/{video.Transfer.Codec}/{video.Matrix.Codec}/{video.Range.Codec}; {video.Transfer.Provenance}"
                : source?.Kind;
            var lines = string.Concat(input.Sources.Select(value => "\n" + value.Kind + " → " + (value.AppliedEncoding.Definition?.Id ?? "canonical")));
            return new(input.Availability.ToString(), lines, recorded, source?.AppliedEncoding.Definition?.Id,
                input.CurrentEncoding?.Definition?.Id ?? "bt2020-d65-linear", input.CurrentSemantics?.ReferenceWhiteNits,
                input.CurrentSemantics?.NominalPeakNits, input.CurrentEncoding?.Parameters.HlgSystemGamma,
                input.IsModified, input.DeclaredMaxCllNits, input.ReferencePeakNits);
        }
        private CstToneDisplay CaptureToneDisplay()
        {
            lock (toneGate)
            {
                var error = toneExecutionError;
                if (ShowToneAutomatic && error is null)
                {
                    try
                    {
                        _ = ReadTone();
                    }
                    catch (ArgumentException failure) { error = failure.Message; }
                    catch (NotSupportedException failure) when (failure.Message == "cst-scene-white-unavailable") { error = failure.Message; }
                }

                return new(error, hasAcceptedTone, invalidSavedTone, tonePreviewRejected);
            }
        }
    }
}
