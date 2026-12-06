using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Export.Execution
{
    /// <summary>一回の書き出しで参加 Writer の終了を確定します。
    /// セッションは InputClosed の前にフレームの読取りとネイティブ処理を終えます。GPU 完了は別経路で確認します。</summary>
    internal sealed class WriterParticipantTermination : IDisposable
    {
        private static readonly object retentionGate = new();
        private static readonly HashSet<WriterParticipantTermination> retained = [];
        private readonly object gate = new();
        private readonly IColorManagedVideoFileWriter participant;
        private readonly bool savesOnDispose;
        private readonly List<Exception> failures = [];
        private readonly TaskCompletionSource cpuClosure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? externalCompletion;
        private bool completionCaptured;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool started, closed, finalizing, committing, terminal, cleanupStarted, cleanupFinished, abortRequested, ownerReleased;
        private bool hasCleanupFailure;
        private int calls;
        internal Task Completion => completion.Task;
        private readonly TaskCompletionSource retirement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Retirement => retirement.Task;
        internal Task CpuClosure => cpuClosure.Task;
        internal bool HasCleanupFailure
        {
            get
            {
                lock (gate)
                {
                    return hasCleanupFailure;
                }
            }
        }
        internal WriterParticipantTermination(IColorManagedVideoFileWriter participant, bool savesOnDispose = false)
        {
            this.participant = participant ?? throw new ArgumentNullException(nameof(participant));
            this.savesOnDispose = savesOnDispose;
        }
        internal void CaptureCompletion()
        {
            lock (gate)
            {
                if (completionCaptured)
                {
                    return;
                }

                completionCaptured = true;
                calls++;
            }
            lock (retentionGate)
            {
                retained.Add(this);
            }

            try
            {
                externalCompletion = participant.Completion ?? throw new InvalidOperationException("Writer returned null Completion.");
            }
            catch (Exception error) { lock (gate) { hasCleanupFailure = true; AddFailure(error); } throw; }
            finally { EndCall(); }
        }
        internal void Begin()
        {
            lock (gate)
            {
                if (started || terminal)
                {
                    throw new InvalidOperationException("Writer operation already started or terminated.");
                }

                started = true;
                calls++;
            }
        }
        internal void Attach(VideoFileWriterColorContext context, CancellationToken cancellation)
        {
            lock (gate)
            {
                if (!started || terminal)
                {
                    throw new InvalidOperationException("Writer attachment is closed.");
                }

                calls++;
            }
            try
            {
                participant.Attach(context, cancellation);
            }
            finally { EndCall(); }
        }
        internal void Invoke(Action action)
        {
            lock (gate)
            {
                if (!started || closed || terminal)
                {
                    throw new InvalidOperationException("Writer input is closed.");
                }

                calls++;
            }
            try
            {
                action();
            }
            finally { EndCall(); }
        }
        internal void ReleaseOwner()
        {
            lock (gate)
            {
                if (ownerReleased)
                {
                    return;
                }

                ownerReleased = true;
            }
            var error = EndCall();
            if (error is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            }
        }
        internal void InputClosed()
        {
            lock (gate)
            {
                if (closed)
                {
                    return;
                }

                if (!started || terminal || calls != 1)
                {
                    throw new InvalidOperationException("Writer input closure requires an active idle operation.");
                }

                closed = true;
                calls++;
            }
            Exception? error = null, cleanupFailure = null;
            try
            {
                if (savesOnDispose)
                {
                    lock (gate)
                    {
                        terminal = true;
                    }
                }
                else
                {
                    participant.InputClosed();
                }
            }
            catch (Exception failure) { error = failure; AbortCore(failure, true); }
            finally { cleanupFailure = EndCall(); }
            if (error is not null || cleanupFailure is not null)
            {
                ThrowFailures();
            }
        }
        internal void FinalizeAndCommit() => FinalizeAndCommit(null);

        internal void FinalizeAndCommit(Action<Action>? withCurrentOutputOwner)
        {
            lock (gate)
            {
                if (terminal || finalizing)
                {
                    return;
                }

                if (!started || !closed || calls != 1)
                {
                    throw new InvalidOperationException("Writer finalize requires completed input closure.");
                }

                finalizing = true;
                calls++;
            }
            Exception? error = null;
            try
            {
                participant.FinalizeOutput();
                lock (gate)
                {
                    void Accept()
                    {
                        if (terminal)
                        {
                            throw new OperationCanceledException("Writer output was aborted during finalization.");
                        }

                        committing = true;
                    }

                    if (withCurrentOutputOwner is { } owner)
                    {
                        owner(Accept);
                    }
                    else
                    {
                        Accept();
                    }
                }
                participant.CommitOutput();
                lock (gate)
                {
                    terminal = true;
                    committing = false;
                }
            }
            catch (Exception failure)
            {
                error = failure;
                lock (gate)
                {
                    committing = false;
                }

                AbortCore(failure, true);
            }
            finally { EndCall(); }
            if (error is not null)
            {
                ThrowFailures();
            }
        }
        internal void Abort(Exception? reason) => AbortCore(reason, false);
        private void AbortCore(Exception? reason, bool operationFailure)
        {
            lock (gate)
            {
                if (operationFailure && reason is not null)
                {
                    AddFailure(reason);
                }

                if (committing || abortRequested || terminal && !(savesOnDispose && !cleanupFinished))
                {
                    return;
                }

                abortRequested = true;
                terminal = true;
                calls++;
            }
            lock (retentionGate)
            {
                retained.Add(this);
            }
            // CPU 処理の終了を待つ前に、FinalizeOutput 内で停止している参加側にもキャンセルを通知する。
            Exception? abortFailure = null, cleanupFailure = null;
            try
            {
                participant.AbortOutput(reason);
            }
            catch (Exception failure) { abortFailure = failure; lock (gate) { hasCleanupFailure = true; AddFailure(failure); } }
            finally { cleanupFailure = EndCall(); }
            if (!operationFailure)
            {
                // 別の CPU コールバックの一次エラーは、その呼び出し元と Completion に渡す。
                // 並行して成功した Abort 通知にはそのエラーを渡さない。
                if (abortFailure is not null && cleanupFailure is not null)
                {
                    throw new AggregateException(abortFailure, cleanupFailure);
                }

                if (abortFailure is not null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(abortFailure).Throw();
                }

                if (cleanupFailure is not null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
                }
            }
        }
        private Exception? EndCall()
        {
            bool cleanup;
            lock (gate)
            {
                calls--;
                cleanup = terminal && calls == 0 && !cleanupStarted;
                if (cleanup)
                {
                    cleanupStarted = true;
                }
            }
            if (!cleanup)
            {
                CompleteCpuClosure();
                return null;
            }
            Exception? cleanupFailure = null;
            try
            {
                participant.Dispose();
            }
            catch (Exception failure)
            {
                cleanupFailure = failure;
                // 同梱 Writer の Dispose はエンコードや保存の失敗も報告する。
                // 資源の使用終了は独立した Completion で確認するため、保存失敗だけで GPU グラフの解放を留保しない。
                lock (gate)
                {
                    if (!savesOnDispose)
                    {
                        hasCleanupFailure = true;
                    }

                    AddFailure(failure);
                }
            }
            lock (gate)
            {
                cleanupFinished = true;
            }

            CompleteCpuClosure();
            _ = ObserveCompletion();
            return cleanupFailure;
        }
        private void CompleteCpuClosure()
        {
            lock (gate)
            {
                if (!cleanupFinished || calls != 0)
                {
                    return;
                }

                if (hasCleanupFailure)
                {
                    cpuClosure.TrySetException(new AggregateException("Writer CPU closure failed.", failures));
                }
                else
                {
                    cpuClosure.TrySetResult();
                }
            }
        }
        private async Task ObserveCompletion()
        {
            try
            {
                await cpuClosure.Task.ConfigureAwait(false);
            }
            catch (Exception error) { lock (gate) { hasCleanupFailure = true; AddFailure(error); } }
            var proof = externalCompletion;
            if (proof is null)
            {
                lock (gate)
                {
                    hasCleanupFailure = true;
                    if (failures.Count == 0)
                    {
                        AddFailure(new InvalidOperationException("Writer Completion is unavailable."));
                    }
                }
            }
            else
            {
                try
                {
                    await proof.ConfigureAwait(false);
                }
                catch (Exception error) { lock (gate) { hasCleanupFailure = true; AddFailure(error); } }
            }

            Exception[] errors;
            lock (gate)
            {
                errors = failures.ToArray();
            }

            bool safe;
            lock (gate)
            {
                safe = !hasCleanupFailure && cpuClosure.Task.IsCompletedSuccessfully;
            }

            if (safe)
            {
                retirement.TrySetResult();
                lock (retentionGate)
                {
                    retained.Remove(this);
                }
            }
            else
            {
                retirement.TrySetException(new AggregateException("Writer retirement could not be proven.", errors));
                lock (retentionGate)
                {
                    retained.Add(this);
                }
            }
            if (errors.Length == 0)
            {
                completion.TrySetResult();
            }
            else
            {
                completion.TrySetException(new AggregateException("Writer termination failed.", errors));
            }
        }
        internal bool ReleaseCompletedCancellation(CancellationToken cancellation)
        {
            bool Pure(Exception error) => error is OperationCanceledException c ? c.CancellationToken == cancellation && c.InnerException is null :
                error is AggregateException a && a.InnerExceptions.Count > 0 && a.InnerExceptions.All(Pure);
            lock (gate)
            {
                if (!cancellation.IsCancellationRequested || !completion.Task.IsCompleted || !cpuClosure.Task.IsCompletedSuccessfully ||
                    hasCleanupFailure || externalCompletion?.IsCompletedSuccessfully != true || !failures.All(Pure))
                {
                    return false;
                }
            }
            lock (retentionGate)
            {
                retained.Remove(this);
            }

            return true;
        }
        private void AddFailure(Exception error)
        {
            if (!failures.Contains(error))
            {
                failures.Add(error);
            }
        }
        private void ThrowFailures()
        {
            Exception[] errors;
            lock (gate)
            {
                errors = failures.ToArray();
            }

            if (errors.Length == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
            }

            if (errors.Length != 0)
            {
                throw new AggregateException("Writer participant termination failed.", errors);
            }
        }
        public void Dispose() => Abort(null);
    }
}
