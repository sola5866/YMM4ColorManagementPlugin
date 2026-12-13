using System.Globalization;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Localization;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg
{
    [PluginOrder(int.MaxValue)]
    public sealed class FFmpegVideoFileSourcePlugin : IVideoColorInputPlugin, ILocalizePlugin
    {
        public static string DisplayName => FileSourceResources.PluginName;
        public string Name => DisplayName;
        public void SetCulture(CultureInfo cultureInfo)
        {
            FileSourceResources.Culture = cultureInfo ?? throw new ArgumentNullException(nameof(cultureInfo));
        }
        public IVideoFileSource? CreateVideoFileSource(IGraphicsDevicesAndContext devices, string filePath)
        {
            ArgumentNullException.ThrowIfNull(devices);
            var status = ColorManagement.TryGetHost().Status;
            if (status is not (ColorStatus.Success or ColorStatus.Unavailable or ColorStatus.Unsupported))
            {
                throw new InvalidOperationException($"Video input is not available ({status}).");
            }

            return Opening.FfmpegVideoInputFactory.CreateStandard(devices, filePath);
        }

        IVideoColorSource? IVideoColorInputPlugin.OpenVideo(IGraphicsDevicesAndContext devices, string path,
            bool standardOutput, CancellationToken cancellation, Action<Task> trackCleanup)
            => Opening.FfmpegVideoInputFactory.OpenInput(devices, path, cancellation, trackCleanup, standardOutput);
    }
}
