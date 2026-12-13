// D3D11VA 表面のコピーと、その完了までに必要な参照を管理する。
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Retirement;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;
using AVFrame = FFmpeg.AutoGen.AVFrame;
using AVHWFramesContext = FFmpeg.AutoGen.AVHWFramesContext;
using AVPixelFormat = FFmpeg.AutoGen.AVPixelFormat;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11
{
    internal sealed class FfmpegD3D11VaPendingCopy : IDisposable
    {
        private static long mergedCopyCompletions;
        private static long standaloneFenceCompletions;
        internal static Action? AfterSourceReturnForTests;
        internal static Action? BeforeDestinationAllocationForTests;

        internal static long MergedCopyCompletions => Interlocked.Read(ref mergedCopyCompletions);
        internal static long StandaloneFenceCompletions => Interlocked.Read(ref standaloneFenceCompletions);

        private readonly object gate = new();
        private readonly TaskCompletionSource cleanupCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly FfmpegD3D11VaSelectedFrame? decoderFrame;
        private readonly ID3D11Texture2D? source;
        private readonly FfmpegD3D11VaCopyDeviceResources? sharedDevice;
        private readonly D3D11PendingCanonicalCompletion.DeviceResources? queue;
        private readonly DecodedGpuSurfaceViews? destinationViews;
        private readonly GpuWaitProbe.WaitTrace? waitTrace;
        private readonly bool mergeWithConversion;
        private readonly bool reservedCompletion;
        private readonly Format inputFormat;
        private readonly int slice;
        private readonly int width;
        private readonly int height;
        private ID3D11Texture2D? destination;
        private InputMemoryShare? destinationMemory;
        private ID3D11Query? query;
        private IDisposable? pendingLifetime;
        private ulong fenceValueBeforeCopy;
        private ulong standaloneFenceValue;
        private bool submitted;
        private bool markerSubmitted;
        private bool completionConfirmed;
        private bool deviceRemoved;
        private bool abandoned;
        private bool released;

        internal unsafe FfmpegD3D11VaPendingCopy(AVFrame* frame, FfmpegD3D11VaCopyDeviceResourcePool? pool = null,
            IDisposable? pendingLifetime = null, bool deferMarker = false)
        {
            this.pendingLifetime = pendingLifetime;
            try
            {
                pool?.TrackCleanup(CleanupCompletion);
                waitTrace = GpuWaitProbe.Begin("decoder-copy");
                decoderFrame = new FfmpegD3D11VaSelectedFrame(frame);
                var sliceValue = (nint)frame->data[1];
                if (frame->data[0] is null || sliceValue < 0 || sliceValue > int.MaxValue)
                {
                    throw new NotSupportedException("The D3D11VA decoder surface or slice is unavailable.");
                }

                slice = checked((int)sliceValue);
                width = frame->width;
                height = frame->height;
                source = RetainSource((nint)frame->data[0]);
                var description = source.Description;
                inputFormat = description.Format;
                var framesContext = frame->hw_frames_ctx is null
                    ? null : (AVHWFramesContext*)frame->hw_frames_ctx->data;
                var expectedFormat = framesContext is not null
                    && framesContext->format == AVPixelFormat.AV_PIX_FMT_D3D11
                    ? framesContext->sw_format switch
                    {
                        AVPixelFormat.AV_PIX_FMT_NV12 => Format.NV12,
                        AVPixelFormat.AV_PIX_FMT_P010LE => Format.P010,
                        AVPixelFormat.AV_PIX_FMT_P012LE => Format.P016,
                        AVPixelFormat.AV_PIX_FMT_YUYV422 => Format.YUY2,
                        AVPixelFormat.AV_PIX_FMT_Y210LE => Format.Y210,
                        AVPixelFormat.AV_PIX_FMT_Y212LE => Format.Y216,
                        AVPixelFormat.AV_PIX_FMT_VUYX => Format.AYUV,
                        AVPixelFormat.AV_PIX_FMT_XV30LE => Format.Y410,
                        AVPixelFormat.AV_PIX_FMT_XV36LE => Format.Y416,
                        AVPixelFormat.AV_PIX_FMT_BGRA => Format.B8G8R8A8_UNorm,
                        AVPixelFormat.AV_PIX_FMT_RGBA => Format.R8G8B8A8_UNorm,
                        AVPixelFormat.AV_PIX_FMT_X2BGR10LE => Format.R10G10B10A2_UNorm,
                        _ => Format.Unknown,
                    }
                    : Format.Unknown;
                var requiresEvenWidth = inputFormat is Format.NV12 or Format.P010 or Format.P016
                    or Format.YUY2 or Format.Y210 or Format.Y216;
                var requiresEvenHeight = inputFormat is Format.NV12 or Format.P010 or Format.P016;
                if (inputFormat == Format.Unknown || inputFormat != expectedFormat || description.MipLevels != 1
                    || description.Width < width || description.Height < height
                    || width <= 0 || (requiresEvenWidth && (width & 1) != 0)
                    || height <= 0 || (requiresEvenHeight && (height & 1) != 0)
                    || slice >= description.ArraySize)
                {
                    throw new NotSupportedException("The D3D11VA frame has no matching supported surface and software format.");
                }

                var actualDevice = source.Device; // 保持しているコピー元から、キャッシュ済みラッパーを借りる。
                sharedDevice = pool?.Acquire(actualDevice) ?? new FfmpegD3D11VaCopyDeviceResources(actualDevice);
                queue = sharedDevice.Queue;
                queue.ReserveCompletion();
                reservedCompletion = true;
                (destination, destinationMemory, destinationViews) = sharedDevice.AcquireCopySurface(inputFormat, width, height);
                mergeWithConversion = deferMarker && queue.SupportsFence;
            }
            catch (Exception primary)
            {
                try
                {
                    ReleaseResources();
                }
                catch (Exception cleanup) { throw new FfmpegD3D11VaCopyException("Decoder copy construction could not return its resources.", new AggregateException(primary, cleanup)); }
                throw;
            }
        }

        internal Task CleanupCompletion => cleanupCompletion.Task;
        internal long CopiedByteCount => CopyByteCount(inputFormat, width, height);
        internal static long CopyByteCount(Format format, int width, int height) => format switch
        {
            Format.NV12 => checked((long)width * height * 3 / 2),
            Format.P010 or Format.P016 => checked((long)width * height * 3),
            Format.YUY2 => checked((long)width * height * 2),
            Format.Y210 or Format.Y216 or Format.AYUV or Format.Y410
                or Format.B8G8R8A8_UNorm or Format.R8G8B8A8_UNorm
                or Format.R10G10B10A2_UNorm => checked((long)width * height * 4),
            Format.Y416 => checked((long)width * height * 8),
            _ => throw new InvalidOperationException("Unsupported D3D11VA surface size."),
        };

        internal void Submit(Action<D3D11VaCopyState>? observeState)
        {
            var guard = queue!.Protection;
            guard.Enter();
            try
            {
                submitted = true;
                VideoInputResourceInventory.PendingGpuCopyStarted();
                observeState?.Invoke(D3D11VaCopyState.SubmissionUnknown);
                fenceValueBeforeCopy = queue.LastSignalValue;
                queue.Context.CopySubresourceRegion(destination!, 0, 0, 0, 0, source!, slice,
                    new Box(0, 0, 0, width, height, 1));
                if (!mergeWithConversion)
                {
                    SubmitMarkerUnderProtection();
                }
            }
            finally { guard.Leave(); }
        }

        private void EnsureStandaloneMarker()
        {
            if (markerSubmitted)
            {
                return;
            }

            queue!.Protection.Enter();
            try
            {
                SubmitMarkerUnderProtection();
            }
            finally { queue.Protection.Leave(); }
        }

        private void SubmitMarkerUnderProtection()
        {
            if (queue!.SupportsFence)
            {
                standaloneFenceValue = queue.Signal();
            }
            else
            {
                query ??= queue.Device.CreateQuery(QueryType.Event);
                queue.Context.End(query);
            }

            queue.Context.Flush();
            markerSubmitted = true;
            waitTrace?.Submitted();
        }

        internal bool TryConfirmCopyAfterConversion(DecodedCopyFenceProof completed)
        {
            lock (gate)
            {
                if (!mergeWithConversion || !submitted || markerSubmitted || completionConfirmed
                    || abandoned || released || !ReferenceEquals(queue, completed.Timeline)
                    || completed.Texture != destination!.NativePointer || completed.Value <= fenceValueBeforeCopy)
                {
                    return false;
                }

                completionConfirmed = true;
                Interlocked.Increment(ref mergedCopyCompletions);
                // キューと読取面が一致する変換の完了値で、先行するコピーから変換読取までを確定する。
                return true;
            }
        }

        internal void WaitForCompletion(TimeSpan timeout)
        {
            var deadline = Environment.TickCount64 + checked((long)timeout.TotalMilliseconds);
            var waitStart = Stopwatch.GetTimestamp();
            var spin = new SpinWait();
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(released || abandoned, this);
                if (completionConfirmed)
                {
                    return;
                }

                EnsureStandaloneMarker();
            }

            while (Environment.TickCount64 < deadline)
            {
                bool useFence;
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(released || abandoned, this);
                    if (TryObserveCompletion())
                    {
                        if (deviceRemoved)
                        {
                            throw new IOException("The D3D11VA decoder device was removed.");
                        }

                        return;
                    }

                    useFence = queue!.SupportsFence;
                }

                var pollPause = waitTrace is null ? 0 : Stopwatch.GetTimestamp();
                D3D11PendingCanonicalCompletion.PauseBeforeCompletionPoll(ref spin, waitStart, useFence);
                waitTrace?.Slept(pollPause, Stopwatch.GetTimestamp());
            }

            waitTrace?.Emit("timeout");
            throw new TimeoutException("The D3D11VA copy completion deadline expired.");
        }

        private bool TryObserveCompletion()
        {
            var pollStart = waitTrace is null ? 0 : Stopwatch.GetTimestamp();
            var completedValue = queue!.CompletedValue;
            if (completedValue == ulong.MaxValue || queue.IsDeviceRemoved())
            {
                deviceRemoved = true;
                waitTrace?.Emit("device-removed");
                return true;
            }

            if (!markerSubmitted || FfmpegD3D11VaSurfaceCopier.CompletionProbeForTests?.Invoke() == false)
            {
                return false;
            }

            var ready = queue.SupportsFence
                ? completedValue >= standaloneFenceValue
                : IsQueryComplete();
            waitTrace?.Polled(pollStart, Stopwatch.GetTimestamp(), ready);
            if (ready)
            {
                completionConfirmed = true;
                if (queue.SupportsFence)
                {
                    Interlocked.Increment(ref standaloneFenceCompletions);
                }
                waitTrace?.Emit("complete");
            }

            return ready;
        }

        private bool IsQueryComplete()
        {
            queue!.Protection.Enter();
            try
            {
                return queue.Context.GetData(query!, AsyncGetDataFlags.DoNotFlush, out int complete)
                    && complete != 0 && !queue.IsDeviceRemoved();
            }
            finally { queue.Protection.Leave(); }
        }

        internal ID3D11Device RetainProducerDevice()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(released || abandoned, this);
                return queue!.Device.QueryInterface<ID3D11Device>();
            }
        }

        internal bool TryBorrowOnQueue(ID3D11Device consumer, nint immediateContextIdentity,
            out IDecodedGpuInput? input)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(released || abandoned, this);
                input = null;
                if (!submitted || deviceRemoved || queue!.Device.NativePointer != consumer.NativePointer
                    || queue.Context.NativePointer != immediateContextIdentity)
                {
                    return false;
                }

                var alias = destination!.QueryInterface<ID3D11Texture2D>();
                try
                {
                    input = new FfmpegOwnedGpuInput(alias, width, height, destinationMemory?.Share(), destinationViews);
                }
                catch { alias.Dispose(); throw; }
                return true;
            }
        }

        internal IDecodedGpuInput TakeCompletedTexture()
        {
            lock (gate)
            {
                if (!completionConfirmed || abandoned || released || destination is null)
                {
                    throw new InvalidOperationException("The D3D11VA copy has no transferable completed texture.");
                }

                var input = new FfmpegOwnedGpuInput(destination, width, height, destinationMemory, destinationViews);
                destination = null;
                destinationMemory = null;
                try
                {
                    ReleaseResources();
                }
                catch (Exception primary) { try { input.Dispose(); } catch (Exception cleanup) { throw new AggregateException(primary, cleanup); } throw; }
                return input;
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (released || abandoned)
                {
                    return;
                }

                if (!submitted || completionConfirmed || deviceRemoved)
                {
                    ReleaseResources();
                    return;
                }

                abandoned = true;
                try
                {
                    // 変換に渡らなかった面は、同じ即時キューの持続フェンスでコピーだけを回収する。
                    EnsureStandaloneMarker();
                }
                catch
                {
                    // 完了値を発行できない場合は、デバイス削除が確認できるまで資源を保持する。
                }
                queue!.TrackRetirement(TryRetire);
            }
        }

        private bool TryRetire()
        {
            lock (gate)
            {
                try
                {
                    if (!TryObserveCompletion())
                    {
                        return false;
                    }

                    ReleaseResources();
                    return true;
                }
                catch
                {
                    // 完了の観測に失敗した場合は、同じキューの次回観測に残す。
                    return released;
                }
            }
        }

        private unsafe void ReleaseResources()
        {
            if (released)
            {
                return;
            }

            released = true;
            List<Exception>? errors = null;
            void Free(IDisposable? value)
            {
                try
                {
                    value?.Dispose();
                }
                catch (Exception e) { (errors ??= []).Add(e); }
            }
            Free(query);
            var beforeDestination = errors?.Count ?? 0;
            Free(destination);
            if ((errors?.Count ?? 0) > beforeDestination)
            {
                destinationMemory?.Isolate();
                if (destination is { NativePointer: not 0 })
                {
                    NativeResourceIsolation.Retain([destination]);
                }
            }
            Free(destinationMemory);
            destinationMemory = null;
            var beforeSource = errors?.Count ?? 0;
            Free(source);
            if ((errors?.Count ?? 0) > beforeSource && decoderFrame is not null)
            {
                try
                {
                    FfmpegD3D11VaFramePoolMemory.NativeReturnFailed(decoderFrame.Frame);
                }
                catch (Exception error) { (errors ??= []).Add(error); }
            }

            try
            {
                AfterSourceReturnForTests?.Invoke();
            }
            catch (Exception error) { (errors ??= []).Add(error); }
            Free(decoderFrame);
            Free(Interlocked.Exchange(ref pendingLifetime, null));
            if (reservedCompletion)
            {
                queue!.ReturnCompletion();
            }

            try
            {
                sharedDevice?.Release();
            }
            catch (Exception e) { (errors ??= []).Add(e); }
            if (submitted)
            {
                VideoInputResourceInventory.PendingGpuCopyStopped();
            }
            if (deviceRemoved)
            {
                (errors ??= []).Add(new IOException("The decoder device was removed before copy retirement."));
            }

            if (errors is not null)
            {
                var error = new AggregateException("Pending decoder copy cleanup failed.", errors);
                cleanupCompletion.TrySetException(error);
                throw error;
            }
            cleanupCompletion.TrySetResult();
        }

        private static ID3D11Texture2D RetainSource(nint pointer)
        {
            Marshal.AddRef(pointer);
            try
            {
                return new ID3D11Texture2D(pointer);
            }
            catch
            {
                Marshal.Release(pointer);
                throw;
            }
        }
    }
}
