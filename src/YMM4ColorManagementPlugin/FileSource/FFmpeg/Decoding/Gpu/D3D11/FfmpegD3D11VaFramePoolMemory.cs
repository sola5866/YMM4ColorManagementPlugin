using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using Device = Vortice.Direct3D11.ID3D11Device;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11
{
    // AVHWFramesContext の参照カウントでメモリ予約を管理する。
    // デコーダーを閉じた後にコピー処理が保持する AVFrame の複製も同じ予約を維持する。
    internal static unsafe class FfmpegD3D11VaFramePoolMemory
    {
        private static readonly AVHWFramesContext_free freeCallback = Free;
        private static readonly AVHWFramesContext_free_func freeFunction = new() { Pointer = Marshal.GetFunctionPointerForDelegate(freeCallback) };
        internal static long LivePoolsForTests, ChargedBytesForTests, ReturnsForTests;
        internal static Action<nint>? BeforeInitializeForTests;
        internal static Func<int>? InitializeResultForTests;
        private static Exception? callbackFailure;
        internal static Exception? CallbackFailureForTests => Volatile.Read(ref callbackFailure);
        private sealed class Pool(long bytes, InputMemoryHost? initialHost)
        {
            private readonly object gate = new();
            private InputMemoryAllocation? claim;
            private bool initialized, freed, isolated;
            internal bool NeedsAdmission
            {
                get
                {
                    lock (gate)
                    {
                        return !freed && claim is null;
                    }
                }
            }
            internal void Admit(Device device)
            {
                lock (gate)
                {
                    if (freed)
                    {
                        throw new ObjectDisposedException(nameof(Pool));
                    }

                    if (claim is not null)
                    {
                        return;
                    }

                    var budget = initialHost is null ? null : InputResourceMemory.For(device, host: initialHost);
                    if (budget is null)
                    {
                        return;
                    }

                    var pending = budget.Reserve(bytes, 0, "ffmpeg-decoder-frame-pool", alreadyAllocated: initialized);
                    try
                    {
                        if (initialized)
                        {
                            pending.Commit();
                        }

                        if (isolated)
                        {
                            pending.Isolate();
                        }

                        claim = pending;
                        Interlocked.Add(ref ChargedBytesForTests, bytes);
                    }
                    catch { pending.Dispose(); throw; }
                }
            }
            internal void Initialized()
            {
                lock (gate)
                {
                    claim?.Commit();
                    initialized = true;
                }
            }
            internal void Isolate()
            {
                lock (gate)
                {
                    isolated = true;
                    claim?.Isolate();
                }
            }
            internal void Return()
            {
                lock (gate)
                {
                    if (freed)
                    {
                        throw new InvalidOperationException("decoder-pool-double-return");
                    }

                    freed = true;
                    try
                    {
                        claim?.Dispose();
                    }
                    finally { if (claim is not null) { Interlocked.Add(ref ChargedBytesForTests, -bytes); } claim = null; Interlocked.Decrement(ref LivePoolsForTests); Interlocked.Increment(ref ReturnsForTests); }
                }
            }
        }
        internal static void Initialize(AVCodecContext* decoder, InputMemoryHost? host)
        {
            AVBufferRef* frames = null;
            Pool? untransferred = null;
            try
            {
                var result = ffmpeg.avcodec_get_hw_frames_parameters(decoder, decoder->hw_device_ctx, AVPixelFormat.AV_PIX_FMT_D3D11, &frames);
                if (result < 0 || frames is null)
                {
                    throw new NotSupportedException("decoder-hardware-frame-parameters:" + result);
                }

                var context = (AVHWFramesContext*)frames->data;
                if (context->free.Pointer != 0 || context->user_opaque is not null || context->pool is not null)
                {
                    throw new NotSupportedException("decoder-hardware-frame-owner-already-set");
                }
                // FFmpeg 8 の既定の ff_decode_get_hw_frames_ctx と同じ数にする。
                // 追加サーフェスとフレーム並列処理用サーフェスは、パラメーター取得 API が既に加算している。
                if (context->initial_pool_size > 0)
                {
                    context->initial_pool_size = checked(context->initial_pool_size + 3);
                }

                if (context->initial_pool_size is < 1 or > 64)
                {
                    throw new NotSupportedException("decoder-d3d11-surface-count-capability:" + context->initial_pool_size);
                }

                var pixels = checked((long)context->width * context->height);
                if (context->width < 1 || context->height < 1)
                {
                    throw new NotSupportedException("decoder-hardware-frame-dimensions");
                }

                var frameBytes = context->sw_format switch
                {
                    AVPixelFormat.AV_PIX_FMT_NV12 => checked(pixels * 3 / 2),
                    AVPixelFormat.AV_PIX_FMT_P010LE or AVPixelFormat.AV_PIX_FMT_P012LE => checked(pixels * 3),
                    AVPixelFormat.AV_PIX_FMT_YUYV422 => checked(pixels * 2),
                    AVPixelFormat.AV_PIX_FMT_Y210LE or AVPixelFormat.AV_PIX_FMT_Y212LE or AVPixelFormat.AV_PIX_FMT_VUYX
                        or AVPixelFormat.AV_PIX_FMT_XV30LE or AVPixelFormat.AV_PIX_FMT_BGRA or AVPixelFormat.AV_PIX_FMT_RGBA
                        or AVPixelFormat.AV_PIX_FMT_X2BGR10LE => checked(pixels * 4),
                    AVPixelFormat.AV_PIX_FMT_XV36LE => checked(pixels * 8),
                    _ => throw new NotSupportedException("decoder-hardware-pool-format:" + context->sw_format)
                };
                untransferred = new(checked(frameBytes * context->initial_pool_size), host);
                Interlocked.Increment(ref LivePoolsForTests);
                var deviceContext = (AVHWDeviceContext*)decoder->hw_device_ctx->data;
                var d3d = (AVD3D11VADeviceContext*)deviceContext->hwctx;
                using (var device = RetainDevice((nint)d3d->device))
                {
                    untransferred.Admit(device);
                }

                var handle = GCHandle.Alloc(untransferred);
                context->user_opaque = (void*)GCHandle.ToIntPtr(handle);
                context->free = freeFunction;
                var owner = untransferred;
                untransferred = null; // 予約を解放するのはネイティブの解放コールバックだけ。
                BeforeInitializeForTests?.Invoke((nint)context);
                result = InitializeResultForTests?.Invoke() ?? ffmpeg.av_hwframe_ctx_init(frames);
                if (result == ffmpeg.AVERROR(ffmpeg.ENOMEM))
                {
                    throw new InputMemoryLimitException("decoder-native-frame-pool-allocation");
                }

                if (result < 0)
                {
                    throw new InputMemoryLimitException("decoder-native-frame-pool-initialization:" + result + ":capacity-or-driver-unconfirmed");
                }

                owner.Initialized();
                ffmpeg.av_buffer_unref(&decoder->hw_frames_ctx);
                decoder->hw_frames_ctx = frames;
                frames = null;
            }
            finally
            {
                if (frames is not null)
                {
                    ffmpeg.av_buffer_unref(&frames);
                }

                untransferred?.Return();
            }
        }
        internal static void Admit(AVFrame* frame)
        {
            var owner = Owner(frame);
            if (owner is null || !owner.NeedsAdmission)
            {
                return;
            }
            // ホストに後から接続するときは確保済みのプールを引き継ぐ。
            // DXGI の CurrentUsage に含まれる容量を二重に加算しない。
            var pointer = (nint)frame->data[0];
            if (pointer == 0)
            {
                throw new InvalidOperationException("decoder-pool-frame-texture-unavailable");
            }

            Marshal.AddRef(pointer);
            Vortice.Direct3D11.ID3D11Texture2D texture;
            try
            {
                texture = new(pointer);
            }
            catch { Marshal.Release(pointer); throw; }
            using (texture)
            using (var device = texture.Device.QueryInterface<Device>())
            {
                owner.Admit(device);
            }
        }
        internal static void NativeReturnFailed(AVFrame* frame) => Owner(frame)?.Isolate();
        private static Pool? Owner(AVFrame* frame)
        {
            var context = frame is null || frame->hw_frames_ctx is null ? null : (AVHWFramesContext*)frame->hw_frames_ctx->data;
            return context is not null && context->free.Pointer == freeFunction.Pointer && context->user_opaque is not null
                ? GCHandle.FromIntPtr((nint)context->user_opaque).Target as Pool : null;
        }
        private static Device RetainDevice(nint pointer)
        {
            if (pointer == 0)
            {
                throw new NotSupportedException("decoder-hardware-device-unavailable");
            }

            Marshal.AddRef(pointer);
            try
            {
                return new(pointer);
            }
            catch { Marshal.Release(pointer); throw; }
        }
        private static void Free(AVHWFramesContext* context)
        {
            try
            {
                var handle = GCHandle.FromIntPtr((nint)context->user_opaque);
                context->user_opaque = null;
                try
                {
                    ((Pool)handle.Target!).Return();
                }
                finally { handle.Free(); }
            }
            catch (Exception error) { Interlocked.CompareExchange(ref callbackFailure, error, null); }
        }
    }
}
