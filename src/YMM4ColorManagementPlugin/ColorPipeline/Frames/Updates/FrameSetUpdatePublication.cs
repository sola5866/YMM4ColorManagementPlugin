using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.Updates
{
    /// <summary>一回の発行試行を所有します。途中で得た保持権は、Update の成功やファクトリーの失敗だけでは解放しません。
    /// ソース側の予約が、コールバックから CPU 処理終了までこの記録を保持します。
    /// GPU の使用終了を確認できない場合の引き渡しは、その後に行います。</summary>
    internal sealed class FrameSetUpdatePublication
    {
        private readonly PreparedTransformFrameSet set;
        private readonly (ITransformOutputLease Output, IFrameUseOwner Owner, ColorFrameInfo Info)[] outputs;
        private readonly List<IFrameUpdateHold> holds = [];
        private readonly object gate = new();
        private Exception? failure;
        private IFrameUpdateRetirement? retainedFactoryEndpoint;
        private PendingFrameUpdateBatch? completionProof;
        private bool acquiring, creating, transferred;
        private static readonly object retentionGate = new();
        private static FrameSetUpdatePublication? failedHead;
        private FrameSetUpdatePublication? failedNext;
        private bool retained;
        internal FrameSetUpdatePublication(PreparedTransformFrameSet set,
            (ITransformOutputLease Output, IFrameUseOwner Owner, ColorFrameInfo Info)[] outputs)
        {
            this.set = set;
            this.outputs = outputs.ToArray();
        }
        internal FrameStamp Frame => set.Frame;
        internal ExecutionContextStamp Context => set.Context;
        internal bool IsEmpty => outputs.Length == 0;
        internal bool IsFor(PreparedTransformFrameSet exact) => ReferenceEquals(set, exact);
        internal bool IsNormallyCompleted
        {
            get
            {
                PendingFrameUpdateBatch? batch;
                lock (gate)
                {
                    if (failure is not null || !transferred)
                    {
                        return false;
                    }

                    batch = completionProof;
                }
                return batch is not null && batch.Frame == Frame && batch.Context == Context && batch.IsNormallyCompleted;
            }
        }
        internal Exception? Failure
        {
            get
            {
                lock (gate)
                {
                    return failure;
                }
            }
        }
        internal int OwnedHoldCount
        {
            get
            {
                lock (gate)
                {
                    return holds.Count;
                }
            }
        }
        internal IFrameUpdateRetirement? RetainedFactoryEndpoint
        {
            get
            {
                lock (gate)
                {
                    return retainedFactoryEndpoint;
                }
            }
        }
        internal void AcquireAndPublish()
        {
            lock (gate)
            {
                if (acquiring)
                {
                    throw new InvalidOperationException("Publication acquisition was already started.");
                }

                acquiring = true;
            }
            // ソースの Update による書き込みは一つに限る。プロバイダーの呼び出しはいずれのロックの外で行う。
            foreach (var output in outputs)
            {
                if (!output.Owner.TryHoldUpdate(Frame, Context, out var hold) || hold is null)
                {
                    throw new InvalidOperationException("Transform publication hold unavailable.");
                }

                lock (gate)
                {
                    holds.Add(hold);
                }
            }
            foreach (var output in outputs)
            {
                output.Owner.Publish();
            }
        }
        internal void Fail(Exception reason)
        {
            lock (gate)
            {
                failure = failure is null ? reason : new AggregateException(failure, reason);
            }

            lock (retentionGate)
            {
                if (retained)
                {
                    return;
                }

                retained = true;
                failedNext = failedHead;
                failedHead = this;
            }
        }
        /// <summary>成功時にすべての保持権と渡された端点の所有権を一度だけ移します。
        /// 失敗時、保持権はこの記録に残り、端点は呼び出し側が引き続き所有します。</summary>
        internal PendingFrameUpdateBatch CreatePending(IFrameUpdateRetirement ownedEndpoint)
        {
            ArgumentNullException.ThrowIfNull(ownedEndpoint);
            return CreatePendingCore(_ => ownedEndpoint, false);
        }
        /// <summary>ファクトリーの借用はこの同期呼び出し中に限ります。戻った端点はすぐにこの記録が所有します。
        /// 失敗時は端点を保持し、ソース側の CPU 処理終了後に引き渡します。
        /// 一致しない端点では、この記録が保持する元の借用の使用終了を証明できません。</summary>
        internal PendingFrameUpdateBatch CreatePendingWithFactory(IFrameUpdateRetirementFactory factory)
        {
            ArgumentNullException.ThrowIfNull(factory);
            return CreatePendingCore(factory.Create, true);
        }
        private PendingFrameUpdateBatch CreatePendingCore(Func<FrameUpdateBatch, IFrameUpdateRetirement> acquire, bool ownsFailureEndpoint)
        {
            (ITransformOutputLease Output, IFrameUpdateHold Hold)[] pairs;
            lock (gate)
            {
                if (failure is not null)
                {
                    throw new InvalidOperationException("Publication failed; ownership retained.", failure);
                }

                if (creating || transferred || IsEmpty || holds.Count != outputs.Length)
                {
                    throw new InvalidOperationException("Publication is empty, incomplete, or already consumed.");
                }

                pairs = outputs.Select((output, i) => (output.Output, holds[i])).ToArray();
                creating = true;
            }
            try
            {
                var snapshot = CaptureExact(pairs);
                var ownedEndpoint = acquire(snapshot) ?? throw new InvalidOperationException("Factory returned no retirement endpoint.");
                if (ownsFailureEndpoint)
                {
                    lock (gate)
                    {
                        retainedFactoryEndpoint = ownedEndpoint;
                    }
                }

                var prepared = PendingFrameUpdateBatch.PrepareOwnership(snapshot, ownedEndpoint);
                // 端点のプロパティー取得から再入し、プロバイダーやチケットが無効になることがある。
                // 最後の端点コールバック後に、保持権を消費せずに借用条件をすべて照合し直す。
                CaptureExact(pairs);
                lock (gate)
                {
                    if (failure is not null)
                    {
                        throw new InvalidOperationException("Publication failed during callback; ownership retained.", failure);
                    }

                    var pending = prepared.Commit(); // 失敗の最終確認から所有権の移行まではコールバックを実行しない。
                    // この記録は完了状態だけを借りる。保持権と端点の所有権は一度だけ移す。
                    // 保留一覧から非同期に除かれた後も、今回の発行に対応する GPU 完了を確認できるようにする。
                    // 以前の世代の完了結果は今回の判定に使わない。
                    completionProof = pending;
                    transferred = true;
                    holds.Clear();
                    retainedFactoryEndpoint = null;
                    return pending;
                }
            }
            catch (Exception reason)
            {
                if (ownsFailureEndpoint)
                {
                    Fail(reason);
                }

                throw;
            }
            finally
            {
                lock (gate)
                {
                    creating = false;
                }
            }
        }
        private FrameUpdateBatch CaptureExact((ITransformOutputLease Output, IFrameUpdateHold Hold)[] pairs)
        {
            var snapshot = FrameUpdateBatch.Capture(Frame, Context, pairs);
            for (var i = 0; i < outputs.Length; i++)
            {
                if (!ReferenceEquals(snapshot.Outputs[i].Owner, outputs[i].Owner)
                    || !FrameBorrow.Matches(snapshot.Outputs[i].Info, outputs[i].Info))
                {
                    throw new InvalidOperationException("Publication differs from its frozen root stage.");
                }
            }

            return snapshot;
        }
    }
}
