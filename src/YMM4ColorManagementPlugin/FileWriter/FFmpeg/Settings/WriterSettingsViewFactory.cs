using System.Windows;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Preflight;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Arguments;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Resolution;
using YukkuriMovieMaker.Project;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Settings
{
    internal sealed class WriterSettingsViewFactory(WriterDraftOwner draft)
    {
        internal UIElement CreateStandard(VideoInfo videoInfo, int length, (string Status, string? Reason) connection)
        {
            var capabilities = new FfmpegBinaryProbe.SettingsCache();
            return draft.CreateView(videoInfo, length, new(
                value => value.VideoEnabled && connection.Status is "blocked" or "pending" ? new("sdr-bt709", 100, null, false, connection.Reason ?? Localization.WriterResources.Get("WriterConnectionNotReady")) :
                    OutputColorPlanResolver.Resolve("sdr-bt709", WriterConfiguration.DefaultReferenceWhiteNits, WriterConfiguration.DefaultTargetPeakNits, value).Display,
                WriterCommandPreviewBuilder.Build,
                (configuration, encoder) => WriterSettingsPreflight.SelectedEncoderAvailable(configuration, encoder, capabilities),
                (configuration, profile) => WriterSettingsPreflight.ValidateSelectedBinary(configuration, profile, capabilities)));
        }
        internal UIElement CreateManaged(VideoInfo info, int length, Func<(string Profile, double White, double? Peak)> projectColor)
        {
            var capabilities = new FfmpegBinaryProbe.SettingsCache();
            return draft.CreateView(info, length, new(c => { var p = projectColor(); return OutputColorPlanResolver.Resolve(p.Profile, p.White, p.Peak, c).Display; },
                WriterCommandPreviewBuilder.Build,
                (configuration, encoder) => WriterSettingsPreflight.SelectedEncoderAvailable(configuration, encoder, capabilities), (configuration, profile) =>
                {
                    var resolved = WriterFfmpegRuntime.Resolve(configuration);
                    if (resolved.VideoEnabled)
                    {
                        FfmpegBinaryProbe.RequireFormat(EncodingPlanResolver.Resolve(resolved, new(info.Width, info.Height, info.FPS, 1, info.Hz), profile), capabilities);
                    }
                    else
                    {
                        WriterSettingsPreflight.ValidateSelectedBinary(resolved, profile, capabilities);
                    }
                },
                ReadProjectColor: () => projectColor()));
        }
    }
}
