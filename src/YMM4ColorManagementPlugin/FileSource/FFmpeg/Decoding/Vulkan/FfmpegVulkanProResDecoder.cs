using FFmpeg.AutoGen;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.Vulkan;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.Vulkan
{
    internal static unsafe class FfmpegVulkanProResDecoder
    {
        private const int HardwareDeviceContextMethod = 0x01;

        internal static bool TryConfigure(AVCodecContext* decoder, AVCodec* codec, (string Name, long Luid, uint VendorId, uint DeviceId)? displayAdapter)
        {
            // 共有経路は不透明な 4:2:2 の 3 面を使う。4444 の第 4 面はソフトウェア復号で保持する。
            if (decoder->codec_id != AVCodecID.AV_CODEC_ID_PRORES
                || decoder->pix_fmt != AVPixelFormat.AV_PIX_FMT_YUV422P10LE
                || displayAdapter is not { } adapter
                || string.IsNullOrWhiteSpace(adapter.Name)
                || !VulkanProResInterop.SupportsRuntime)
            {
                return false;
            }

            // この Intel GPU は共有面の機能を報告するが、同梱 FFmpeg の ProRes Vulkan 復号でクラッシュする。
            if ((adapter.VendorId, adapter.DeviceId) == (0x8086u, 0xA780u))
            {
                return false;
            }

            for (var i = 0; ; i++)
            {
                var config = ffmpeg.avcodec_get_hw_config(codec, i);
                if (config is null)
                {
                    return false;
                }

                if (config->device_type == AVHWDeviceType.AV_HWDEVICE_TYPE_VULKAN
                    && config->pix_fmt == AVPixelFormat.AV_PIX_FMT_VULKAN
                    && (config->methods & HardwareDeviceContextMethod) != 0)
                {
                    break;
                }
            }

            AVBufferRef* device = null;
            try
            {
                // Vulkan の列挙順には依存せず、D3D11 の描画アダプターと同じデバイスだけで開く。
                if (ffmpeg.av_hwdevice_ctx_create(&device, AVHWDeviceType.AV_HWDEVICE_TYPE_VULKAN,
                        adapter.Name, null, 0) < 0 || device is null)
                {
                    return false;
                }

                var hardware = (AVHWDeviceContext*)device->data;
                var vulkan = (VulkanProResInterop.DecoderDevice*)hardware->hwctx;
                if (!VulkanProResInterop.CanShare(vulkan, adapter.Luid, decoder->width, decoder->height))
                {
                    return false;
                }

                decoder->hw_device_ctx = device;
                device = null;
                return true;
            }
            finally { ffmpeg.av_buffer_unref(&device); }
        }

        internal static bool IsConfigured(AVCodecContext* decoder) =>
            decoder->codec_id == AVCodecID.AV_CODEC_ID_PRORES
            && decoder->hw_device_ctx is not null
            && ((AVHWDeviceContext*)decoder->hw_device_ctx->data)->type == AVHWDeviceType.AV_HWDEVICE_TYPE_VULKAN;
    }
}
