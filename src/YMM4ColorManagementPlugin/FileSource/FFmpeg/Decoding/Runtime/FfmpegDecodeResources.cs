using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
// FFmpegの復号セッションが使うネイティブ資源を所有して解放する。
using FFmpeg.AutoGen;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.Vulkan;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Mapping;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Runtime
{
    internal sealed unsafe class FfmpegDecodeResources : IDisposable
    {
        private AVFormatContext* format;
        private AVCodecContext* decoder;
        private AVPacket* packet;
        private AVFrame* frame;
        private readonly bool hardwareDecoder;
        private readonly FfmpegD3D11VaDecoder.Configuration? hardwareConfiguration;
        private readonly int extraDecoderThreads;
        private int hardwareFrame;
        private int observedHardwareFrame;
        private int disposed;

        internal FfmpegDecodeResources(AVFormatContext* format, AVCodecContext* decoder, int streamIndex,
            CancellationTokenSource shutdown, FfmpegInterruptState interrupt, bool hardwareDecoder,
            FfmpegD3D11VaDecoder.Configuration? configuration = null, InputMemoryHost? memoryHost = null,
            int extraDecoderThreads = 0)
        {
            this.format = format;
            this.decoder = decoder;
            IsVulkanProResConfigured = FfmpegVulkanProResDecoder.IsConfigured(decoder);
            StreamIndex = streamIndex;
            Shutdown = shutdown;
            Interrupt = interrupt;
            this.hardwareDecoder = hardwareDecoder;
            hardwareConfiguration = configuration;
            this.extraDecoderThreads = extraDecoderThreads;
            MemoryHost = memoryHost;
            if (hardwareDecoder)
            {
                VideoInputResourceInventory.HardwareDecoderStarted();
            }
        }

        internal AVFormatContext* Format =>
            format is null ? throw new ObjectDisposedException(nameof(FfmpegDecodeResources)) : format;
        internal AVCodecContext* Decoder =>
            decoder is null ? throw new ObjectDisposedException(nameof(FfmpegDecodeResources)) : decoder;
        internal AVPacket* Packet =>
            packet is null ? throw new InvalidOperationException("The decode packet has not been allocated.") : packet;
        internal AVFrame* Frame =>
            frame is null ? throw new InvalidOperationException("The decode frame has not been allocated.") : frame;
        internal AVStream* Stream => Format->streams[StreamIndex];
        internal int StreamIndex
        {
            get;
        }
        internal bool IsHardwareDecoder => hardwareDecoder;
        internal bool IsVulkanProResConfigured { get; }
        internal InputMemoryHost? MemoryHost
        {
            get;
        }
        internal bool HasObservedHardwareFrame => Volatile.Read(ref observedHardwareFrame) != 0;
        internal bool IsJfifJpegPacket
        {
            get; private set;
        }
        private long jpegPacketPts = ffmpeg.AV_NOPTS_VALUE;
        private long jpegPacketDts = ffmpeg.AV_NOPTS_VALUE;
        internal void ResetSubmittedPacket()
        {
            IsJfifJpegPacket = false;
            jpegPacketPts = jpegPacketDts = ffmpeg.AV_NOPTS_VALUE;
        }
        internal bool IsJfifJpegFrame(AVFrame* decoded) => IsJfifJpegPacket && decoded is not null
            && jpegPacketPts != ffmpeg.AV_NOPTS_VALUE && decoded->pts == jpegPacketPts
            && (jpegPacketDts == ffmpeg.AV_NOPTS_VALUE || decoded->pkt_dts == jpegPacketDts);
        internal void TrackSubmittedPacket(AVPacket* submitted)
        {
            if (Decoder->codec_id == AVCodecID.AV_CODEC_ID_MJPEG)
            {
                IsJfifJpegPacket = submitted is not null && submitted->data is not null && submitted->size > 0
                    && FfmpegFrameContractMapper.IsJfifJpeg(new ReadOnlySpan<byte>(submitted->data, submitted->size));
                jpegPacketPts = submitted is null ? ffmpeg.AV_NOPTS_VALUE : submitted->pts;
                jpegPacketDts = submitted is null ? ffmpeg.AV_NOPTS_VALUE : submitted->dts;
            }
        }
        internal void SetObservedHardwareFrame(bool value) =>
            Volatile.Write(ref observedHardwareFrame, value ? 1 : 0);
        internal CancellationTokenSource Shutdown
        {
            get;
        }
        internal FfmpegInterruptState Interrupt
        {
            get;
        }

        internal void AllocateFrameWorkspace()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (packet is not null || frame is not null)
            {
                throw new InvalidOperationException("The decode workspace has already been allocated.");
            }

            packet = ffmpeg.av_packet_alloc();
            if (packet is not null)
            {
                FfmpegNativeOwnership.PacketAcquired();
            }

            frame = ffmpeg.av_frame_alloc();
            if (frame is not null)
            {
                FfmpegNativeOwnership.FrameAcquired();
            }

            if (packet is null || frame is null)
            {
                throw new OutOfMemoryException();
            }
        }

        internal void TrackDecodedFrame()
        {
            if ((AVPixelFormat)Frame->format == AVPixelFormat.AV_PIX_FMT_D3D11)
            {
                FfmpegD3D11VaFramePoolMemory.Admit(Frame);
            }

            if ((AVPixelFormat)Frame->format != AVPixelFormat.AV_PIX_FMT_D3D11
                || Interlocked.Exchange(ref hardwareFrame, 1) != 0)
            {
                return;
            }

            VideoInputResourceInventory.HardwareFrameStarted();
        }
        internal void ThrowMemoryFailure() => hardwareConfiguration?.ThrowMemoryFailure();

        internal void UnrefDecodedFrame()
        {
            ffmpeg.av_frame_unref(Frame);
            if (Interlocked.Exchange(ref hardwareFrame, 0) != 0)
            {
                VideoInputResourceInventory.HardwareFrameStopped();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            Shutdown.Cancel();
            if (Interlocked.Exchange(ref hardwareFrame, 0) != 0)
            {
                VideoInputResourceInventory.HardwareFrameStopped();
            }

            if (frame is not null)
            {
                var owned = frame;
                frame = null;
                ffmpeg.av_frame_free(&owned);
                FfmpegNativeOwnership.FrameReleased();
            }
            if (packet is not null)
            {
                var owned = packet;
                packet = null;
                ffmpeg.av_packet_free(&owned);
                FfmpegNativeOwnership.PacketReleased();
            }
            if (decoder is not null)
            {
                var owned = decoder;
                decoder = null;
                ffmpeg.avcodec_free_context(&owned);
                FfmpegDecoderThreading.Release(extraDecoderThreads);
                hardwareConfiguration?.Dispose();
                FfmpegNativeOwnership.DecoderReleased();
                if (hardwareDecoder)
                {
                    VideoInputResourceInventory.HardwareDecoderStopped();
                }
            }
            if (format is not null)
            {
                var owned = format;
                format = null;
                ffmpeg.avformat_close_input(&owned);
                FfmpegNativeOwnership.FormatReleased();
            }
            Interrupt.Dispose();
            Shutdown.Dispose();
        }
    }
}
