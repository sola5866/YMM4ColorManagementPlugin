using System.Windows;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Project;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Localization;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Settings;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.FrameHandoff;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg
{
    // YMM4 の標準 Writer 入口で、設定画面と選択された出力経路を接続する。
    public sealed class FFmpegVideoFileWriterPlugin : IPlugin, ILocalizePlugin, IVideoFileWriterPlugin, IDisposable
    {
        private readonly WriterDraftOwner draft;
        private readonly WriterSettingsViewFactory settingsView;

        public FFmpegVideoFileWriterPlugin()
        {
            FfmpegProcess.InitializeProcessLifetime();
            draft = new(FFmpegVideoFileWriterSettings.Default);
            settingsView = new WriterSettingsViewFactory(draft);
        }
        public string Name => WriterResources.Get("PluginName");
        public void SetCulture(System.Globalization.CultureInfo cultureInfo)
        {
            WriterResources.Culture = cultureInfo ?? throw new ArgumentNullException(nameof(cultureInfo));
        }
        public VideoFileWriterOutputPath OutputPathMode => VideoFileWriterOutputPath.File;
        public string GetFileExtention() => "." + draft.Current.Container;
        public UIElement GetVideoConfigView(string projectName, VideoInfo videoInfo, int length)
        {
            var connection = ColorManagement.TryGetHost();
            if (connection.TryGet(out var host) && host is IProjectOutputReader reader
                && reader.BindProjectOutput(this, videoInfo).TryGet(out var read))
            {
                return settingsView.CreateManaged(videoInfo, length, () =>
                {
                    var result = read();
                    if (!result.TryGet(out var intent))
                    {
                        throw new InvalidOperationException(result.Detail ?? WriterResources.Get("WriterConnectionNotReady"));
                    }

                    return (WriterColorTransformPlan.ProjectProfile(intent.Space), intent.SdrWhiteNits, intent.TargetPeakNits);
                });
            }

            return settingsView.CreateStandard(videoInfo, length, connection.Status is ColorStatus.Unavailable or ColorStatus.NotReady
                ? ("unavailable", null) : ("blocked", connection.Detail));
        }

        internal UIElement CreateEditorView(VideoInfo info, int length, WriterEditorCallbacks callbacks) => draft.CreateView(info, length, callbacks);
        internal WriterFactoryOptions CaptureOutput(string path, VideoInfo info) => draft.Capture(path, new(info.Width, info.Height, info.FPS, info.Hz));
        internal void ApplyConfiguration(WriterConfiguration value) => draft.Apply(value);
        public IVideoFileWriter CreateVideoFileWriter(string path, VideoInfo videoInfo)
        {
            var connection = ColorManagement.TryGetHost();
            var options = CaptureOutput(path, videoInfo);
            if (connection.TryGet(out var host))
            {
                return new FfmpegWriterSession(options, host);
            }

            // PluginLoader の初期化前に直接呼ばれた単体ジョブも扱う。起動に失敗したホストを不在と見なさない。
            if (connection.Status is not (ColorStatus.Unavailable or ColorStatus.NotReady)
                || PluginLoader.Plugins?.OfType<IColorManagementHost>().Any() == true)
            {
                throw new InvalidOperationException(connection.Detail ?? $"Writer color management unavailable: {connection.Status}.");
            }

            return options.Configuration.VideoEnabled ? new StandardVideoWriter(options) : new StandardAudioWriter(options);
        }

        public bool NeedDownloadResources() => false;
        public Task DownloadResources(ProgressMessage progress, CancellationToken token) => Task.CompletedTask;
        public void Dispose() => draft.Dispose();
    }
}
