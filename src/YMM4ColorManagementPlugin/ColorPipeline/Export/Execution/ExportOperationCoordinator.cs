using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Export.Execution
{
    /// <summary>確定済みの書き出し操作を管理します。最終フレームの GPU 使用終了を確認する処理は中核から受け取ります。
    /// この操作表はネイティブ Writer の状態観測や GPU 完了の判定を行いません。</summary>
    internal sealed class ExportOperationCoordinator : IDisposable
    {
        private static readonly object retentionGate = new();
        private static readonly HashSet<ExportOperationCoordinator> retained = [];
        private readonly object gate = new();
        private readonly Dictionary<HostObjectId, Operation> operations = [];
        private readonly HashSet<WriterParticipantTermination> rejectedOwners = [];
        private readonly AsyncLocal<Operation?> current = new();
        private readonly ProjectColorPolicyRenderScope policy;
        private bool closed, disposed;
        private Task completion = Task.CompletedTask;
        internal Task Completion
        {
            get
            {
                lock (gate)
                {
                    return completion;
                }
            }
        }
        private Task cpuClosure = Task.CompletedTask;
        internal Task CpuClosure
        {
            get
            {
                lock (gate)
                {
                    return cpuClosure;
                }
            }
        }
        private Task retirement = Task.CompletedTask;
        internal Task Retirement
        {
            get
            {
                lock (gate)
                {
                    return retirement;
                }
            }
        }
        internal ExportOperationCoordinator(ProjectColorPolicyRenderScope policy) => this.policy = policy ?? throw new ArgumentNullException(nameof(policy));
        internal int OperationCount
        {
            get
            {
                lock (gate)
                {
                    return operations.Count;
                }
            }
        }
        internal bool IsRetainedForTests
        {
            get
            {
                lock (retentionGate)
                {
                    return retained.Contains(this);
                }
            }
        }
        internal Scope StartStandardOperation(HostObjectId writer, ProjectColorOperationSnapshot frozen, CancellationToken cancellation = default, Action? completePendingGpu = null)
        {
            ArgumentNullException.ThrowIfNull(frozen);
            if (!writer.IsValid || writer.HostGeneration != frozen.Root.HostGeneration || frozen.ProjectOwner is null)
            {
                throw new ArgumentException("Store-issued writer Project required.");
            }

            var operation = new Operation(writer, frozen, null, completePendingGpu ?? (() => { }), true, cancellation);
            IRenderPolicyScope? render = null;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (operations.ContainsKey(writer))
                {
                    throw new InvalidOperationException("Writer already has an operation.");
                }

                operations.Add(writer, operation);
            }
            try
            {
                render = policy.BeginOperationBoundary(writer, frozen, frozen.CaptureSettings());
                var scope = new Scope(this, operation, render, current.Value);
                current.Value = operation;
                return scope;
            }
            catch
            {
                try
                {
                    render?.Dispose();
                }
                finally
                {
                    operation.FileEnded();
                    lock (gate)
                    {
                        operations.Remove(writer);
                    }

                    UpdateRetention();
                }
                throw;
            }
        }
        // 呼び出し時に新規受信側の所有権を受け取る。受け入れや Attach に失敗した場合もここで後片付けする。
        internal WriterSession AttachCurrentWriter(IColorManagedVideoFileWriter ownedReceiver, int width, int height, Func<bool> isCurrent,
            bool savesOnDispose = false, bool deferCancellationUntilDispose = false, bool useProjectOutput = false,
            Action<Action>? withCurrentProject = null, YMM4ColorManagementPlugin.PluginApi.Color.IResourceMemoryHost? resourceMemory = null)
        {
            ArgumentNullException.ThrowIfNull(ownedReceiver);
            WriterSession? session = null;
            var alreadyOwned = false;
            try
            {
                lock (gate)
                {
                    alreadyOwned = operations.Values.Any(o => o.Session?.OwnsReceiver(ownedReceiver) == true);
                }

                if (alreadyOwned)
                {
                    throw new InvalidOperationException("Writer receiver already belongs to an operation.");
                }

                var operation = RequireCurrentOperation();
                var context = Negotiation.WriterInputAgreement.CreateContext(operation.Frozen, Guid.NewGuid().ToString("N"), width, height, resourceMemory);
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    alreadyOwned = operations.Values.Any(o => o.Session?.OwnsReceiver(ownedReceiver) == true);
                    if (alreadyOwned)
                    {
                        throw new InvalidOperationException("Writer receiver already belongs to an operation.");
                    }

                    if (!ReferenceEquals(operations.GetValueOrDefault(operation.Writer), operation))
                    {
                        throw new InvalidOperationException("Writer operation closed during attachment.");
                    }

                    session = operation.Upgrade(() => new(operation.Writer, operation.Frozen, ownedReceiver, context, isCurrent, operation.Cancellation,
                        savesOnDispose, deferCancellationUntilDispose, useProjectOutput, withCurrentProject));
                }
                session.Attach();
                return session;
            }
            catch (Exception original)
            {
                if (session is null)
                {
                    lock (gate)
                    {
                        alreadyOwned |= operations.Values.Any(o => o.Session?.OwnsReceiver(ownedReceiver) == true);
                    }
                }

                if (alreadyOwned)
                {
                    throw;
                }

                if (session is not null)
                {
                    try
                    {
                        session.Abort(original);
                    }
                    catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
                }
                else
                {
                    var rejected = new WriterParticipantTermination(ownedReceiver);
                    rejected.Begin();
                    lock (gate)
                    {
                        rejectedOwners.Add(rejected);
                        if (closed)
                        {
                            CaptureCloseProofs();
                        }
                    }
                    _ = ObserveRejected(rejected);
                    var causes = new List<Exception> { original };
                    try
                    {
                        rejected.CaptureCompletion();
                    }
                    catch (Exception cleanup) { causes.Add(cleanup); }
                    try
                    {
                        rejected.Abort(original);
                    }
                    catch (Exception cleanup) { causes.Add(cleanup); }
                    try
                    {
                        rejected.ReleaseOwner();
                    }
                    catch (Exception cleanup) { causes.Add(cleanup); }
                    if (causes.Count > 1)
                    {
                        throw new AggregateException(causes);
                    }
                }
                throw;
            }
        }
        internal bool HasAdmittedOperation
        {
            get
            {
                var operation = current.Value;
                lock (gate)
                {
                    return !disposed && operation is not null &&
                        ReferenceEquals(operations.GetValueOrDefault(operation.Writer), operation);
                }
            }
        }

        internal bool TryGetCurrent(out ProjectColorOperationSnapshot frozen)
        {
            frozen = current.Value?.Frozen!;
            return frozen is not null;
        }
        internal Operation RequireCurrentOperation()
        {
            var operation = current.Value ?? throw new InvalidOperationException("Native writer operation absent.");
            RequireCurrent(operation.Writer);
            return operation;
        }
        internal void RequireCurrent(HostObjectId writer)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (current.Value is not { } operation || operation.Writer != writer || !operations.TryGetValue(writer, out var exact) || !ReferenceEquals(operation, exact))
                {
                    throw new InvalidOperationException("Native writer operation absent.");
                }
            }
        }
        internal IRenderPolicyScope BeginRender(HostObjectId source, HostObjectId member)
        {
            var operation = current.Value ?? throw new InvalidOperationException("Export operation scope absent.");
            return policy.BeginRender(source, member, operation.Frozen);
        }
        internal void CompleteInput(Scope scope)
        {
            ArgumentNullException.ThrowIfNull(scope);
            if (!ReferenceEquals(scope.Owner, this))
            {
                throw new ArgumentException("Foreign operation scope.");
            }

            var causes = new List<Exception>();
            try
            {
                scope.Operation.CloseInput();
            }
            catch (Exception original) { causes.Add(original); try { scope.Operation.Abort(original); } catch (Exception cleanup) { causes.Add(cleanup); } }
            try
            {
                scope.Dispose();
            }
            catch (Exception cleanup) { causes.Add(cleanup); }
            if (causes.Count > 0)
            {
                throw new AggregateException(causes);
            }
        }
        internal async Task ObserveCompletionAsync(HostObjectId writer, Task fileTask, CancellationToken cancellation)
        {
            ArgumentNullException.ThrowIfNull(fileTask);
            Operation? operation;
            lock (gate)
            {
                operation = operations.GetValueOrDefault(writer);
                if (operation is null && !closed)
                {
                    throw new InvalidOperationException("Writer operation absent.");
                }
            }
            if (operation is null)
            {
                await fileTask.ConfigureAwait(false);
                return;
            }
            if (operation.Session?.SavesOnDispose == true)
            {
                // 保存はネイティブの Dispose が担当済みなので、ここでは失敗と資源の使用終了を確認する。
                var failures = new List<Exception>();
                try
                {
                    await fileTask.ConfigureAwait(false);
                }
                catch (Exception error) { failures.Add(error); }
                try
                {
                    operation.CloseInput();
                }
                catch (Exception error) { failures.Add(error); try { operation.Abort(error); } catch (Exception cleanup) { failures.Add(cleanup); } }
                try
                {
                    operation.Session.Dispose();
                }
                catch (Exception error) { failures.Add(error); }
                operation.FileEnded();
                try
                {
                    await operation.Completion.ConfigureAwait(false);
                }
                catch (Exception error) { failures.Add(error); }
                if (operation.Retirement.IsCompletedSuccessfully)
                {
                    lock (gate)
                    {
                        if (ReferenceEquals(operations.GetValueOrDefault(writer), operation))
                        {
                            operations.Remove(writer);
                        }
                    }

                    UpdateRetention();
                }
                else
                {
                    RetainFailure();
                }

                if (failures.Count > 0 && operation.Retirement.IsCompletedSuccessfully && !operation.Session.HasCleanupFailure
                    && failures.All(error => FindOperationCancellation(error, cancellation) is not null))
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(FindOperationCancellation(failures[0], cancellation)!).Throw();
                }

                if (failures.Count == 1)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
                }

                if (failures.Count > 1)
                {
                    throw new AggregateException("Export and resource cleanup failed.", failures);
                }

                return;
            }
            var causes = new List<Exception>();
            var fileCompleted = false;
            var writerTerminal = false;

            var cleanupFailed = false;
            OperationCanceledException? operationCancellation = null;
            try
            {
                await fileTask.ConfigureAwait(false);
                fileCompleted = true;
                operation.CloseInput(() => writerTerminal = true);
                // YMM4 標準経路ではキャンセル後も成功が返ることがある。
                // 標準経路ではその結果を保ち、カラーマネジメントセッションを中止した場合は同じトークンのキャンセルを返す。
                if (cancellation.IsCancellationRequested)
                {
                    var managed = operation.Session is not null;
                    var cancelled = new OperationCanceledException(cancellation);
                    operation.Abort(cancelled);
                    if (managed)
                    {
                        writerTerminal = true;
                        throw cancelled;
                    }
                }
                else
                {
                    writerTerminal = true;
                    operation.Commit();
                }
            }
            catch (Exception original)
            {
                // ネイティブの WaitAll はフレーム処理のキャンセルを AggregateException に包む。
                // 型付きのメディア受付終了でも操作トークンの取消を受ける。
                // 資源の返却を証明できた場合に限り、元の取消として扱う。
                operationCancellation = !fileCompleted || writerTerminal && operation.Session is not null
                    ? FindOperationCancellation(original, cancellation) : null;
                var primary = (Exception?)operationCancellation ?? original;
                causes.Add(primary);
                try
                {
                    operation.Abort(primary);
                }
                catch (Exception cleanup) { cleanupFailed = true; causes.Add(cleanup); }
            }
            try
            {
                operation.Session?.Dispose();
            }
            catch (Exception cleanup) { cleanupFailed = true; causes.Add(cleanup); }
            operation.FileEnded();
            try
            {
                await operation.Completion.ConfigureAwait(false);
            }
            catch (Exception cleanup) { causes.Add(cleanup); }
            bool pureCancellation = operationCancellation is not null && operation.Retirement.IsCompletedSuccessfully && !cleanupFailed && operation.Session?.HasCleanupFailure != true && causes.All(error => FindOperationCancellation(error, cancellation) is not null);
            bool cancellationDrained = pureCancellation && operation.Session?.ReleaseCompletedCancellation(cancellation) == true;
            if ((operation.Retirement.IsCompletedSuccessfully || cancellationDrained))
            {
                lock (gate)
                {
                    if (ReferenceEquals(operations.GetValueOrDefault(writer), operation))
                    {
                        operations.Remove(writer);
                    }
                }

                UpdateRetention();
            }
            else
            {
                RetainFailure();
            }

            if (pureCancellation)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(FindOperationCancellation(causes[0], cancellation)!).Throw();
            }

            if (causes.Count > 0)
            {
                throw new AggregateException("Export operation and cleanup failed.", causes);
            }
        }
        private static OperationCanceledException? FindOperationCancellation(Exception error, CancellationToken cancellation)
        {
            if (!cancellation.IsCancellationRequested)
            {
                return null;
            }

            if (error is OperationCanceledException cancelled)
            {
                return cancelled.CancellationToken == cancellation && cancelled.InnerException is null ? cancelled : null;
            }

            if (error is not AggregateException aggregate || aggregate.InnerExceptions.Count == 0)
            {
                return null;
            }

            OperationCanceledException? first = null;
            foreach (var inner in aggregate.InnerExceptions)
            {
                var current = FindOperationCancellation(inner, cancellation);
                if (current is null)
                {
                    return null;
                }

                first ??= current;
            }
            return first;
        }
        private void RetainFailure() => UpdateRetention(true);
        private void UpdateRetention(bool required = false)
        {
            lock (gate)
                lock (retentionGate)
                {
                    if (operations.Count == 0 && rejectedOwners.Count == 0)
                    {
                        retained.Remove(this);
                    }
                    else if (required)
                    {
                        retained.Add(this);
                    }
                }
        }
        private void CaptureCloseProofs()
        {
            // ネイティブ側の CPU 処理の受け付けを閉じてから、中核が最後のタスク一覧を読む。
            completion = Task.WhenAll(operations.Values.Select(o => o.Completion).Concat(rejectedOwners.Select(o => o.Completion)));
            cpuClosure = Task.WhenAll(operations.Values.Select(o => o.CpuClosure).Concat(rejectedOwners.Select(o => o.CpuClosure)));
            retirement = Task.WhenAll(operations.Values.Select(o => o.Retirement).Concat(rejectedOwners.Select(o => o.Retirement)));
        }
        private async Task ObserveRejected(WriterParticipantTermination owner)
        {
            try
            {
                await owner.Retirement.ConfigureAwait(false);
                lock (gate)
                {
                    rejectedOwners.Remove(owner);
                }

                UpdateRetention();
            }
            catch { UpdateRetention(true); }
        }
        internal Task StopAdmission()
        {
            lock (gate)
            {
                if (!closed)
                {
                    closed = true;
                    CaptureCloseProofs();
                }
                return cpuClosure;
            }
        }

        public void Dispose()
        {
            Operation[] snapshot;
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                closed = true;
                snapshot = operations.Values.ToArray();
            }
            var causes = new List<Exception>();
            foreach (var operation in snapshot)
            {
                try
                {
                    operation.Abort(new ObjectDisposedException(nameof(ExportOperationCoordinator)));
                }
                catch (Exception error) { causes.Add(error); }
                try
                {
                    operation.Session?.Dispose();
                }
                catch (Exception error) { causes.Add(error); }
                if (operation.Retirement.IsCompletedSuccessfully)
                {
                    lock (gate)
                    {
                        operations.Remove(operation.Writer);
                    }

                    UpdateRetention();
                }
                else
                {
                    RetainFailure();
                }
            }
            lock (gate)
            {
                CaptureCloseProofs();
            }

            if (causes.Count > 0)
            {
                throw new AggregateException(causes);
            }
        }
        internal sealed class Operation(HostObjectId writer, ProjectColorOperationSnapshot frozen, WriterSession? session, Action completePendingGpu, bool native = false, CancellationToken cancellation = default)
        {
            internal HostObjectId Writer { get; } = writer;
            internal ProjectColorOperationSnapshot Frozen { get; } = frozen;
            internal CancellationToken Cancellation { get; } = cancellation;
            internal WriterSession? Session { get; private set; } = session;
            private readonly TaskCompletionSource fileEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal Task Completion => WhenSessionSettles(static writer => writer.Completion);
            internal Task CpuClosure => WhenSessionSettles(static writer => writer.CpuClosure);
            internal Task Retirement => WhenSessionSettles(static writer => writer.Retirement);

            private async Task WhenSessionSettles(Func<WriterSession, Task> proof)
            {
                // セッションが後から接続しても、ファイル処理とセッションの両方を待つ。
                if (native || Session is null)
                {
                    await fileEnded.Task.ConfigureAwait(false);
                }

                if (Session is { } writer)
                {
                    await proof(writer).ConfigureAwait(false);
                }
            }
            internal void FileEnded() => fileEnded.TrySetResult();
            private readonly object gate = new();
            private bool inputClosed, inputClosing, terminal;
            internal WriterSession Upgrade(Func<WriterSession> create)
            {
                lock (gate)
                {
                    if (!native || Session is not null || terminal || inputClosed || inputClosing || fileEnded.Task.IsCompleted)
                    {
                        throw new InvalidOperationException("Native Writer attachment is closed or already selected.");
                    }

                    return Session = create();
                }
            }
            internal void CloseInput() => CloseInput(null);

            internal void CloseInput(Action? beforeWriterInputClosed)
            {
                lock (gate)
                {
                    if (inputClosed)
                    {
                        return;
                    }

                    if (inputClosing)
                    {
                        throw new InvalidOperationException("Export input closure is already in progress.");
                    }

                    if (terminal)
                    {
                        return;
                    }

                    inputClosing = true;
                }
                try
                {
                    completePendingGpu();
                    lock (gate)
                    {
                        if (terminal)
                        {
                            return;
                        }
                    }

                    beforeWriterInputClosed?.Invoke();
                    Session?.InputClosed();
                    lock (gate)
                    {
                        inputClosed = true;
                    }
                }
                finally
                {
                    lock (gate)
                    {
                        inputClosing = false;
                    }
                }
            }
            internal void Commit()
            {
                lock (gate)
                {
                    if (terminal)
                    {
                        return;
                    }

                    terminal = true;
                }
                Session?.FinalizeAndCommit();
            }
            internal void Abort(Exception? error)
            {
                lock (gate)
                {
                    if (terminal)
                    {
                        return;
                    }

                    terminal = true;
                }
                Session?.Abort(error);
            }
        }
        internal sealed class Scope(ExportOperationCoordinator owner, Operation operation, IRenderPolicyScope render, Operation? parent) : IDisposable
        {
            internal ExportOperationCoordinator Owner => owner;
            internal Operation Operation => operation;
            private readonly AsyncLocal<bool> closed = new();
            public void Dispose()
            {
                if (closed.Value)
                {
                    return;
                }

                if (!ReferenceEquals(owner.current.Value, operation))
                {
                    throw new InvalidOperationException("Export scopes close out of order.");
                }

                render.Dispose();
                owner.current.Value = parent;
                closed.Value = true;
            }
        }
    }
}
