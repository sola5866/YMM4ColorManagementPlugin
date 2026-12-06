using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Plugin.FileWriter;
namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.FrameHandoff
{
    // YMM4 の標準 Writer では Dispose が入力終了の通知を兼ねる。この時点で出力を確定する。
    internal sealed class StandardVideoWriter : IVideoFileWriter3
    {
        private readonly FfmpegWriterSession session;
        internal StandardVideoWriter(WriterFactoryOptions options)
        {
            session = new(options, standardInput: true);
            session.Attach(options.Input.Width, options.Input.Height, "sdr-bt709", WriterConfiguration.DefaultReferenceWhiteNits,
                WriterConfiguration.DefaultTargetPeakNits, default, null, null);
        }
        public VideoFileWriterSupportedStreams SupportedStreams => session.SupportedStreams;
        public bool IsGpuFrameSupported => false;
        public void WriteVideo(byte[] frame) => session.WriteVideo(frame);
        public void WriteVideo(ID2D1Bitmap1 frame) => session.WriteVideo(frame);
        public void WriteAudio(float[] samples) => session.WriteAudio(samples);
        public void Dispose() => session.Dispose();
    }
}
