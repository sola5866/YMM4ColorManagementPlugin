using FFmpeg.AutoGen;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.Vulkan
{
    internal static unsafe class FfmpegVulkanProResDecoder
    {
        private const int HardwareDeviceContextMethod = 0x01;

        // 素材を閉じた後も同じ GPU の次の素材で再利用する。linear_images はデバイス作成時に固定される。
        private static readonly object deviceGate = new();
        private static readonly Dictionary<(long Luid, bool Linear), nint> devices = new();
        private static bool shuttingDown;

        static FfmpegVulkanProResDecoder()
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown();
        }

        internal static Action? BeforeDeviceCreationForTests;

        internal static bool TryConfigure(AVCodecContext* decoder, AVCodec* codec,
            (string Name, long Luid, uint VendorId, uint DeviceId)? displayAdapter, bool linear)
        {
            // 共有経路は不透明な 4:2:2 の 3 面を使う。4444 の第 4 面はソフトウェア復号で保持する。
            if (decoder->codec_id != AVCodecID.AV_CODEC_ID_PRORES
                || decoder->pix_fmt != AVPixelFormat.AV_PIX_FMT_YUV422P10LE
                || displayAdapter is not { } adapter
                || string.IsNullOrWhiteSpace(adapter.Name)
                || !VulkanProResInterop.SupportsRuntime
                || !VulkanProResCompatibility.CanAttempt(new(adapter.VendorId, adapter.DeviceId)))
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

            // 初回生成を直列化する。キューの排他は FFmpeg の LockQueue に任せる。
            lock (deviceGate)
            {
                if (shuttingDown)
                {
                    return false;
                }

                var key = (adapter.Luid, linear);
                if (devices.TryGetValue(key, out var cached))
                {
                    var reference = (AVBufferRef*)cached;
                    if (!CanShare(reference, adapter.Luid, decoder))
                    {
                        return false;
                    }
                    decoder->hw_device_ctx = Retain(reference);
                    return true;
                }

                AVBufferRef* device = CreateDevice(adapter.Name, linear);
                try
                {
                    if (device is null || !CanShare(device, adapter.Luid, decoder))
                    {
                        return false;
                    }

                    // 辞書と各デコーダーが AVBufferRef を1本ずつ所有する。
                    devices.Add(key, (nint)device);
                    var shared = device;
                    device = null;
                    decoder->hw_device_ctx = Retain(shared);
                    return true;
                }
                finally
                {
                    ffmpeg.av_buffer_unref(&device);
                }
            }
        }

        private static AVBufferRef* Retain(AVBufferRef* device)
        {
            var reference = ffmpeg.av_buffer_ref(device);
            return reference is null ? throw new OutOfMemoryException("Could not retain the Vulkan device.") : reference;
        }

        private static bool CanShare(AVBufferRef* device, long luid, AVCodecContext* decoder)
        {
            var hardware = (AVHWDeviceContext*)device->data;
            return VulkanProResInterop.CanShare((VulkanProResInterop.DecoderDevice*)hardware->hwctx,
                luid, decoder->width, decoder->height);
        }

        private static AVBufferRef* CreateDevice(string name, bool linear)
        {
            AVBufferRef* device = null;
            AVDictionary* options = null;
            try
            {
                if (ffmpeg.av_dict_set(&options, "device_extensions",
                    "VK_KHR_win32_keyed_mutex+VK_KHR_external_memory_win32", 0) < 0)
                {
                    throw new OutOfMemoryException("Could not request FFmpeg's Vulkan sharing extensions.");
                }

                if (linear && ffmpeg.av_dict_set(&options, "linear_images", "1", 0) < 0)
                {
                    throw new OutOfMemoryException("Could not set FFmpeg's Vulkan linear_images option.");
                }

                // Vulkan の列挙順には依存せず、D3D11 の描画アダプターと同じデバイスだけで開く。
                BeforeDeviceCreationForTests?.Invoke();
                if (ffmpeg.av_hwdevice_ctx_create(&device, AVHWDeviceType.AV_HWDEVICE_TYPE_VULKAN,
                        name, options, 0) < 0)
                {
                    return null;
                }

                var created = device;
                device = null;
                return created;
            }
            finally
            {
                ffmpeg.av_dict_free(&options);
                ffmpeg.av_buffer_unref(&device);
            }
        }

        // 退役中の旧デバイスから届いた喪失通知で、同じ LUID の新しいデバイスを外さない。
        internal static void Invalidate(AVHWDeviceContext* context)
        {
            lock (deviceGate)
            {
                foreach (var (key, pointer) in devices)
                {
                    var reference = (AVBufferRef*)pointer;
                    if (reference->data == (byte*)context)
                    {
                        devices.Remove(key);
                        ffmpeg.av_buffer_unref(&reference);
                        return;
                    }
                }
            }
        }

        private static void Shutdown()
        {
            // 起動処理がドライバー内で停止して隔離された場合、終了時にその処理を再び待たない。
            if (!Monitor.TryEnter(deviceGate))
            {
                return;
            }
            try
            {
                shuttingDown = true;
                foreach (var pointer in devices.Values)
                {
                    var reference = (AVBufferRef*)pointer;
                    ffmpeg.av_buffer_unref(&reference);
                }
                devices.Clear();
            }
            finally
            {
                Monitor.Exit(deviceGate);
            }
        }

        internal static bool IsConfigured(AVCodecContext* decoder) =>
            decoder->codec_id == AVCodecID.AV_CODEC_ID_PRORES
            && decoder->hw_device_ctx is not null
            && ((AVHWDeviceContext*)decoder->hw_device_ctx->data)->type == AVHWDeviceType.AV_HWDEVICE_TYPE_VULKAN;
    }
}
