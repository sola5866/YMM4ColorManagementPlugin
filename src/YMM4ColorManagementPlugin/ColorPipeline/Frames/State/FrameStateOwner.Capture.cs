using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.State
{
    internal sealed partial class FrameStateOwner
    {
        // 既存ソースの受け付け範囲で、一度だけ同期的に内部コピーする。
        // 外部エフェクトへの委譲、結果の取り決め、色設定の判断は、この経路では不要。
        internal ITransformOutputLease RunInternalCapture(FrameSourceHandle source, FrameExecutionToken token,
            EffectExecutionStamp effect, IColorFrame borrowedInput, Func<IFrameUpdateReadAuthority, IColorFrame, ITransformOutputLease> capture,
            CancellationToken cancellation = default)
        {
            ArgumentNullException.ThrowIfNull(borrowedInput);
            ArgumentNullException.ThrowIfNull(capture);
            cancellation.ThrowIfCancellationRequested();
            if (!effect.IsValid || effect.HostGeneration != source.Root.HostGeneration)
            {
                throw new ArgumentException("Capture effect identity differs from its source.");
            }

            Holder holder;
            var operation = new CaptureOperation(this, source, token, cancellation);
            lock (gate)
            {
                holder = RequireRoot(source, token);
                if (holder.Publication is not null)
                {
                    throw new InvalidOperationException("Capture cannot enter a publishing frame.");
                }

                holder.InFlight++;
            }
            Exception? failure = null;
            var cleanup = new List<Exception>();
            ColorFrameInfo? inputHeader = null, candidateHeader = null;
            try
            {
                try
                {
                    operation.Check();
                    inputHeader = borrowedInput.Info;
                    operation.Check();
                    if (inputHeader.Frame != token.Frame || inputHeader.Context != token.Context)
                    {
                        throw new InvalidOperationException("Capture input differs from its exact frame.");
                    }

                    operation.Input = FrameBorrow.RetainExact(borrowedInput);
                    operation.Check();
                    if (!FrameBorrow.Matches(inputHeader, operation.Input.Info))
                    {
                        throw new InvalidOperationException("Capture input changed during retention.");
                    }

                    operation.Check();
                    operation.Output = capture(operation, operation.Input) ?? throw new InvalidOperationException("Capture output absent.");
                    operation.Check();
                    candidateHeader = operation.Output.Info;
                    if (candidateHeader.Frame != token.Frame || candidateHeader.Context != token.Context || candidateHeader.Effect != effect)
                    {
                        throw new InvalidOperationException("Capture output differs from its exact operation.");
                    }

                    if (!FrameBorrow.Matches(inputHeader, operation.Input.Info))
                    {
                        throw new InvalidOperationException("Capture input changed during execution.");
                    }

                    operation.Check();
                }
                catch (Exception error) { failure = error; }
                operation.Closed = true; // プロバイダーの後片付けに入る前に、コールバックの操作権限を閉じる。
                Return(ref operation.Input);
                if (failure is null && cleanup.Count == 0)
                {
                    try
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (!IsCaptureCurrent(operation) || !FrameBorrow.Matches(candidateHeader!, operation.Output!.Info) || !IsCaptureCurrent(operation))
                        {
                            throw new InvalidOperationException("Capture root or output changed during cleanup.");
                        }

                        cancellation.ThrowIfCancellationRequested();
                    }
                    catch (Exception error) { failure = error; }
                }

                if (failure is not null || cleanup.Count != 0)
                {
                    token.Fault("internal-capture-failed");
                    Return(ref operation.Output);
                    var errors = new List<Exception>();
                    if (failure is not null)
                    {
                        errors.Add(failure);
                    }

                    errors.AddRange(cleanup);
                    if (failure is OperationCanceledException cancelled && cancelled.CancellationToken == cancellation && cancellation.IsCancellationRequested)
                    {
                        throw cleanup.Count == 0 ? cancelled : new OperationCanceledException("Capture cancelled; cleanup failed.", new AggregateException(errors), cancellation);
                    }

                    if (errors.Count == 1)
                    {
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
                    }

                    throw new AggregateException("Capture execution and cleanup failed.", errors);
                }
                var result = operation.Output!;
                operation.Output = null;
                return result;
            }
            finally
            {
                operation.Closed = true;
                lock (gate)
                {
                    if (cleanup.Count != 0)
                    {
                        holder.FailedCaptures.Add(operation);
                        if (failure is not null)
                        {
                            holder.Failures.Add(failure);
                        }

                        holder.Failures.AddRange(cleanup);
                        MarkClosing(holder, "internal-capture-cleanup-failed");
                    }
                }

                EndOperation(holder);
            }
            void Return<T>(ref T? value) where T : class, IDisposable
            {
                try
                {
                    value?.Dispose();
                    value = null;
                }
                catch (Exception error) { cleanup.Add(error); }
            }
        }
        private bool IsCaptureCurrent(CaptureOperation operation)
        {
            lock (gate)
            {
                if (!sources.TryGetValue(operation.Source.Source, out var holder) || !ReferenceEquals(holder.Handle, operation.Source))
                {
                    return false;
                }

                CloseOnPendingFailure(holder);
                return !disposed && !holder.Closing && holder.Updating && holder.InFlight == 1 && holder.EffectTransaction is null
                    && ReferenceEquals(holder.Active, operation.Token) && holder.Thread == Environment.CurrentManagedThreadId && operation.Thread == Environment.CurrentManagedThreadId
                    && !operation.Token.IsFaulted && operation.Token.RetirementSucceeded is null;
            }
        }
        private sealed class CaptureOperation(FrameStateOwner owner, FrameSourceHandle source, FrameExecutionToken token, CancellationToken cancellation) : IFrameUpdateReadAuthority
        {
            internal readonly FrameSourceHandle Source = source; internal readonly FrameExecutionToken Token = token;
            internal readonly int Thread = Environment.CurrentManagedThreadId;
            internal IColorFrame? Input; internal ITransformOutputLease? Output; internal bool Closed;
            public FrameStamp Frame => Token.Frame; public ExecutionContextStamp Context => Token.Context;
            public bool IsCurrent => !Closed && !cancellation.IsCancellationRequested && owner.IsCaptureCurrent(this);
            internal void Check()
            {
                cancellation.ThrowIfCancellationRequested();
                if (!IsCurrent)
                {
                    throw new InvalidOperationException("Capture authority is stale.");
                }
            }
        }
    }
}
