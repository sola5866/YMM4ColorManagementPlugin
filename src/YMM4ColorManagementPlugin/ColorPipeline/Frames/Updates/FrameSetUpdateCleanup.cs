using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using System.Diagnostics;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.Updates
{
    // 発行せずに確定した一組をパイプラインが後片付けする。評価や発行の権限は発行しない。
    // 処理の途中で失敗した場合、取得済みの資源はソースの保持元に残す。
    internal sealed class FrameSetUpdateCleanup(PreparedTransformFrameSet set,
        (ITransformOutputLease Output, IFrameUseOwner Owner, ColorFrameInfo Info)[] outputs)
    {
        internal sealed class QueryUnavailableException(string reason) : Exception(reason);
        private readonly IFrameUpdateHold?[] holds = new IFrameUpdateHold?[outputs.Length];
        private IFrameUpdateRetirement? endpoint;
        private PendingFrameUpdateBatch? pending;
        internal bool Returned
        {
            get; private set;
        }
        internal bool IsFor(PreparedTransformFrameSet exact) => ReferenceEquals(set, exact);
        internal FrameStamp Frame => set.Frame;
        internal ExecutionContextStamp Context => set.Context;
        internal bool IsProven => pending?.IsNormallyCompleted == true;
        internal bool HasPending => pending is not null;

        internal void ProveAndReturn(IFrameUpdateRetirementFactory factory, Action requireExact, TimeSpan timeout)
        {
            void Check()
            {
                requireExact();
                ValidateHeaders();
            }
            Check();
            for (var i = 0; i < outputs.Length; i++)
            {
                var accepted = outputs[i].Owner.TryHoldUpdate(Frame, Context, out var hold);
                holds[i] = hold; // 拒否結果にチケットが付いている場合も、後片付けの対象として引き取る。
                if (!accepted || hold is null)
                {
                    throw new InvalidOperationException("Unpublished cleanup hold unavailable.");
                }

                Check();
            }
            FrameUpdateBatch Capture()
            {
                var batch = FrameUpdateBatch.Capture(Frame, Context, outputs.Select((o, i) => (o.Output, holds[i]!)).ToArray());
                Check();
                return batch;
            }
            var snapshot = Capture();
            endpoint = factory.Create(snapshot) ?? throw new InvalidOperationException("Unpublished cleanup endpoint absent.");
            var prepared = PendingFrameUpdateBatch.PrepareOwnership(snapshot, endpoint);
            Capture();
            pending = prepared.Commit();
            endpoint = null;
            Array.Clear(holds);
            var clock = Stopwatch.StartNew();
            var wait = new SpinWait();
            var enqueueStatus = pending.EnqueueCompletionMarker(Context, deferUnknown: true);
            Check();
            if (enqueueStatus != CompositeFrameStatus.Success)
            {
                throw new QueryUnavailableException("Unpublished cleanup query rejected.");
            }

            while (true)
            {
                Check();
                var status = pending.PollCompletion(Context, deferUnknown: true);
                Check();
                if (status == CompositeFrameStatus.Success)
                {
                    break;
                }

                if (status != CompositeFrameStatus.Busy)
                {
                    throw new QueryUnavailableException("Unpublished cleanup query failed: " + status);
                }

                if (clock.Elapsed >= timeout)
                {
                    throw new QueryUnavailableException("Unpublished cleanup query pending.");
                }

                wait.SpinOnce();
            }
            Check();
            if (!IsProven)
            {
                throw new InvalidOperationException("Unpublished cleanup lacks normal queue retirement.");
            }

            set.RevokeAndDispose(queueCompletionProven: true);
            requireExact();
            if (!set.IsNormallyRevoked || outputs.Any(o => o.Owner.State is not (FrameUseState.Revoked or FrameUseState.Retiring or FrameUseState.Retired)))
            {
                throw new InvalidOperationException("Unpublished cleanup was abandoned during return.");
            }

            Returned = true;
        }
        private void ValidateHeaders()
        {
            if (!set.IsUnpublishedCleanupOpen)
            {
                throw new InvalidOperationException("Unpublished cleanup set was abandoned or revoked.");
            }

            foreach (var output in outputs)
            {
                if (!ReferenceEquals(output.Output.Use, output.Owner) || output.Owner.Frame != Frame || output.Owner.Context != Context
                    || !FrameBorrow.Matches(output.Output.Info, output.Info))
                {
                    throw new InvalidOperationException("Unpublished cleanup output changed.");
                }
            }

            if (outputs.Any(o => o.Owner.State != FrameUseState.UpdateOpen) || !set.IsUnpublishedCleanupOpen)
            {
                throw new InvalidOperationException("Unpublished cleanup owner is no longer UpdateOpen.");
            }
        }
        internal Task BeginUnknown()
        {
            if (pending is not null)
            {
                return pending.BeginUnknown();
            }

            if (endpoint is null)
            {
                return Task.CompletedTask;
            }

            endpoint.RequestHandoff();
            // 終了処理に失敗した記録が、取得済みのチケットと端点を保持し続ける。
            // 終了中のソース保持元も残す。このタスクが完了しても通常経路での返却は認められない。
            return Task.WhenAll(endpoint.CpuClosure, endpoint.HandoffCompletion);
        }
    }
}
