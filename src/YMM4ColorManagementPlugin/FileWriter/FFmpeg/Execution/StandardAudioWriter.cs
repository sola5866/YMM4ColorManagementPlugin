using YukkuriMovieMaker.Plugin.FileWriter;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution
{
    // 音声のみの単体配置では IVideoFileWriter の入口だけを公開する。
    internal sealed class StandardAudioWriter : IVideoFileWriter
    {
        private readonly Lock gate = new();
        private readonly FfmpegWriterSession session;
        private bool disposed;

        internal StandardAudioWriter(WriterFactoryOptions options) => session = FfmpegWriterSession.CreateStandard(options);

        public VideoFileWriterSupportedStreams SupportedStreams => VideoFileWriterSupportedStreams.Audio;

        public void WriteVideo(byte[] frame)
        {
            lock (gate)
            {
                var error = new NotSupportedException("Standard video output is unsupported.");
                session.AbortOutput(error);
                throw error;
            }
        }

        public void WriteAudio(float[] samples)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                session.WriteAudio(samples);
            }
        }

        public void Dispose()
        {
            // 確定中に届いた入力が多重化を中止しないよう、確定まで受付と直列化する。
            lock (gate)
            {
                disposed = true;
                session.Dispose();
            }
        }
    }
}
