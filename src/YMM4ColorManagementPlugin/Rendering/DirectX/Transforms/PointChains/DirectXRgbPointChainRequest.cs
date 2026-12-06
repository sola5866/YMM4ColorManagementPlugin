using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Effects;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.PointChains
{
    internal interface IDirectXRgbPointChainParticipant
    {
        DirectXRgbPointChainRequest? RgbPointChain
        {
            get; set;
        }
        DirectXRgbPointChainPlan? PrepareRgbPointChain(IManagedEffectTransaction context, EffectColorState color,
            ColorFrameInfo input, object usage, NumericPixelPolicy policy);
    }
    internal sealed record DirectXRgbPointChainPlan(object Key, EffectColorState OutputColor, PreparedRgbExecution Execution);

    // 一回のネイティブコールバックで扱う。後段の数値計画を用意しても実行権限は発行されない。
    // トランザクションの各コールバックが、自身の結果を受け取る必要がある。
    internal sealed class DirectXRgbPointChainRequest(IReadOnlyList<IDirectXRgbPointChainParticipant> participants,
        DirectXStaticEffectOutputCache.Budget budget, object usage, Action requireMembership) : IDisposable
    {
        private readonly int thread = Environment.CurrentManagedThreadId;
        private DirectXRgbPointChainSession.Claim? claim;
        private DirectXRgbPointChainPlan[]? plans;
        private FrameStamp frame; private ExecutionContextStamp context;
        private int next; private bool attempted, closed;
        internal bool HasPending => claim is not null;
        internal static long PreparedForTests, AdoptedForTests;
        internal static Action<string>? ProbeForTests;
        internal IColorFrame? TryExecute(IDirectXRgbPointChainParticipant participant, object actualUsage,
            DirectXEffectSession native, IManagedEffectTransaction transaction, IColorFrame input, DirectXRgbPointChainPlan? current)
        {
            Check();
            transaction.Cancellation.ThrowIfCancellationRequested();
            if (attempted && claim is null)
            {
                return null;
            }

            ProbeForTests?.Invoke("enter-" + next + " current=" + (current is not null));
            if (next >= participants.Count || !ReferenceEquals(participant, participants[next]) || !Equals(actualUsage, usage))
            {
                throw new InvalidOperationException("rgb-chain-callback-order-changed");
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

                if (!DirectXRgbPointChainSession.FitsRetentionBudget(input.Info.Storage, participants.Count, budget, native.RgbRetentionCapacity))
                {
                    return null;
                }

                var prepared = new List<DirectXRgbPointChainPlan> { current };
                var previous = current;
                foreach (var following in participants.Skip(1))
                {
                    Check();
                    var h = previous.Execution.Source;
                    var r = previous.Execution.Request!;
                    // 記述子の生成に限り、元のスタンプを中身に立ち入らず再利用する。
                    // 将来の資源、Effect スタンプ、FrameUse はここで発行しない。
                    var description = previous.Execution.Info(h.Resource, h.Effect ?? transaction.Effect, r.DrawingBounds, r.RasterBounds, r.Storage);
                    var plan = following.PrepareRgbPointChain(transaction, previous.OutputColor, description, usage, current.Execution.NumericPolicy);
                    if (plan is null)
                    {
                        ProbeForTests?.Invoke("following-declined-" + prepared.Count);
                        return null;
                    }
                    prepared.Add(plan);
                    previous = plan;
                }
                plans = prepared.ToArray();
                Check();
                claim = native.TryPrepareRgbPointChain(transaction, input, plans, budget, requireMembership);
                if (claim is null)
                {
                    ProbeForTests?.Invoke("claim-declined");
                    plans = null;
                    return null;
                }
                Interlocked.Increment(ref PreparedForTests);
                ProbeForTests?.Invoke("prepared");
            }
            if (claim is null)
            {
                return null;
            }

            Check();
            if (transaction.Frame != frame || transaction.Context != context || current is null || !Equals(plans![next].Key, current.Key)
                || current.Execution.NumericPolicy != plans[next].Execution.NumericPolicy
                || !DirectXRgbPointChainSession.SameSource(current.Execution.Source, plans[next].Execution.Source)
                || !current.Execution.Before.MatchesPreparation(plans[next].Execution.Before)
                || !current.Execution.After.MatchesPreparation(plans[next].Execution.After)
                || current.Execution.LinearMappingSource != plans[next].Execution.LinearMappingSource)
            {
                throw new InvalidOperationException("rgb-chain-plan-or-frame-changed");
            }

            var result = claim.Take(transaction, input, next);
            try
            {
                next++;
                Interlocked.Increment(ref AdoptedForTests);
                Check();
                return result;
            }
            catch (Exception error)
            {
                try
                {
                    result.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                throw;
            }
        }
        private void Check()
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (thread != Environment.CurrentManagedThreadId)
            {
                throw new InvalidOperationException("rgb-chain-thread-changed");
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
            var old = claim;
            claim = null;
            plans = null;
            old?.Dispose();
        }
    }
}
