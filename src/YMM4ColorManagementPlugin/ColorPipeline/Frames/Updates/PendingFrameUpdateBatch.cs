using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.Updates
{
    /// <summary>一つの論理バッチと描画側の端点を所有します。投入や CPU 側の終了だけでは GPU 完了を確認できません。
    /// 完了を確認できない資源は、引き渡しと後片付けが成功するまで強参照で保持します。</summary>
    internal sealed class PendingFrameUpdateBatch
    {
        private enum Phase
        {
            Held, Enqueuing, Enqueued, Polling, Releasing, Unknown, Released
        }
        private readonly object gate = new();
        private readonly IFrameUpdateRetirement endpoint;
        private IFrameUpdateHold[] holds;
        private Phase phase;
        private int activeCalls;
        private bool unknownStarted;
        private TaskCompletionSource? callsDrained;
        private readonly TaskCompletionSource terminal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static readonly object retentionGate = new();
        private static PendingFrameUpdateBatch? retentionHead;
        private PendingFrameUpdateBatch? retainedNext;
        private bool retained;

        // コンストラクターが成功した時点で所有権を受け取る。呼び出し側のリースはここでは保持しない。
        // 端点のファクトリーは、戻る前にネイティブ資源と生成元の所有権を独立して保持する。
        internal PendingFrameUpdateBatch(FrameUpdateBatch snapshot, IFrameUpdateRetirement ownedEndpoint)
            : this(PrepareOwnership(snapshot, ownedEndpoint)) { }
        private PendingFrameUpdateBatch(OwnershipPreparation prepared)
        {
            prepared.Claim();
            Frame = prepared.Frame;
            Context = prepared.Context;
            endpoint = prepared.Endpoint;
            holds = prepared.Holds;
        }
        /// <summary>端点や論理的な保持権を消費せず、コールバックから取得する条件を検証します。
        /// Commit は先にメモリーを確保し、プロバイダーを呼ばずに一度だけ所有権を受け取ります。</summary>
        internal static OwnershipPreparation PrepareOwnership(FrameUpdateBatch snapshot, IFrameUpdateRetirement ownedEndpoint)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ArgumentNullException.ThrowIfNull(ownedEndpoint);
            var ownedHolds = snapshot.Outputs.Select(value => value.Hold).ToArray();
            if (ownedEndpoint.Frame != snapshot.Frame || ownedEndpoint.Context != snapshot.Context)
            {
                throw new InvalidOperationException("Retirement endpoint differs from its fixed Update batch.");
            }

            return OwnershipPreparation.Create(snapshot.Frame, snapshot.Context, ownedEndpoint, ownedHolds);
        }
        internal sealed class OwnershipPreparation
        {
            private int claimed;
            private OwnershipPreparation(FrameStamp frame, ExecutionContextStamp context, IFrameUpdateRetirement endpoint, IFrameUpdateHold[] holds)
            {
                Frame = frame;
                Context = context;
                Endpoint = endpoint;
                Holds = holds;
            }
            internal FrameStamp Frame
            {
                get;
            }
            internal ExecutionContextStamp Context
            {
                get;
            }
            internal IFrameUpdateRetirement Endpoint
            {
                get;
            }
            internal IFrameUpdateHold[] Holds
            {
                get;
            }
            internal static OwnershipPreparation Create(FrameStamp frame, ExecutionContextStamp context, IFrameUpdateRetirement endpoint, IFrameUpdateHold[] holds)
                => new(frame, context, endpoint, holds);
            internal void Claim()
            {
                if (Interlocked.Exchange(ref claimed, 1) != 0)
                {
                    throw new InvalidOperationException("Pending ownership preparation already consumed.");
                }
            }
            internal PendingFrameUpdateBatch Commit() => new(this);
        }
        internal FrameStamp Frame
        {
            get;
        }
        internal ExecutionContextStamp Context
        {
            get;
        }
        internal bool IsReleased
        {
            get
            {
                lock (gate)
                {
                    return phase == Phase.Released;
                }
            }
        }
        // 完了を確認できない場合の引き渡しでも Completion は成功し得る。
        // 通常の完了には、GPU 完了の証明と通常経路の後片付けの成功が必要。
        internal bool IsNormallyCompleted
        {
            get
            {
                lock (gate)
                {
                    return phase == Phase.Released && !unknownStarted;
                }
            }
        }
        internal Task Completion => terminal.Task;

        internal CompositeFrameStatus TryCompleteFromDraw(GraphDrawCompletion completion)
        {
            lock (gate)
            {
                if (unknownStarted || phase != Phase.Held || !completion.Matches(Frame, Context))
                {
                    return CompositeFrameStatus.Unavailable;
                }

                phase = Phase.Polling;
                activeCalls++;
            }

            CompositeFrameStatus status;
            try
            {
                status = endpoint.TryCompleteFromDraw(completion);
            }
            catch
            {
                BeginUnknown();
                throw;
            }
            finally { EndCall(); }

            lock (gate)
            {
                if (unknownStarted)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                phase = status switch
                {
                    CompositeFrameStatus.Success => Phase.Releasing,
                    CompositeFrameStatus.Unavailable => Phase.Held,
                    _ => Phase.Unknown,
                };
            }

            if (status == CompositeFrameStatus.Success)
            {
                ReleaseProven(deferUnknown: false);
            }
            else if (status != CompositeFrameStatus.Unavailable)
            {
                BeginUnknown();
            }

            return status;
        }

        internal CompositeFrameStatus EnqueueCompletionMarker(ExecutionContextStamp exactContext, bool deferUnknown = false)
        {
            if (exactContext != Context)
            {
                return CompositeFrameStatus.WrongDevice;
            }

            lock (gate)
            {
                if (unknownStarted)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                if (phase is Phase.Enqueued or Phase.Polling or Phase.Releasing or Phase.Released)
                {
                    return CompositeFrameStatus.Success;
                }

                if (phase == Phase.Unknown)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                if (phase == Phase.Enqueuing)
                {
                    return CompositeFrameStatus.Busy;
                }

                phase = Phase.Enqueuing;
                activeCalls++;
            }
            CompositeFrameStatus status;
            try
            {
                status = endpoint.EnqueueCompletionMarker(Context);
            }
            catch { if (!deferUnknown) { BeginUnknown(); } throw; }
            finally { EndCall(); }
            bool unknown;
            lock (gate)
            {
                if (unknownStarted)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                unknown = status is not (CompositeFrameStatus.Success or CompositeFrameStatus.Busy);
                phase = unknown ? Phase.Unknown : status == CompositeFrameStatus.Success ? Phase.Enqueued : Phase.Held;
            }
            if (unknown && !deferUnknown)
            {
                BeginUnknown();
            }

            return status;
        }
        internal CompositeFrameStatus PollCompletion(ExecutionContextStamp exactContext, bool deferUnknown = false)
        {
            if (exactContext != Context)
            {
                return CompositeFrameStatus.WrongDevice;
            }

            lock (gate)
            {
                if (unknownStarted)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                if (phase == Phase.Released)
                {
                    return CompositeFrameStatus.Success;
                }

                if (phase == Phase.Unknown)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                if (phase == Phase.Held)
                {
                    return CompositeFrameStatus.Unavailable;
                }

                if (phase != Phase.Enqueued)
                {
                    return CompositeFrameStatus.Busy;
                }

                phase = Phase.Polling;
                activeCalls++;
            }
            CompositeFrameStatus status;
            try
            {
                status = endpoint.PollCompletion(Context);
            }
            catch { if (!deferUnknown) { BeginUnknown(); } throw; }
            finally { EndCall(); }
            lock (gate)
            {
                if (unknownStarted)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                phase = status == CompositeFrameStatus.Success ? Phase.Releasing : status == CompositeFrameStatus.Busy ? Phase.Enqueued : Phase.Unknown;
            }
            if (status == CompositeFrameStatus.Success)
            {
                ReleaseProven(deferUnknown);
            }
            else if (status != CompositeFrameStatus.Busy && !deferUnknown)
            {
                BeginUnknown();
            }

            return status;
        }
        internal Task BeginUnknown()
        {
            Task drain;
            lock (gate)
            {
                if (unknownStarted || phase is Phase.Released or Phase.Releasing)
                {
                    return terminal.Task;
                }

                phase = Phase.Unknown;
                unknownStarted = true;
                if (activeCalls == 0)
                {
                    drain = Task.CompletedTask;
                }
                else
                {
                    callsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    drain = callsDrained.Task;
                }
            }
            RetainUnknown();
            _ = TransferUnknownAsync(drain);
            return terminal.Task;
        }
        private void EndCall()
        {
            lock (gate)
            {
                activeCalls--;
                if (activeCalls == 0)
                {
                    callsDrained?.TrySetResult();
                }
            }
        }
        private void ReleaseProven(bool deferUnknown)
        {
            var errors = CloseHolds();
            if (errors.Count != 0)
            {
                // ネイティブマーカーは完了したが、利用側の終了コールバックが失敗した。
                // 端点を保持したまま、通常の Dispose 経路から引き渡しへ切り替える。
                lock (gate)
                {
                    phase = Phase.Unknown;
                }

                if (!deferUnknown)
                {
                    BeginUnknown();
                }

                throw new AggregateException("Proven Update logical retirement failed.", errors);
            }
            try
            {
                endpoint.Dispose();
            }
            catch (Exception failure)
            {
                lock (gate)
                {
                    phase = Phase.Unknown;
                }

                if (!deferUnknown)
                {
                    BeginUnknown();
                }

                throw new AggregateException("Proven Update endpoint retirement failed.", failure);
            }
            lock (gate)
            {
                phase = Phase.Released;
            }

            terminal.TrySetResult();
        }
        private async Task TransferUnknownAsync(Task drain)
        {
            try
            {
                // 待機に入る前に、生成元とネイティブ側の受け付けを閉じる。
                // 実行中の端点処理と競合しても、こちらの呼び出しとその CPU 処理が終わるまで破棄を待つ。
                endpoint.RequestHandoff();
                await drain.ConfigureAwait(false);
                await endpoint.CpuClosure.ConfigureAwait(false);
                await endpoint.HandoffCompletion.ConfigureAwait(false);
                var errors = CloseHolds();
                try
                {
                    endpoint.Dispose();
                }
                catch (Exception failure) { errors.Add(failure); }
                if (errors.Count != 0)
                {
                    throw new AggregateException("Unknown Update handoff cleanup failed.", errors);
                }

                lock (gate)
                {
                    phase = Phase.Released;
                }

                ReleaseUnknownRetention();
                terminal.TrySetResult();
            }
            catch (Exception failure) { terminal.TrySetException(failure); } // タスクの失敗やキャンセル時も参照を保持する。
        }
        private List<Exception> CloseHolds()
        {
            var owned = Interlocked.Exchange(ref holds, []);
            var errors = new List<Exception>();
            foreach (var hold in owned)
            {
                try
                {
                    hold.Dispose();
                }
                catch (Exception failure) { errors.Add(failure); }
            }

            return errors;
        }
        private void RetainUnknown()
        {
            lock (retentionGate)
            {
                if (retained)
                {
                    return;
                }

                retainedNext = retentionHead;
                retentionHead = this;
                retained = true;
            }
        }
        private void ReleaseUnknownRetention()
        {
            lock (retentionGate)
            {
                PendingFrameUpdateBatch? previous = null;
                for (var item = retentionHead; item is not null; item = item.retainedNext)
                {
                    if (!ReferenceEquals(item, this))
                    {
                        previous = item;
                        continue;
                    }
                    if (previous is null)
                    {
                        retentionHead = retainedNext;
                    }
                    else
                    {
                        previous.retainedNext = retainedNext;
                    }

                    retainedNext = null;
                    retained = false;
                    return;
                }
            }
        }
    }
}
