using System.Globalization;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Localization;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg
{
    [PluginOrder(int.MaxValue)]
    public sealed class FFmpegVideoFileSourcePlugin : IVideoFileSourcePlugin, ILocalizePlugin
    {
        public static string DisplayName => FileSourceResources.PluginName;
        public string Name => DisplayName;
        public void SetCulture(CultureInfo cultureInfo)
        {
            FileSourceResources.Culture = cultureInfo ?? throw new ArgumentNullException(nameof(cultureInfo));
            Connection.VideoInputConnection.Prepare();
        }
        public IVideoFileSource? CreateVideoFileSource(IGraphicsDevicesAndContext devices, string filePath)
        {
            ArgumentNullException.ThrowIfNull(devices);
            return Connection.VideoInputConnection.Create(this, devices, filePath);
        }

        public object? OpenVideoInput(object graphics, string path, object? memory, CancellationToken cancellation, Action<Task> trackCleanup)
            => Opening.FfmpegVideoInputFactory.OpenInput(graphics, path, memory, cancellation, trackCleanup, standardOutput: false);

        public object? OpenStandardVideoInput(object graphics, string path, object? memory, CancellationToken cancellation, Action<Task> trackCleanup)
            => Opening.FfmpegVideoInputFactory.OpenInput(graphics, path, memory, cancellation, trackCleanup, standardOutput: true);
    }
}
