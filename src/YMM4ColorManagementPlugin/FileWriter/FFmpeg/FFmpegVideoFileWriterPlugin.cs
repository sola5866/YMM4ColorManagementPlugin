using System.Windows;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Project;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Localization;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Settings;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Connection;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg
{
    // YMM4 の標準 Writer 入口で、設定画面と選択された出力経路を接続する。
    public sealed class FFmpegVideoFileWriterPlugin : IPlugin, ILocalizePlugin, IVideoFileWriterPlugin, IDisposable
    {
        private readonly WriterDraftOwner draft;
        private readonly WriterConnection connection;
        private readonly WriterSettingsViewFactory settingsView;

        public FFmpegVideoFileWriterPlugin()
        {
            FfmpegProcess.InitializeProcessLifetime();
            draft = new(FFmpegVideoFileWriterSettings.Default);
            connection = new WriterConnection(this);
            settingsView = new WriterSettingsViewFactory(draft);
        }
        public string Name => WriterResources.Get("PluginName");
        public void SetCulture(System.Globalization.CultureInfo cultureInfo)
        {
            WriterResources.Culture = cultureInfo ?? throw new ArgumentNullException(nameof(cultureInfo));
            connection.PrepareWriterFeatures();
        }
        public VideoFileWriterOutputPath OutputPathMode => VideoFileWriterOutputPath.File;
        public string GetFileExtention() => "." + draft.Current.Container;
        public string WriterConnectionContract => "ymm4-ffmpeg-writer-neutral-v4";
        public int WriterOutputFeatureVersion => 1;
        public UIElement GetVideoConfigView(string projectName, VideoInfo videoInfo, int length)
            => settingsView.CreateStandard(videoInfo, length, connection.StandardSettingsStatus);

        public UIElement GetColorManagedConfigView(string projectName, VideoInfo info, int length,
            Func<(string Profile, double White, double? Peak)> projectColor)
            => settingsView.CreateManaged(info, length, projectColor);

        internal UIElement CreateEditorView(VideoInfo info, int length, WriterEditorCallbacks callbacks) => draft.CreateView(info, length, callbacks);
        internal WriterFactoryOptions CaptureOutput(string path, VideoInfo info) => draft.Capture(path, new(info.Width, info.Height, info.FPS, info.Hz));
        internal void ApplyConfiguration(WriterConfiguration value) => draft.Apply(value);
        public IVideoFileWriter CreateVideoFileWriter(string path, VideoInfo videoInfo)
            => connection.CreateWriter(path, videoInfo);

        public IVideoFileWriter CreateColorManagedVideoFileWriter(string path, VideoInfo info)
            => connection.CreateColorManagedVideoFileWriter(path, info);

        public IVideoFileWriter CreateProjectOutputVideoFileWriter(string path, VideoInfo videoInfo,
            Func<ID3D11Device, object> readTransformInput)
            => connection.CreateProjectOutputVideoFileWriter(path, videoInfo, readTransformInput);

        public bool NeedDownloadResources() => false;
        public Task DownloadResources(ProgressMessage progress, CancellationToken token) => Task.CompletedTask;
        public void Dispose() => draft.Dispose();
    }
}
