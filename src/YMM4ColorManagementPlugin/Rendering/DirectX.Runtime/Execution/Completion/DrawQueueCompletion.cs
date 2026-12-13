using System.Diagnostics;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion
{
    // 順序だけで返せない資源のために、セッション内で同じフェンスまたは Event Query を使う。
    internal sealed class DrawQueueCompletion : IDisposable
    {
        private static readonly TimeSpan timeout = TimeSpan.FromSeconds(10);
        private readonly ID3D11Device1 device;
        private readonly ID3D11DeviceContext1 queue;
        private readonly DirectXProducerCompletion? fence;
        private readonly ID3D11Query? query;
        private readonly ExecutionContextStamp queueContext;
        private bool isolated;

        internal DrawQueueCompletion(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context)
        {
            queue = identity.RetainEncodingQueue(context, out device);
            queueContext = identity.Stamp;
            try
            {
                fence = DirectXProducerCompletion.TryCreate(device, queue);
                if (fence is null)
                {
                    query = device.CreateQuery(QueryType.Event);
                }
            }
            catch
            {
                queue.Dispose();
                device.Dispose();
                throw;
            }
        }

        internal bool UsesEventQuery => query is not null;

        internal ColorStatus WaitForSubmittedDraw(out ExecutionContextStamp? completedQueue)
        {
            completedQueue = null;
            if (isolated)
            {
                return ColorStatus.Stopped;
            }

            try
            {
                if (fence is not null)
                {
                    fence.SignalAndFlush(queue);
                    fence.Wait(timeout);
                    fence.ResetAfterRetirement();
                }
                else if (!WaitForQuery())
                {
                    return Isolate(device.DeviceRemovedReason.Failure ? ColorStatus.DeviceLost : ColorStatus.TimedOut);
                }

                completedQueue = queueContext;
                return ColorStatus.Success;
            }
            catch (Exception error)
            {
                var status = device.DeviceRemovedReason.Failure ? ColorStatus.DeviceLost : error switch
                {
                    TimeoutException => ColorStatus.TimedOut,
                    SharpGenException native => ColorGraphicsSession.FromNativeError(native.HResult),
                    _ => ColorStatus.Failed,
                };
                Trace.TraceError("Color draw queue completion could not be observed. {0}", error);
                return Isolate(status);
            }
        }

        private bool WaitForQuery()
        {
            queue.End(query!);
            queue.Flush();
            var started = Stopwatch.GetTimestamp();
            while (!device.DeviceRemovedReason.Failure)
            {
                if (queue.GetData(query!, AsyncGetDataFlags.DoNotFlush, out int reached) && reached != 0)
                {
                    return !device.DeviceRemovedReason.Failure;
                }

                if (Stopwatch.GetElapsedTime(started) >= timeout)
                {
                    break;
                }

                Thread.Yield();
            }

            return false;
        }

        private ColorStatus Isolate(ColorStatus reason)
        {
            isolated = true;
            fence?.Isolate();
            NativeResourceIsolation.Retain(query is null ? [queue, device] : [query, queue, device]);
            return reason;
        }

        public void Dispose()
        {
            if (isolated)
            {
                return;
            }

            fence?.Dispose();
            query?.Dispose();
            queue.Dispose();
            device.Dispose();
        }
    }
}
