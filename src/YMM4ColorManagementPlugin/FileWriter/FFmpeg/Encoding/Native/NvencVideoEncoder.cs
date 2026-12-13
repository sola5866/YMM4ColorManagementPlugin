using System.Diagnostics;
using System.Globalization;
using System.IO;
using FFmpeg.AutoGen;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Configuration;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Runtime;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Plans;
using static FFmpeg.AutoGen.ffmpeg;
using static YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Native.NativeEncodingError;
using Device = Vortice.Direct3D11.ID3D11Device;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Native
{
    /// <summary>同一デバイスの P010 面を順に借り、GPU の書き込み完了を呼び出し側が確認した後に NVENC へ渡します。</summary>
    internal sealed unsafe class NvencVideoEncoder : INativeVideoEncoder
    {
        private readonly D3D11HardwareFrames frames;
        private readonly NvencMp4Output output;
        private AVCodecContext* encoder;
        private AVPacket* packet;
        private bool flushing;
        private bool disposed;

        internal NvencVideoEncoder(Device device, WriterConfiguration configuration, ResolvedEncodingPlan plan,
            string outputPath, bool fastStart, int surfaceLimit)
        {
            if (plan.Encoder is not ("hevc_nvenc" or "av1_nvenc") || plan.InputPixelFormat != "p010le"
                || plan.Layout.Range != "limited" || plan.Layout.ChromaLocation != "left")
            {
                throw new NotSupportedException("NVENC requires limited-range P010 with left chroma siting.");
            }

            var codec = avcodec_find_encoder_by_name(plan.Encoder);
            if (codec == null)
            {
                throw new NotSupportedException(plan.Encoder);
            }

            frames = new(device, plan.Layout.Width, plan.Layout.Height, surfaceLimit);
            try
            {
                encoder = avcodec_alloc_context3(codec);
                packet = av_packet_alloc();
                if (encoder == null || packet == null)
                {
                    throw new OutOfMemoryException();
                }

                Configure(configuration, plan);
                CheckCapability(avcodec_open2(encoder, codec, null), plan.Encoder);
                long surfaces = 0, delay = 0;
                CheckCapability(av_opt_get_int(encoder->priv_data, "surfaces", 0, &surfaces), "Concurrent surfaces");
                CheckCapability(av_opt_get_int(encoder->priv_data, "delay", 0, &delay), "Output delay");
                // 自動設定された並行面数と最初の出力までの遅延は GPU とプリセットに依存する。
                if (surfaces <= 0 || surfaces > surfaceLimit || delay < 0 || delay >= surfaceLimit)
                {
                    throw new NotSupportedException($"NVENC surfaces={surfaces}, delay={delay}, reserved={surfaceLimit}.");
                }

                RequiredSurfaces = surfaces;
                Delay = delay;
                output = new(plan, encoder, outputPath, fastStart);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public NativeTextureTarget Acquire(CancellationToken token)
        {
            EnsureActive();
            if (frames.HasInput)
            {
                throw new InvalidOperationException("A P010 input has already been acquired.");
            }

            long start = Stopwatch.GetTimestamp();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (frames.TryAcquire(out var target))
                {
                    return target;
                }

                // 遅延出力の参照が残っていれば先に回収する。上限を超える追加確保や未返却面の上書きはしない。
                if (!Drain(flush: false, token))
                {
                    if (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(10))
                    {
                        throw new TimeoutException($"NVENC did not release any of {SurfaceCount} P010 surfaces.");
                    }
                    Thread.Sleep(1);
                }
            }
        }

        public void Send(long pts, CancellationToken token)
        {
            EnsureActive();
            if (!frames.HasInput || pts != FramesSent)
            {
                throw new InvalidOperationException("Expected a completed P010 input in presentation order.");
            }

            var frame = frames.Input;
            frame->pts = pts;
            frame->duration = 1;
            frame->color_range = encoder->color_range;
            frame->color_primaries = encoder->color_primaries;
            frame->colorspace = encoder->colorspace;
            frame->color_trc = encoder->color_trc;
            frame->chroma_location = encoder->chroma_sample_location;

            Submit(frame, token);
            av_frame_unref(frame);
            output.Accept(pts);
            FramesSent++;
            Drain(flush: false, token);
        }

        public void Complete(CancellationToken token)
        {
            EnsureActive();
            if (frames.HasInput || FramesSent == 0)
            {
                throw new InvalidOperationException("Incomplete P010 video input.");
            }

            flushing = true;
            Submit(null, token);
            Drain(flush: true, token);
            output.Complete(token);
        }

        private void EnsureActive()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (flushing)
            {
                throw new InvalidOperationException("The video encoder is already flushing.");
            }
        }

        private void Submit(AVFrame* frame, CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int result = avcodec_send_frame(encoder, frame);
                if (result != AVERROR(EAGAIN))
                {
                    Check(result, "Send NVENC frame");
                    return;
                }

                // 受理前のフレームはそのまま保持し、先行分のパケットを受け取ってから再送する。
                if (!Drain(flush: false, token))
                {
                    throw new InvalidDataException("NVENC cannot accept input or produce output.");
                }
            }
        }

        private bool Drain(bool flush, CancellationToken token)
        {
            bool received = false;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int result = avcodec_receive_packet(encoder, packet);
                if (flush ? result == AVERROR_EOF : result == AVERROR(EAGAIN))
                {
                    return received;
                }

                Check(result, "Receive NVENC packet");
                output.Write(packet, token);
                received = true;
            }
        }

        private void Configure(WriterConfiguration configuration, ResolvedEncodingPlan plan)
        {
            var rate = plan.OutputRate;
            encoder->width = plan.Layout.Width;
            encoder->height = plan.Layout.Height;
            encoder->sample_aspect_ratio = new() { num = 1, den = 1 };
            encoder->time_base = new() { num = rate.Denominator, den = rate.Numerator };
            encoder->framerate = new() { num = rate.Numerator, den = rate.Denominator };
            encoder->pix_fmt = AVPixelFormat.AV_PIX_FMT_D3D11;
            encoder->hw_frames_ctx = av_buffer_ref(frames.Context);
            if (encoder->hw_frames_ctx == null)
            {
                throw new OutOfMemoryException();
            }

            encoder->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;
            encoder->color_range = AVColorRange.AVCOL_RANGE_MPEG;
            encoder->color_primaries = plan.DeliveryPrimaries == "bt2020" ? AVColorPrimaries.AVCOL_PRI_BT2020 : AVColorPrimaries.AVCOL_PRI_BT709;
            encoder->colorspace = plan.ColorMatrix == "bt2020nc" ? AVColorSpace.AVCOL_SPC_BT2020_NCL : AVColorSpace.AVCOL_SPC_BT709;
            encoder->color_trc = plan.DeliveryTransfer switch
            {
                "smpte2084" => AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084,
                "arib-std-b67" => AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67,
                "bt709" => AVColorTransferCharacteristic.AVCOL_TRC_BT709,
                _ => throw new NotSupportedException(plan.DeliveryTransfer)
            };
            encoder->chroma_sample_location = AVChromaLocation.AVCHROMA_LOC_LEFT;

            if (plan.Encoder == "hevc_nvenc")
            {
                SetOption("profile", plan.Profile);
            }
            else
            {
                encoder->profile = 0; // AV1 Main
            }
            if (configuration.BFrames is { } bf)
            {
                encoder->max_b_frames = bf;
            }
            if (configuration.GopFrames is { } gop)
            {
                encoder->gop_size = gop;
            }

            string mode = EncoderControl.Mode(configuration);
            SetOption("preset", EncoderControl.Speed(configuration));
            SetOption("rc", mode == "cbr" ? "cbr" : "vbr");
            if (mode == "cq")
            {
                encoder->bit_rate = 0;
                SetOption("cq", configuration.Crf.ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                encoder->bit_rate = configuration.VideoBitrate;
                encoder->rc_max_rate = mode == "cbr" ? configuration.VideoBitrate : configuration.MaximumVideoBitrate;
                encoder->rc_buffer_size = checked((int)(configuration.VbvBufferBits ?? configuration.VideoBitrate * 2));
            }
        }

        private void SetOption(string name, string value) => CheckCapability(av_opt_set(encoder->priv_data, name, value, 0), name);

        internal long RequiredSurfaces { get; }
        internal long Delay { get; }
        internal long FramesSent { get; private set; }
        internal long PacketsWritten => output.PacketsWritten;
        internal int SurfaceCount => frames.SurfaceCount;
        internal int AvailableSurfaces => frames.AvailableSurfaces;

        // 共存と参照返却の検証用。借用したポインターを Dispose 後まで保持する場合は呼び出し側で参照を取る。
        internal nint DeviceReference => frames.DeviceReference;
        internal nint[] GetSurfacePointers()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return frames.GetSurfacePointers();
        }

        // GPU 完了不明の面を保持したまま、トランザクションの一時ファイルだけを閉じる。
        public void AbortOutput() => output.Dispose();

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            try
            {
                output?.Dispose();
            }
            finally
            {
                var ownedPacket = packet;
                packet = null;
                av_packet_free(&ownedPacket);
                var ownedEncoder = encoder;
                encoder = null;
                avcodec_free_context(&ownedEncoder);
                frames.Dispose();
            }
        }
    }
}
