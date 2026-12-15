using System.Diagnostics;
using System.IO;
using FFmpeg.AutoGen;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Runtime;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Plans;
using static FFmpeg.AutoGen.ffmpeg;
using static YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Native.NativeEncodingError;
using Device = Vortice.Direct3D11.ID3D11Device;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Native
{
    /// <summary>同一デバイスの P010 面を順に借り、GPU の書き込み完了を呼び出し側が確認した後にエンコーダーへ渡します。</summary>
    internal abstract unsafe class D3D11VideoEncoder : INativeVideoEncoder
    {
        private readonly D3D11HardwareFrames frames;
        private readonly NativeMp4Output output;
        private AVCodecContext* encoder;
        private AVPacket* packet;
        private bool disposed;
        private bool flushing;
        private bool flushSubmitted;
        private bool drained;
        private bool acceptanceUnknown;
        private readonly string name;
        protected AVCodecContext* Encoder => encoder;
        protected D3D11HardwareFrames Frames => frames;
        protected delegate void ConfigureCodec(AVCodecContext* context, ResolvedEncodingPlan plan);

        protected D3D11VideoEncoder(Device device, ResolvedEncodingPlan plan, string outputPath, int surfaceLimit, ConfigureCodec configureCodec)
        {
            name = plan.Encoder;
            if (plan.InputPixelFormat != "p010le"
                || plan.Layout.Range != "limited" || plan.Layout.ChromaLocation != "left")
            {
                throw new NotSupportedException($"{name} requires limited-range P010 with left chroma siting.");
            }

            var codec = avcodec_find_encoder_by_name(plan.Encoder);
            if (codec == null)
            {
                throw new NativeInputNotSupportedException("encoder-missing", plan.Encoder);
            }

            InputCapability = NativeEncoderInputCapability.Require(codec, plan.Encoder, FfmpegNativeRuntime.CanQueryPixelFormats);
            frames = new(device, plan.Layout.Width, plan.Layout.Height, surfaceLimit);
            try
            {
                encoder = avcodec_alloc_context3(codec);
                packet = av_packet_alloc();
                if (encoder == null || packet == null)
                {
                    throw new OutOfMemoryException();
                }

                Configure(plan);
                configureCodec(encoder, plan);
                CheckCapability(avcodec_open2(encoder, codec, null), $"avcodec_open2 ({plan.Encoder})");
                output = new(plan, encoder, outputPath);
            }
            catch (Exception primary)
            {
                Rollback(primary, ReleaseResources);
                throw;
            }
        }

        public string InputCapability { get; }
        public long? AcceptedFrames => acceptanceUnknown ? null : FramesSent;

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
                if (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(10))
                {
                    throw new TimeoutException($"{name} did not release any of {SurfaceCount} P010 surfaces.");
                }
                if (!Drain(flush: false, token))
                {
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
            FramesSent++;
            av_frame_unref(frame);
            output.Accept(pts);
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
            flushSubmitted = true;
            Drain(flush: true, token);
            drained = true;
            VerifyReturnedInputs();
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

        private void Submit(AVFrame* frame, CancellationToken token, bool discard = false)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int result = avcodec_send_frame(encoder, frame);
                if (result != AVERROR(EAGAIN))
                {
                    // FFmpeg がフレームを保持した後の圧縮エラーも同じ API から返る。
                    acceptanceUnknown |= frame != null && result < 0;
                    Check(result, "Send video frame");
                    return;
                }

                // 受理前のフレームはそのまま保持し、先行分のパケットを受け取ってから再送する。
                if (!Drain(flush: false, token, discard))
                {
                    throw new InvalidDataException($"{name} cannot accept input or produce output.");
                }
            }
        }

        private bool Drain(bool flush, CancellationToken token, bool discard = false)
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

                Check(result, "Receive video packet");
                if (discard)
                {
                    av_packet_unref(packet);
                }
                else
                {
                    output.Write(packet, token);
                }
                received = true;
            }
        }

        private void Configure(ResolvedEncodingPlan plan)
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
        }

        protected static void SetOption(AVCodecContext* encoder, string name, string value)
            => CheckCapability(av_opt_set(encoder->priv_data, name, value, 0), name);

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

        protected void DiscardPackets(CancellationToken token)
        {
            // 通常の終了処理が途中で失敗した場合、受理済みの flush は再送しない。
            av_packet_unref(packet);
            if (!flushSubmitted)
            {
                Submit(null, token, discard: true);
                flushSubmitted = true;
            }
            Drain(flush: true, token, discard: true);
            drained = true;
        }

        protected virtual void VerifyReturnedInputs() { }
        protected virtual void ReturnInputs(bool needsDrain) { }

        // GPU 完了不明の面は所有したまま、受理済み入力を回収し、一時ファイルを閉じる。
        public void AbortOutput()
        {
            try
            {
                output.Dispose();
            }
            finally
            {
                ReturnInputs((FramesSent > 0 || acceptanceUnknown) && !drained);
                if (acceptanceUnknown)
                {
                    av_frame_unref(frames.Input);
                    if (AvailableSurfaces != SurfaceCount)
                    {
                        throw new NativeSurfacesInUseException($"{name} did not return all P010 surfaces after a failed submission.");
                    }
                }
            }
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            try
            {
                AbortOutput();
            }
            catch (NativeSurfacesInUseException)
            {
                // NativeVideoOutput が予約とエンコーダーをまとめて隔離する。
                throw;
            }
            catch
            {
                ReleaseResources();
                throw;
            }

            ReleaseResources();
        }

        private void ReleaseResources()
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
