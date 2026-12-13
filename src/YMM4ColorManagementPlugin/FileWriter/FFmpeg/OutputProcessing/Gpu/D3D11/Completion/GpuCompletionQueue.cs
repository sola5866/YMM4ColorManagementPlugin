using SharpGen.Runtime;
using Vortice.Direct3D11;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.Completion
{
    /// <summary>ジョブの入力コピーと読み戻しで、同じ ImmediateContext と完了通知方式を使います。</summary>
    internal sealed class GpuCompletionQueue : IDisposable
    {
        private readonly ID3D11Device device;
        private readonly ID3D11Multithread protection;
        private readonly ID3D11DeviceContext4? signalingContext;
        private readonly ID3D11Fence? fence;
        private ulong lastValue;
        private int isolated, disposed;

        internal GpuCompletionQueue(ID3D11Device device, bool forceQuery = false)
        {
            this.device = device.QueryInterface<ID3D11Device>();
            try
            {
                Context = device.ImmediateContext.QueryInterface<ID3D11DeviceContext>();
                protection = Context.QueryInterface<ID3D11Multithread>();
                protection.SetMultithreadProtected(true);
                if (!forceQuery)
                {
                    using var capable = device.QueryInterfaceOrNull<ID3D11Device5>();
                    if (capable is not null)
                    {
                        signalingContext = Context.QueryInterfaceOrNull<ID3D11DeviceContext4>();
                        if (signalingContext is not null)
                        {
                            fence = TryCreateFence(capable);
                        }
                    }
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal ID3D11DeviceContext Context { get; }
        private static long nextQueueId;
        internal long QueueId { get; } = Interlocked.Increment(ref nextQueueId);
        internal bool UsesFence => fence is not null;
        internal bool IsDevice(ID3D11Device other) => device.NativePointer == other.NativePointer;

        private static ID3D11Fence? TryCreateFence(ID3D11Device5 device)
        {
            var result = device.CreateFence<ID3D11Fence>(0, FenceFlags.None, out var created);
            // 機能がない場合だけ投入前に Event Query を選ぶ。デバイス喪失やメモリ不足はそのまま報告する。
            if (result.Code is unchecked((int)0x887A0004) or unchecked((int)0x80004002) or unchecked((int)0x80004001))
            {
                return null;
            }

            result.CheckError();
            return created;
        }

        internal GpuCompletionPoint CreatePoint()
        {
            ThrowIfStopped();
            return new(this, UsesFence ? null : device.CreateQuery(QueryType.Event));
        }

        // ホストの描画と同じ排他を使う。待機や CPU コピーをこのスコープに含めない。
        internal ContextScope EnterContext() => new(protection);

        internal readonly ref struct ContextScope
        {
            private readonly ID3D11Multithread protection;

            internal ContextScope(ID3D11Multithread protection)
            {
                this.protection = protection;
                protection.Enter();
            }

            public void Dispose() => protection.Leave();
        }

        /// <summary>コピーを投入したスコープの末尾で完了点を発行し、追加入力がなくても実行が進むようにします。</summary>
        internal ulong Signal(ID3D11Query? query)
        {
            ThrowIfStopped();
            if (query is not null)
            {
                Context.End(query);
            }
            else
            {
                lastValue = checked(lastValue + 1);
                signalingContext!.Signal(fence!, lastValue);
            }

            Context.Flush();
            return lastValue;
        }

        internal void RegisterNotification(ulong target, EventWaitHandle notification)
        {
            fence!.SetEventOnCompletion(target, notification);
        }

        internal bool FenceReached(ulong target)
        {
            var completed = fence!.CompletedValue;
            if (completed == ulong.MaxValue)
            {
                throw new InvalidOperationException("GPU device was removed while waiting for the fence.");
            }

            return completed >= target;
        }

        internal bool Poll(ID3D11Query query)
        {
            // Event Query はデータ本体なしで完了状態を照会できる。S_FALSE とデバイスエラーを区別する。
            Result status;
            using (EnterContext())
            {
                status = Context.GetData(query, 0, 0, AsyncGetDataFlags.DoNotFlush);
            }

            status.CheckError();
            return status.Code == 0;
        }

        internal void CheckDevice() => device.DeviceRemovedReason.CheckError();

        internal MappedSubresource Map(ID3D11Buffer buffer)
        {
            using var scope = EnterContext();
            return Context.Map(buffer, 0, MapMode.Read, MapFlags.None);
        }

        internal void Unmap(ID3D11Buffer buffer)
        {
            using var scope = EnterContext();
            Context.Unmap(buffer, 0);
        }

        internal double? ReadMilliseconds(GpuOutputTimer timer)
        {
            using var scope = EnterContext();
            return timer.ReadMilliseconds(Context);
        }

        internal void ThrowIfStopped()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (Volatile.Read(ref isolated) != 0)
            {
                throw new InvalidOperationException("GPU completion queue is isolated.");
            }
        }

        internal void Quarantine()
        {
            if (Interlocked.Exchange(ref isolated, 1) != 0)
            {
                return;
            }

            ComObject?[] resources = [fence, signalingContext, protection, Context, device];
            NativeResourceIsolation.Retain(resources.OfType<ComObject>());
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0 || Volatile.Read(ref isolated) != 0)
            {
                return;
            }

            fence?.Dispose();
            signalingContext?.Dispose();
            protection?.Dispose();
            Context?.Dispose();
            device.Dispose();
        }
    }
}
