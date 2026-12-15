using FFmpeg.AutoGen;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.Vulkan
{
    // AVFrame を参照カウントで保持し、復号ワーカーが次のパケットへ進んでも画素面を再利用させない。
    internal sealed unsafe class FfmpegVulkanFrame : IDisposable
    {
        private nint frame;
        private FfmpegVulkanFrame(AVFrame* reference) => frame = (nint)reference;

        internal AVFrame* Frame => (AVFrame*)frame;
        internal AVHWFramesContext* FramesContext => (AVHWFramesContext*)Frame->hw_frames_ctx->data;
        internal bool IsLinear => ((VulkanProResInterop.Frames*)FramesContext->hwctx)->Tiling == 1;

        internal static bool Supports(AVFrame* source)
        {
            if (source->format != (int)AVPixelFormat.AV_PIX_FMT_VULKAN
                || source->hw_frames_ctx is null || source->data[0] is null)
            {
                return false;
            }

            var frames = (AVHWFramesContext*)source->hw_frames_ctx->data;
            return frames is not null && frames->sw_format == AVPixelFormat.AV_PIX_FMT_YUV422P10LE
                && frames->device_ctx is not null && frames->device_ctx->type == AVHWDeviceType.AV_HWDEVICE_TYPE_VULKAN;
        }

        internal static FfmpegVulkanFrame Retain(AVFrame* source)
        {
            var reference = ffmpeg.av_frame_clone(source);
            return reference is null ? throw new OutOfMemoryException("Could not retain the Vulkan ProRes frame.") : new(reference);
        }

        public void Dispose()
        {
            var reference = (AVFrame*)Interlocked.Exchange(ref frame, 0);
            ffmpeg.av_frame_free(&reference);
        }
    }
}

