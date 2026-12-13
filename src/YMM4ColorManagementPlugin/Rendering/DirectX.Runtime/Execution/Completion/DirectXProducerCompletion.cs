using System.Collections.Concurrent;
using System.Diagnostics;
using SharpGen.Runtime;
using Vortice.Direct3D11;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion
{
    /// <summary>一つのキューで再利用する生成側フェンスと、未完了のイベント登録一件を管理します。
    /// フレーム、コールバック、数値検証は別の処理が担当します。完了不明の登録はネイティブ資源の隔離と同様に、
    /// COM 参照と通知ハンドルの両方をプロセス終了まで保持します。</summary>
    internal sealed class DirectXProducerCompletion : IDisposable
    {
        private static readonly ConcurrentBag<DirectXProducerCompletion> unknown = [];
        private ID3D11DeviceContext4? queue;
        private ID3D11Device1? device;
        private ID3D11Fence? fence;
        private EventWaitHandle? notification;
        private ulong value;
        private nint queueIdentity;
        private bool issued, completed, isolated, closed, failed;
        // 返却済みの作業領域は別のネイティブ Update ワーカーが借りる場合がある。
        // 今回のフェンスを発行したスレッドだけが、その完了を待てる。
        private int issuanceThread;
        internal static bool ForceQueryForTests
        {
            get; set;
        }

        // 同じデバイスで映像を符号化する間は、更新中の色変換が符号化まで待たないようにする。
        // 並列 Update にも選択を伝え、終了後は引き継がれた実行コンテキストからも無効にする。
        internal sealed class WriterUpdate : IDisposable
        {
            private static readonly AsyncLocal<WriterUpdate?> current = new();
            private readonly WriterUpdate? previous = current.Value;
            private volatile bool active = true;

            internal WriterUpdate() => current.Value = this;

            internal static bool PreferQuery => current.Value is { active: true };

            public void Dispose()
            {
                active = false;
                current.Value = previous;
            }
        }

        internal static long EventCompletions;
        internal static int IsolatedCountForTests => unknown.Count;
        internal bool IsComplete => completed;

        private DirectXProducerCompletion()
        {
        }
        internal static DirectXProducerCompletion? TryCreate(ID3D11Device1 device, ID3D11DeviceContext1 context)
        {
            if (ForceQueryForTests)
            {
                return null;
            }

            using var capable = device.QueryInterfaceOrNull<ID3D11Device5>();
            if (capable is null)
            {
                return null;
            }

            var queue = context.QueryInterfaceOrNull<ID3D11DeviceContext4>();
            if (queue is null)
            {
                return null;
            }

            var owner = new DirectXProducerCompletion { queue = queue, queueIdentity = context.NativePointer };
            try
            {
                var result = capable.CreateFence<ID3D11Fence>(0, FenceFlags.None, out var fence);
                if (result.Failure)
                {
                    // 生成側のコマンドを送信する前に、対応機能がない場合の経路を選ぶ。
                    if (result.Code == unchecked((int)0x887A0004) || result.Code == unchecked((int)0x80004002)
                        || result.Code == unchecked((int)0x80004001))
                    {
                        owner.Dispose();
                        return null;
                    }
                    result.CheckError();
                }
                owner.fence = fence;
                owner.device = device.QueryInterface<ID3D11Device1>();
                owner.notification = new EventWaitHandle(false, EventResetMode.AutoReset);
                return owner;
            }
            catch { owner.Dispose(); throw; }
        }
        internal void Signal(ID3D11DeviceContext1 context)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (issued || context.NativePointer != queueIdentity)
            {
                throw new InvalidOperationException("color-encoding-fence-issuance-mismatch");
            }

            notification!.Reset();
            value = checked(value + 1);
            issuanceThread = Environment.CurrentManagedThreadId;
            issued = true;
            completed = false;
            try
            {
                queue!.Signal(fence!, value);
                fence!.SetEventOnCompletion(value, notification);
            }
            catch { failed = true; throw; }
        }
        internal void SignalAndFlush(ID3D11DeviceContext1 context)
        {
            Signal(context);
            context.Flush();
        }

        internal void Wait(TimeSpan timeout)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (completed)
            {
                return;
            }

            if (!issued || failed || Environment.CurrentManagedThreadId != issuanceThread)
            {
                throw new InvalidOperationException("color-encoding-fence-completion-unknown");
            }

            var timer = Stopwatch.StartNew();
            while (true)
            {
                if (device!.DeviceRemovedReason.Failure || fence!.CompletedValue == ulong.MaxValue)
                {
                    throw new InvalidOperationException("color-encoding-device-removed");
                }

                var remaining = timeout - timer.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    throw new TimeoutException("color-encoding-producer-completion-unknown");
                }

                if (!notification!.WaitOne((int)Math.Clamp(Math.Ceiling(remaining.TotalMilliseconds), 1, 10)))
                {
                    continue;
                }
                // 古いイベントや誤った通知だけでは再利用できない。登録を消費し、
                // 今回の単調増加する目標値とデバイスの有効性を確認してから再利用する。
                var actual = fence.CompletedValue;
                if (actual == ulong.MaxValue || device.DeviceRemovedReason.Failure)
                {
                    throw new InvalidOperationException("color-encoding-device-removed");
                }

                if (actual < value)
                {
                    continue;
                }

                completed = true;
                Interlocked.Increment(ref EventCompletions);
                return;
            }
        }
        internal void ResetAfterRetirement()
        {
            if (closed || issued && !completed)
            {
                throw new InvalidOperationException("color-encoding-fence-not-retired");
            }

            issued = completed = false;
        }
        internal ComObject[] GetNativeForIsolation() => new ComObject?[] { queue, device, fence }
            .Where(x => x is { NativePointer: not 0 }).Cast<ComObject>().ToArray();
        internal void Isolate()
        {
            if (isolated || closed)
            {
                return;
            }

            isolated = true;
            unknown.Add(this);
        }

        internal void DisposeOrIsolate()
        {
            if (issued && !completed)
            {
                Isolate();
                return;
            }

            Dispose();
        }

        public void Dispose()
        {
            if (closed)
            {
                return;
            }

            if (issued && !completed)
            {
                Isolate();
                throw new InvalidOperationException("color-encoding-fence-completion-unknown");
            }
            notification?.Dispose();
            notification = null;
            fence?.Dispose();
            fence = null;
            queue?.Dispose();
            queue = null;
            device?.Dispose();
            device = null;
            closed = true;
        }
    }
}
