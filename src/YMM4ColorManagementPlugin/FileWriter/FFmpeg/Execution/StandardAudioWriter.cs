using Microsoft.Win32.SafeHandles;
using YukkuriMovieMaker.Plugin.FileWriter;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution
{
    // YMM4 の標準コールバックで音声のみを書き出す。カラーマネジメント SDK やホスト接続から独立して動作する。
    internal sealed class StandardAudioWriter : IVideoFileWriter
    {
        private readonly object gate = new();
        private readonly WriterFactoryOptions options;
        private readonly ResolvedOutputTarget target;
        private readonly SafeFileHandle executable;
        private FfmpegEncodingSession? encoder;
        private bool failed, disposed;
        internal StandardAudioWriter(WriterFactoryOptions options)
        {
            if (options.Configuration.VideoEnabled)
            {
                throw new NotSupportedException("Standard video output is unsupported.");
            }

            this.options = options;
            target = EncodingPlanResolver.ResolveOutputTarget(options.Configuration);
            executable = FfmpegBinaryProbe.OpenExecutable(options.Configuration.FfmpegPath);
            try
            {
                FfmpegBinaryProbe.RequireSelected(options.Configuration.FfmpegPath, null, target, AudioControl.Encoder(options.Configuration));
            }
            catch { executable.Dispose(); throw; }
        }
        public VideoFileWriterSupportedStreams SupportedStreams => VideoFileWriterSupportedStreams.Audio;
        public void WriteVideo(byte[] frame)
        {
            lock (gate)
            {
                failed = true;
                encoder?.Abort();
                throw new NotSupportedException("Standard video output is unsupported.");
            }
        }
        public void WriteAudio(float[] samples)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (failed)
                {
                    throw new InvalidOperationException("Writer input is closed.");
                }

                try
                {
                    encoder ??= new(options.Configuration, options.Media, "sdr-bt709", options.OutputPath, null, target, CancellationToken.None, options.AudioPlan);
                    encoder.WriteAudio(samples);
                }
                catch { failed = true; encoder?.Abort(); throw; }
            }
        }
        public void Dispose()
        {
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                try
                {
                    if (!failed)
                    {
                        if (encoder is null)
                        {
                            throw new InvalidDataException("No audio was delivered.");
                        }

                        encoder.CloseInput();
                        encoder.FinalizeOutput();
                        encoder.Commit();
                    }
                }
                catch { failed = true; encoder?.Abort(); throw; }
                finally
                {
                    try
                    {
                        encoder?.Dispose();
                    }
                    finally { encoder = null; executable.Dispose(); }
                }
            }
        }
    }
}
