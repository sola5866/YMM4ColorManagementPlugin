using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
// FFmpegのD3D11VAハードウェア復号器を構成する。
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11
{
    internal static unsafe class FfmpegD3D11VaDecoder
    {
        private const int HardwareDeviceContextMethod = 0x01;
        private static readonly AVCodecContext_get_format FormatSelector = SelectFormat;
        private static readonly AVCodecContext_get_format_func FormatSelectorFunction = new()
        {
            Pointer = Marshal.GetFunctionPointerForDelegate(FormatSelector),
        };
        private static int forceInitializationFailureForTests;
        private static int forceDecoderOpenFailureForTests;
        internal static int LiveConfigurationsForTests;

        internal sealed class Configuration : IDisposable
        {
            private GCHandle handle;
            private Exception? memoryFailure;
            internal readonly InputMemoryHost? Host;
            internal Configuration(InputMemoryHost? host)
            {
                Host = host;
                handle = GCHandle.Alloc(this);
                Interlocked.Increment(ref LiveConfigurationsForTests);
            }
            internal nint Opaque => GCHandle.ToIntPtr(handle);
            internal bool MemoryFailed => Volatile.Read(ref memoryFailure) is not null;
            internal void Record(Exception error)
            {
                if (error is InputMemoryLimitException or ObjectDisposedException or OutOfMemoryException)
                {
                    Interlocked.CompareExchange(ref memoryFailure, error, null);
                }
            }
            internal void ThrowMemoryFailure()
            {
                var error = Volatile.Read(ref memoryFailure);
                if (error is null)
                {
                    return;
                }

                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            }
            public void Dispose()
            {
                if (handle.IsAllocated)
                {
                    handle.Free();
                    Interlocked.Decrement(ref LiveConfigurationsForTests);
                }
            }
        }
        internal static bool TryConfigure(AVCodecContext* decoder, AVCodec* codec, out Configuration? configuration, InputMemoryHost? host = null)
        {
            configuration = null;
            ArgumentNullException.ThrowIfNull(decoder);
            ArgumentNullException.ThrowIfNull(codec);
            if (Volatile.Read(ref forceInitializationFailureForTests) != 0
                || !HasDeviceContextConfiguration(codec))
            {
                return false;
            }

            AVBufferRef* device = null;
            var result = ffmpeg.av_hwdevice_ctx_create(
                &device,
                AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA,
                null!,
                null,
                0);
            if (result < 0 || device is null)
            {
                if (device is not null)
                {
                    ffmpeg.av_buffer_unref(&device);
                }

                return false;
            }

            Configuration? prepared = null;
            try
            {
                if (decoder->opaque is not null)
                {
                    throw new InvalidOperationException("decoder-configuration-opaque-already-owned");
                }

                prepared = new(host);
                decoder->opaque = (void*)prepared.Opaque;
                decoder->get_format = FormatSelectorFunction;
                decoder->hw_device_ctx = device;
                configuration = prepared;
                return true;
            }
            catch { prepared?.Dispose(); ffmpeg.av_buffer_unref(&device); throw; }
        }

        internal static bool IsHardwareFrame(AVFrame* frame) =>
            frame is not null && (AVPixelFormat)frame->format == AVPixelFormat.AV_PIX_FMT_D3D11;

        internal static long? GetAdapterLuid(AVFrame* frame)
        {
            if (!IsHardwareFrame(frame) || frame->data[0] is null)
            {
                return null;
            }

            var pointer = (nint)frame->data[0];
            Marshal.AddRef(pointer);
            Vortice.Direct3D11.ID3D11Texture2D texture;
            try
            {
                texture = new Vortice.Direct3D11.ID3D11Texture2D(pointer);
            }
            catch
            {
                Marshal.Release(pointer);
                throw;
            }
            using (texture)
            using (var resource = texture.QueryInterface<IDXGIResource>())
            using (var dxgiDevice = resource.GetDevice<IDXGIDevice>())
            {
                dxgiDevice.GetAdapter(out var adapter).CheckError();
                using (adapter)
                {
                    return adapter.Description.Luid;
                }
            }
        }

        internal static void SetForceInitializationFailureForTests(bool value) =>
            Volatile.Write(ref forceInitializationFailureForTests, value ? 1 : 0);

        internal static bool ConsumeForcedDecoderOpenFailureForTests() =>
            Interlocked.Exchange(ref forceDecoderOpenFailureForTests, 0) != 0;

        internal static void SetForceDecoderOpenFailureForTests(bool value) =>
            Volatile.Write(ref forceDecoderOpenFailureForTests, value ? 1 : 0);

        internal static bool HasDeviceContextConfiguration(AVCodec* codec)
        {
            for (var index = 0; ; index++)
            {
                var configuration = ffmpeg.avcodec_get_hw_config(codec, index);
                if (configuration is null)
                {
                    return false;
                }

                if (configuration->device_type == AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA
                    && configuration->pix_fmt == AVPixelFormat.AV_PIX_FMT_D3D11
                    && (configuration->methods & HardwareDeviceContextMethod) != 0)
                {
                    return true;
                }
            }
        }

        private static AVPixelFormat SelectFormat(AVCodecContext* decoder, AVPixelFormat* formats)
        {
            Configuration? configuration = null;
            try
            {
                configuration = decoder->opaque is null ? null : GCHandle.FromIntPtr((nint)decoder->opaque).Target as Configuration;
                if (configuration?.MemoryFailed == true)
                {
                    return AVPixelFormat.AV_PIX_FMT_NONE;
                }

                return SelectFormatCore(decoder, formats, configuration);
            }
            catch (Exception error) { configuration?.Record(error); return AVPixelFormat.AV_PIX_FMT_NONE; }
        }
        private static AVPixelFormat SelectFormatCore(AVCodecContext* decoder, AVPixelFormat* formats, Configuration? configuration)
        {
            if (formats is null)
            {
                return AVPixelFormat.AV_PIX_FMT_NONE;
            }

            var software = AVPixelFormat.AV_PIX_FMT_NONE;
            for (var current = formats; *current != AVPixelFormat.AV_PIX_FMT_NONE; current++)
            {
                if (*current == AVPixelFormat.AV_PIX_FMT_D3D11)
                {
                    FfmpegD3D11VaFramePoolMemory.Initialize(decoder, configuration?.Host);
                    return *current;
                }
                if (software == AVPixelFormat.AV_PIX_FMT_NONE
                    && *current is AVPixelFormat.AV_PIX_FMT_YUV420P
                        or AVPixelFormat.AV_PIX_FMT_YUV420P10LE
                        or AVPixelFormat.AV_PIX_FMT_YUV420P12LE
                        or AVPixelFormat.AV_PIX_FMT_YUV422P
                        or AVPixelFormat.AV_PIX_FMT_YUV422P10LE
                        or AVPixelFormat.AV_PIX_FMT_YUV422P12LE
                        or AVPixelFormat.AV_PIX_FMT_YUV444P
                        or AVPixelFormat.AV_PIX_FMT_YUV444P10LE
                        or AVPixelFormat.AV_PIX_FMT_YUV444P12LE
                        or AVPixelFormat.AV_PIX_FMT_NV12
                        or AVPixelFormat.AV_PIX_FMT_P010LE
                        or AVPixelFormat.AV_PIX_FMT_BGRA
                        or AVPixelFormat.AV_PIX_FMT_RGBA)
                {
                    software = *current;
                }
            }
            // 形式の変更やハードウェアの初期化失敗後に、FFmpeg が再度形式を問い合わせる場合がある。
            // D3D11 を利用できない場合は、呼び出し側が新しいソフトウェアデコーダーを開けるようにする。
            return software;
        }
    }
}
