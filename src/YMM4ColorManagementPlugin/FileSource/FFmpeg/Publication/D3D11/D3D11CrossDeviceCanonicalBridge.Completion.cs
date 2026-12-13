using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Retirement;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Gpu.D3D11
{
    internal sealed partial class D3D11CrossDeviceCanonicalBridge
    {
        private void PreparePending(ID3D11Texture2D source, ID3D11Texture2D target, InputMemoryShare? sourceMemory)
        {
            try
            {
                retainedSourceMemory = sourceMemory?.Share();
                Marshal.AddRef(source.NativePointer);
                retainedSource = source.NativePointer;
                Marshal.AddRef(target.NativePointer);
                retainedTarget = target.NativePointer;
                consumerCompletion.ReserveCompletion();
                completionReserved = true;
                if (!consumerCompletion.SupportsFence)
                {
                    pendingQuery ??= consumerDevice.CreateQuery(QueryType.Event);
                }
            }
            catch
            {
                ReleasePending();
                throw;
            }
        }

        private void SubmitCompletionMarker()
        {
            if (pendingQuery is null)
            {
                pendingCompletionValue = consumerCompletion.Signal();
            }
            else
            {
                consumerContext.End(pendingQuery);
            }

            consumerContext.Flush();
            completionMarkerQueued = true;
        }

        private void WaitForCompletion(TimeSpan timeout, CancellationToken cancellationToken,
            GpuWaitProbe.WaitTrace? waitTrace)
        {
            var deadline = Environment.TickCount64 + checked((long)timeout.TotalMilliseconds);
            var waitStart = Stopwatch.GetTimestamp();
            var spin = new SpinWait();
            while (Environment.TickCount64 < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pollStart = waitTrace is null ? 0 : Stopwatch.GetTimestamp();
                var producerValue = producerCompletion.CompletedValue;
                var consumerValue = consumerCompletion.CompletedValue;
                if (producerValue == ulong.MaxValue || consumerValue == ulong.MaxValue
                    || IsProducerRemoved() || IsConsumerRemoved())
                {
                    throw new IOException("A cross-device publication D3D11 device was removed during publication.");
                }

                var ready = producerSignalQueued && producerValue >= pendingProducerValue
                    && ConsumerMarkerCompleted(consumerValue);
                waitTrace?.Polled(pollStart, Stopwatch.GetTimestamp(), ready);
                if (ready)
                {
                    waitTrace?.Emit("complete");
                    if (pendingQuery is null)
                    {
                        Interlocked.Increment(ref fenceCompletions);
                    }
                    else
                    {
                        Interlocked.Increment(ref queryCompletions);
                    }
                    return;
                }

                var pauseStart = waitTrace is null ? 0 : Stopwatch.GetTimestamp();
                D3D11PendingCanonicalCompletion.PauseBeforeCompletionPoll(ref spin, waitStart, pendingQuery is null);
                waitTrace?.Slept(pauseStart, Stopwatch.GetTimestamp());
            }
            waitTrace?.Emit("timeout");
            throw new TimeoutException("Cross-device consumer copy completion is unknown.");
        }

        private bool ConsumerMarkerCompleted(ulong completedValue)
        {
            if (!completionMarkerQueued)
            {
                return false;
            }

            if (pendingQuery is null)
            {
                return completedValue >= pendingCompletionValue;
            }

            consumerLock.Enter();
            try
            {
                return consumerContext.GetData(pendingQuery, AsyncGetDataFlags.DoNotFlush, out int result)
                    && result != 0;
            }
            finally { consumerLock.Leave(); }
        }

        private void ArmRetirement()
        {
            if (consumerCommandsQueued && !completionMarkerQueued)
            {
                try
                {
                    consumerLock.Enter();
                    try
                    {
                        // Signal が失敗した場合も、後から発行したクエリで受け手の通過を確認できる。
                        pendingQuery ??= consumerDevice.CreateQuery(QueryType.Event);
                        SubmitCompletionMarker();
                    }
                    finally { consumerLock.Leave(); }
                }
                catch
                {
                    // マーカーを発行できなければ、受け手のデバイス削除の確認まで資源を保持する。
                }
            }

            deferDisposal = true;
            consumerCompletion.TrackRetirement(TryRetire);
        }

        private bool TryRetire()
        {
            try
            {
                var producerValue = producerCompletion.CompletedValue;
                var consumerValue = consumerCompletion.CompletedValue;
                var producerDone = IsProducerRemoved() || producerValue == ulong.MaxValue
                    || (producerSignalQueued && producerValue >= pendingProducerValue);
                // 書き手が失われても、受け手に発行した Wait とコピーが終わるまでは共有面を保持する。
                var consumerDone = !consumerCommandsQueued || IsConsumerRemoved() || consumerValue == ulong.MaxValue
                    || ConsumerMarkerCompleted(consumerValue);
                if (!producerDone || !consumerDone)
                {
                    return false;
                }

                lock (gate)
                {
                    deferDisposal = false;
                    disposed = true;
                    DisposeCore();
                    releaseQuarantinedTarget?.Invoke();
                    releaseQuarantinedTarget = null;
                }
                return true;
            }
            catch
            {
                // 完了の観測に失敗した場合は引き続き資源を保持する。
                return disposed;
            }
        }

        private bool IsProducerRemoved()
        {
            try
            {
                return IsProducerRemovedForTests?.Invoke() == true || producerDevice.DeviceRemovedReason.Failure;
            }
            catch { return false; }
        }

        private bool IsConsumerRemoved()
        {
            try
            {
                return consumerDevice.DeviceRemovedReason.Failure;
            }
            catch { return false; }
        }

        private void ReleasePending(bool reuseCompletion = false)
        {
            if (!reuseCompletion)
            {
                pendingQuery?.Dispose();
                pendingQuery = null;
            }

            if (completionReserved)
            {
                consumerCompletion.ReturnCompletion();
                completionReserved = false;
            }
            pendingCompletionValue = 0;
            if (retainedTarget != 0)
            {
                Marshal.Release(retainedTarget);
                retainedTarget = 0;
            }
            if (retainedSource != 0)
            {
                try
                {
                    Marshal.Release(retainedSource);
                }
                catch { retainedSourceMemory?.Isolate(); throw; }
                retainedSource = 0;
            }
            retainedSourceMemory?.Dispose();
            retainedSourceMemory = null;
            if (pendingId != 0)
            {
                Pending.TryRemove(pendingId, out _);
                pendingId = 0;
            }
            producerSignalQueued = false;
            consumerCommandsQueued = false;
            completionMarkerQueued = false;
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                if (deferDisposal)
                {
                    return;
                }

                disposed = true;
                DisposeCore();
            }
        }

        private void DisposeCore()
        {
            var errors = new List<Exception>();
            InputResourceCleanup.TryDispose(() => ReleasePending(), errors);
            try
            {
                fallbackSurface?.Dispose();
                fallbackSurface = null;
                fallbackPool = null;
                consumerLock.Dispose();
                producerLock.Dispose();
                consumerContext.Dispose();
                producerContext.Dispose();
                consumerDevice.Dispose();
                producerDevice.Dispose();
            }
            catch (Exception error)
            {
                errors.Add(error);
                InputResourceCleanup.TryDispose(() => fallbackSurface?.Isolate(), errors);
                InputResourceCleanup.TryDispose(() => NativeResourceIsolation.Retain(new SharpGen.Runtime.ComObject?[]
                {
                    pendingQuery, consumerLock, producerLock,
                    consumerContext, producerContext, consumerDevice, producerDevice
                }.OfType<SharpGen.Runtime.ComObject>().Where(resource => resource.NativePointer != 0)), errors);
            }
            InputResourceCleanup.TryDispose(consumerCompletion.Release, errors);
            InputResourceCleanup.TryDispose(producerCompletion.Release, errors);
            if (errors.Count != 0)
            {
                throw new AggregateException("Cross-device bridge cleanup failed.", errors);
            }
        }
    }
}
