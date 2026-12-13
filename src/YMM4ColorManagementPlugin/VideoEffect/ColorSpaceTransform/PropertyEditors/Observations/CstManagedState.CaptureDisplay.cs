// 観測済みの素材の色情報とトーン計画の成否を、エフェクトの編集画面へ渡せる値にまとめる。
using System.ComponentModel;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Planning;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Color;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.Observations
{
    internal sealed partial class CstManagedState
    {
        private CstInputDisplay CaptureInputDisplay()
        {
            var input = ObservedInput;
            var source = input.Sources.Count == 1 ? input.Sources[0] : null;
            var recorded = source?.FrameTags is { } frame
                ? $"frame={frame}; codec={source.CodecTags}; {source.TransferProvenance}"
                : source?.Kind;
            var lines = string.Concat(input.Sources.Select(value => "\n" + value.Kind + " → " + (value.AppliedEncodingId ?? "canonical")));
            return new(input.Availability.ToString(), lines, recorded, source?.AppliedEncodingId,
                input.Current?.Id ?? "bt2020-d65-linear", input.Current?.ReferenceWhiteNits,
                input.Current?.NominalPeakNits, input.Current?.HlgSystemGamma,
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
