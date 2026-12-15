using FFmpeg.AutoGen;
using static FFmpeg.AutoGen.ffmpeg;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Native
{
    internal static unsafe class NativeEncoderInputCapability
    {
        // libavcodec/codec.h の AV_CODEC_HW_CONFIG_METHOD_HW_FRAMES_CTX。
        private const int HardwareFramesContext = 1 << 1;

        internal static string Require(AVCodec* codec, string encoder, bool canQueryPixelFormats)
        {
            bool? hardware = null;
            for (int i = 0; ; i++)
            {
                var config = avcodec_get_hw_config(codec, i);
                if (config == null)
                {
                    break;
                }

                hardware = config->device_type == AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA
                    && config->pix_fmt == AVPixelFormat.AV_PIX_FMT_D3D11
                    && (config->methods & HardwareFramesContext) != 0;
                if (hardware == true)
                {
                    break;
                }
            }

            bool? pixelFormats = null;
            int? queryError = null;
            if (canQueryPixelFormats)
            {
                void* formats = null;
                int count = 0;
                int result = avcodec_get_supported_config(null, codec, AVCodecConfig.AV_CODEC_CONFIG_PIX_FORMAT,
                    0, &formats, &count);
                if (result < 0)
                {
                    queryError = result;
                }
                else if (formats != null && count > 0)
                {
                    pixelFormats = false;
                    foreach (var format in new ReadOnlySpan<AVPixelFormat>(formats, count))
                    {
                        if (format == AVPixelFormat.AV_PIX_FMT_D3D11)
                        {
                            pixelFormats = true;
                            break;
                        }
                    }
                }
            }

            var (reason, supported) = Evaluate(hardware, pixelFormats);
            string detail = $"hw_frames_ctx={hardware?.ToString() ?? "unknown"}, d3d11={pixelFormats?.ToString() ?? "unknown"}";
            if (queryError is { } error)
            {
                detail += $", query={error}";
            }
            if (!supported)
            {
                throw new NativeInputNotSupportedException(reason, $"{encoder}: {detail}");
            }

            return detail;
        }

        internal static (string Reason, bool Supported) Evaluate(bool? hardwareFrames, bool? pixelFormats)
            => hardwareFrames == false ? ("encoder-d3d11-frames", false)
                : pixelFormats == false ? ("encoder-d3d11-format", false)
                : (hardwareFrames == true && pixelFormats == true ? "encoder-d3d11-confirmed" : "encoder-d3d11-incomplete", true);
    }

    internal sealed class NativeInputNotSupportedException(string operation, string message) : NotSupportedException(message)
    {
        internal string Operation { get; } = operation;
    }
}
