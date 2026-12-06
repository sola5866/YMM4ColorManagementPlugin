using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Effects;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.PointChains
{
    // 同梱の処理器同士で計画を共有する。計画の準備は、将来のフレームを評価したり
    // 別の Pipeline トランザクションを開始したりする権限を発行しない。
    internal interface IDirectXPointChainParticipant
    {
        DirectXPointChainRequest? PointChain
        {
            get; set;
        }
        DirectXPointChainPlan? PreparePointChain(IManagedEffectTransaction planningContext,
            EffectColorState inputColor, object usage);
    }

    // 一つの参加処理器は順序付きの演算を二つまで所有できる。
    // 演算ごとに厳密に検証し、その処理器の最後のグラフだけを発行する。
    internal sealed record DirectXPointChainOperation(string Kind,
        Func<ID2D1DeviceContext, ID2D1Effect> Create, Action<ID2D1Effect> Configure);
    internal sealed record DirectXPointChainPlan(object Key, EffectColorState OutputColor,
        DirectXPointChainOperation First, DirectXPointChainOperation? Second = null);

    // 一回のネイティブコールバックで、隣接する同梱の画素単位演算を 2 または 3 段扱う。
    // ホストは準備済みの処理器を固定し、利用のたびに参加条件を照合する。
    // 保留要求は全段が消費されるまで、専用の保管領域を保持する。
    internal sealed class DirectXPointChainRequest(IReadOnlyList<IDirectXPointChainParticipant> participants,
        object usage, Action requireMembership) : IDisposable
    {
        private readonly int thread = Environment.CurrentManagedThreadId;
        private DirectXPointChainSession.Claim? claim;
        private DirectXPointChainPlan[]? plans;
        private FrameStamp frame;
        private ExecutionContextStamp context;
        private int next;
        private bool attempted, closed;
        internal static long PreparedForTests, AdoptedForTests;
        internal static Action<string>? ProbeForTests;
        internal bool HasPending => claim is not null;
        internal IColorFrame? TryExecute(IDirectXPointChainParticipant participant, object actualUsage,
            DirectXEffectSession native, IManagedEffectTransaction transaction, IColorFrame input,
            DirectXPointChainPlan? current)
        {
            Check();
            transaction.Cancellation.ThrowIfCancellationRequested();
            ProbeForTests?.Invoke("stage-enter-" + next + " current=" + (current is not null));
            if (next >= participants.Count || !ReferenceEquals(participant, participants[next]) || !Equals(actualUsage, usage))
            {
                throw new InvalidOperationException("point-chain-callback-order-changed");
            }

            if (!attempted)
            {
                attempted = true;
                frame = transaction.Frame;
                context = transaction.Context;
                if (participants.Count is < 2 or > 3 || current is null)
                {
                    return null;
                }

                var prepared = new List<DirectXPointChainPlan> { current };
                var color = current.OutputColor;
                foreach (var following in participants.Skip(1))
                {
                    Check();
                    var plan = following.PreparePointChain(transaction, color, usage);
                    if (plan is null)
                    {
                        ProbeForTests?.Invoke("following-plan-declined-" + prepared.Count);
                        return null;
                    }
                    prepared.Add(plan);
                    color = plan.OutputColor;
                }
                plans = prepared.ToArray();
                Check();
                claim = native.TryPreparePointChain(transaction, input, plans, requireMembership);
                if (claim is null)
                {
                    ProbeForTests?.Invoke("rendering-claim-declined");
                    plans = null;
                    return null;
                }
                Interlocked.Increment(ref PreparedForTests);
            }
            if (claim is null)
            {
                return null;
            }

            Check();
            if (transaction.Frame != frame || transaction.Context != context || current is null || !Equals(plans![next].Key, current.Key)
                || plans[next].First.Kind != current.First.Kind || plans[next].Second?.Kind != current.Second?.Kind)
            {
                throw new InvalidOperationException("point-chain-plan-or-frame-changed-after-submission");
            }

            var result = claim.Take(transaction, input, next);
            try
            {
                next++;
                Interlocked.Increment(ref AdoptedForTests);
                Check();
                return result;
            }
            catch (Exception primary)
            {
                try
                {
                    result.Dispose();
                }
                catch (Exception cleanup)
                {
                    var both = new AggregateException("point-chain-adoption-and-cleanup-failed", primary, cleanup);
                    if (primary is OperationCanceledException cancelled)
                    {
                        throw new OperationCanceledException(both.Message, both, cancelled.CancellationToken);
                    }

                    throw both;
                }
                throw;
            }
        }
        private void Check()
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (thread != Environment.CurrentManagedThreadId)
            {
                throw new InvalidOperationException("point-chain-thread-changed");
            }

            requireMembership();
        }
        public void Dispose()
        {
            if (closed)
            {
                return;
            }

            closed = true;
            var pending = claim;
            claim = null;
            plans = null;
            pending?.Dispose();
        }
    }
}
