using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorPipeline.Effects;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.State
{
    internal sealed partial class FrameStateOwner
    {
        internal bool IsManagedEffectCurrent(ManagedEffectTransaction transaction)
        {
            lock (gate)
            {
                if (!sources.TryGetValue(transaction.Source.Source, out var holder) || !ReferenceEquals(holder.Handle, transaction.Source))
                {
                    return false;
                }

                CloseOnPendingFailure(holder);
                return !disposed && ReferenceEquals(holder.EffectTransaction, transaction)
                    && !holder.Closing && holder.Updating && holder.InFlight == 1 && ReferenceEquals(holder.Active, transaction.Token)
                    && holder.Thread == Environment.CurrentManagedThreadId && transaction.Thread == Environment.CurrentManagedThreadId
                    && !transaction.Token.IsFaulted && transaction.Token.RetirementSucceeded is null;
            }
        }
        /// <summary>スコープの後片付けが済んだ時点で、所有済みの候補を一つ返します。
        /// 中核が操作内のネイティブ DrawResult を一括で確定します。ソースのロック中は外部コールバックを呼びません。</summary>
        internal ManagedEffectResult RunManagedUpdate(FrameSourceHandle source, FrameExecutionToken token,
            EffectExecutionStamp effect, IColorFrame borrowedInput, EffectColorState color,
            ColorEncoding? processing, ProjectColorDefinitionSnapshot definitions, IManagedEffectParticipant participant,
            Action nativeUpdate, CancellationToken cancellation = default,
            ManagedEffectProcessingSemantics? projectSemantics = null, HostDrawResultId drawResult = default, double? projectInputWhiteNits = null, ManagedEffectProjectColorContext? projectOutputContext = null)
        {
            ArgumentNullException.ThrowIfNull(borrowedInput);
            ArgumentNullException.ThrowIfNull(color);
            ArgumentNullException.ThrowIfNull(definitions);
            ArgumentNullException.ThrowIfNull(participant);
            ArgumentNullException.ThrowIfNull(nativeUpdate);
            cancellation.ThrowIfCancellationRequested();
            if (!effect.IsValid || effect.HostGeneration != source.Root.HostGeneration || color.ContextGeneration != effect.ContextGeneration)
            {
                throw new ArgumentException("Managed effect identities or color generation differ.");
            }

            Holder holder;
            ManagedEffectTransaction transaction;
            lock (gate)
            {
                holder = RequireRoot(source, token);
                if (holder.EffectTransaction is not null || holder.Publication is not null)
                {
                    throw new InvalidOperationException("Managed effect transaction is recursive or publication started.");
                }

                transaction = new(this, source, token, effect, color, processing, definitions, cancellation, projectSemantics, drawResult, projectInputWhiteNits, projectOutputContext);
                holder.EffectTransaction = transaction;
                holder.InFlight++;
            }
            ManagedEffectResult? candidate = null;
            Exception? failure = null;
            var cleanupErrors = new List<Exception>();
            try
            {
                try
                {
                    transaction.Acquire(borrowedInput);
                    transaction.OwnedScope = participant.BeginManagedUpdate(transaction) ?? throw new InvalidOperationException("Missing managed update scope.");
                    transaction.Validate();
                    nativeUpdate();
                    transaction.Validate();
                    candidate = transaction.OwnedScope.TakeResult() ?? throw new InvalidOperationException("Missing managed effect result.");
                    transaction.OwnedResult = candidate;
                    transaction.OwnedResultOutput = candidate.Output;
                    transaction.ValidateResult(candidate);
                }
                catch (Exception error) { failure = error; }
                transaction.Closing = true;
                try
                {
                    transaction.OwnedScope?.Dispose();
                    transaction.OwnedScope = null;
                }
                catch (Exception error) { cleanupErrors.Add(error); }
                try
                {
                    transaction.OwnedInput?.Dispose();
                    transaction.OwnedInput = null;
                }
                catch (Exception error) { cleanupErrors.Add(error); }
                if (failure is null && cleanupErrors.Count == 0)
                {
                    try
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (!IsManagedEffectCurrent(transaction))
                        {
                            throw new InvalidOperationException("Managed root closed during cleanup.");
                        }

                        if (!FrameBorrow.Matches(transaction.CandidateHeader!, transaction.OwnedResultOutput!.Info))
                        {
                            throw new InvalidOperationException("Managed candidate changed during cleanup.");
                        }

                        cancellation.ThrowIfCancellationRequested();
                        if (!IsManagedEffectCurrent(transaction))
                        {
                            throw new InvalidOperationException("Managed root closed during candidate postcheck.");
                        }
                    }
                    catch (Exception error) { failure = error; }
                }
                if (failure is not null || cleanupErrors.Count != 0)
                {
                    token.Fault("managed-effect-update-failed");
                    try
                    {
                        candidate?.Dispose();
                        candidate = null;
                        transaction.OwnedResult = null;
                        transaction.OwnedResultOutput = null;
                    }
                    catch (Exception error) { cleanupErrors.Add(error); }
                    var errors = new List<Exception>();
                    if (failure is not null)
                    {
                        errors.Add(failure);
                    }

                    errors.AddRange(cleanupErrors);
                    if (failure is OperationCanceledException cancelled && cancelled.CancellationToken == cancellation && cancellation.IsCancellationRequested)
                    {
                        throw cleanupErrors.Count == 0 ? cancelled : new OperationCanceledException("Managed Update cancelled; cleanup failed.", new AggregateException(errors), cancellation);
                    }

                    if (errors.Count == 1)
                    {
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
                    }

                    throw new AggregateException("Managed Update and cleanup failed.", errors);
                }
                transaction.OwnedResult = null;
                transaction.OwnedResultOutput = null;
                return candidate!;
            }
            finally
            {
                lock (gate)
                {
                    if (cleanupErrors.Count != 0)
                    {
                        holder.FailedEffects.Add(transaction);
                        if (failure is not null)
                        {
                            holder.Failures.Add(failure);
                        }

                        holder.Failures.AddRange(cleanupErrors);
                        MarkClosing(holder, "managed-effect-cleanup-failed");
                    }
                    holder.EffectTransaction = null;
                }
                EndOperation(holder);
            }
        }
    }
}
