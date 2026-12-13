using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Writers
{
    /// <summary>操作ごとに所有する、完了済みキャプチャのストレージです。スロットを二つ設け、
    /// 直前の公開フレームを借りたまま次のフレームを作れるようにします。</summary>
    internal sealed class DirectXWriterCapturePool : IDisposable
    {
        private readonly object gate = new();
        private readonly Dictionary<ID2D1Bitmap1, bool> slots = [];
        private readonly Dictionary<ID2D1Bitmap1, DirectXBitmapAllocation> allocations = [];
        internal DirectXWriterOutputGraph OutputGraph { get; } = new();
        private bool closed;
        private ExecutionContextStamp? contextIdentity;
        private DirectXProducerCompletion? idleNotification;

        // 貸出中の通知は Capture が所有し、プールを閉じても待機を中断しない。
        internal DirectXProducerCompletion? TakeNotification()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                var notification = idleNotification;
                idleNotification = null;
                return notification;
            }
        }

        internal void ReturnNotification(DirectXProducerCompletion notification)
        {
            notification.ResetAfterRetirement();
            lock (gate)
            {
                if (!closed && idleNotification is null)
                {
                    idleNotification = notification;
                    return;
                }
            }

            notification.Dispose();
        }

        internal ID2D1Bitmap1 Rent(ID2D1DeviceContext context, int width, int height, ExecutionContextStamp identity, IGpuResourceMemoryBudget? memory = null)
        {
            const Format nativeFormat = Format.R32G32B32A32_Float;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (contextIdentity is not null && contextIdentity != identity)
                {
                    if (slots.Values.Any(busy => busy))
                    {
                        throw new InvalidOperationException("Capture context changed while storage is held.");
                    }

                    idleNotification?.Dispose();
                    idleNotification = null;
                    foreach (var bitmap in slots.Keys.ToArray())
                    {
                        ReleaseSlot(bitmap, false);
                    }
                }
                contextIdentity = identity;
                var budget = DirectXResourceMemory.For(context, memory);
                foreach (var entry in slots.ToArray())
                {
                    if (entry.Value)
                    {
                        continue;
                    }

                    var bitmap = entry.Key;
                    if (bitmap.PixelSize.Width != width || bitmap.PixelSize.Height != height || bitmap.PixelFormat.Format != nativeFormat)
                    {
                        ReleaseSlot(bitmap, false);
                        continue;
                    }
                    slots[bitmap] = true;
                    return bitmap;
                }
                if (slots.Count >= 2)
                {
                    throw new InvalidOperationException("Both Working RGB capture slots are still held.");
                }

                var allocation = DirectXBitmapAllocation.Create(context, width, height, nativeFormat, capacity: budget);
                var created = allocation.Bitmap;
                allocations.Add(created, allocation);
                slots.Add(created, true);
                return created;
            }
        }
        internal void Return(ID2D1Bitmap1 bitmap, bool quarantine)
        {
            lock (gate)
            {
                if (!slots.TryGetValue(bitmap, out var busy) || !busy)
                {
                    throw new InvalidOperationException("Unknown Working RGB capture slot.");
                }

                if (quarantine || closed)
                {
                    ReleaseSlot(bitmap, quarantine);
                }
                else
                {
                    slots[bitmap] = false;
                }
            }
        }
        private void ReleaseSlot(ID2D1Bitmap1 bitmap, bool quarantine)
        {
            var allocation = allocations[bitmap];
            slots.Remove(bitmap);
            allocations.Remove(bitmap);
            if (quarantine)
            {
                allocation.Isolate();
            }
            else
            {
                allocation.Dispose();
            }
        }
        public void Dispose()
        {
            lock (gate)
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                var errors = new List<Exception>();
                try
                {
                    idleNotification?.Dispose();
                    idleNotification = null;
                }
                catch (Exception error) { errors.Add(error); }

                try
                {
                    OutputGraph.Dispose();
                }
                catch (Exception error) { errors.Add(error); }

                foreach (var entry in slots.ToArray())
                {
                    if (!entry.Value)
                    {
                        try
                        {
                            ReleaseSlot(entry.Key, false);
                        }
                        catch (Exception error) { errors.Add(error); }
                    }
                }

                if (errors.Count != 0)
                {
                    throw new AggregateException(errors);
                }
            }
        }
    }
}
