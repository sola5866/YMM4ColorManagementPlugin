using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Preview;
using YMM4ColorManagementPlugin.PluginApi.Registration;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Preview
{
    /// <summary>プロセスの登録表から表示先の所有者を一つ選び、切り替えを直列化します。
    /// ネイティブの提示とルート状態は中核・パイプラインから受け取ります。</summary>
    internal sealed class PreviewOwnerCoordinator
    {
        private sealed record Selection(ParticipantSnapshot Snapshot, RegisteredParticipant? Entry);
        private sealed class BindingSlot(IProviderBindingLease binding)
        {
            private IProviderBindingLease current = binding;
            internal IProviderBindingLease Current => Volatile.Read(ref current);
            private Func<bool>? preparationCurrent;
            internal bool IsCurrent() => Volatile.Read(ref preparationCurrent)?.Invoke() ?? Current.IsCurrent;
            internal void SetPreparationCurrent(Func<bool>? value) => Volatile.Write(ref preparationCurrent, value);
            internal IProviderBindingLease Replace(IProviderBindingLease next) => Interlocked.Exchange(ref current, next);
        }
        private sealed record Active(Selection Selection, BindingSlot Binding, IPreparedColorPreview Owner,
            IPreviewSettingsService Settings, CancellationTokenSource Stopping, ScopedCompositeFramePresenter Presenter,
            Task Completion, Task<PreviewOwnerTerminalResult> Terminal);
        private static readonly object retentionGate = new();
        private static readonly HashSet<PreviewOwnerCoordinator> retained = [];
        private readonly object gate = new();
        private readonly ParticipantRegistry registry;
        private readonly IColorManagementHost host;
        private readonly long hostGeneration;
        private readonly ICompositeFramePresenter presenter;
        private readonly ICompositeFrameRootRegistrar registrar;
        private readonly ICompositionRefreshSource refresh;
        private readonly Func<bool>? beforeFirstPlayer;
        private readonly PreviewSettingsBinding settings;
        private readonly CancellationTokenSource stopping = new();
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<object> unconfirmed = [];
        private readonly List<Exception> failures = [];
        private Selection? latest;
        private Active? active;
        private RegisteredParticipant? terminated;
        private long processed = -1;
        private bool running, closed, faulted, stopNotification;
        private int displayReserved;
        private Task worker = Task.CompletedTask;
        internal Task Completion => completion.Task;
        // Commit の途中から返却の立証まで、同じ提示を別の担当に渡さない。
        internal bool HasDisplayReservation => Volatile.Read(ref displayReserved) != 0;
        internal Task PendingWork
        {
            get
            {
                lock (gate)
                {
                    return worker;
                }
            }
        }
        internal PreviewOwnerCoordinator(ParticipantRegistry registry, IColorManagementHost host, long hostGeneration,
            ICompositeFramePresenter presenter, ICompositeFrameRootRegistrar registrar, ICompositionRefreshSource refresh,
            PreviewSettingsBinding settings, Func<bool>? beforeFirstPlayer = null)
        {
            this.registry = registry ?? throw new ArgumentNullException(nameof(registry));
            this.host = host ?? throw new ArgumentNullException(nameof(host));
            if (hostGeneration <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(hostGeneration));
            }

            this.hostGeneration = hostGeneration;
            this.presenter = presenter ?? throw new ArgumentNullException(nameof(presenter));
            this.registrar = registrar ?? throw new ArgumentNullException(nameof(registrar));
            this.refresh = refresh ?? throw new ArgumentNullException(nameof(refresh));
            this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
            this.beforeFirstPlayer = beforeFirstPlayer;
        }
        internal void RequireStarted(bool allowStandardFallback = false)
        {
            lock (gate)
            {
                if (active is { Completion.IsCompleted: false })
                {
                    return;
                }

                if (allowStandardFallback && !closed && !faulted && failures.Count == 0 && unconfirmed.Count == 0 &&
                    latest is { } selection && processed == selection.Snapshot.Generation)
                {
                    return;
                }

                throw new InvalidOperationException("Selected preview did not prepare and commit: " + startupReason);
            }
        }
        private string startupReason = "not-prepared";
        internal void OnSnapshot(ParticipantSnapshot snapshot, RegisteredParticipant? selected)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            if (selected is not null && (!snapshot.Participants.Any(entry => ReferenceEquals(entry, selected)) || selected.Participant is not IColorManagedPreview))
            {
                throw new ArgumentException("Selected preview is not an exact snapshot member.", nameof(selected));
            }

            lock (gate)
            {
                if (closed || faulted || latest is { } previous && snapshot.Generation <= previous.Snapshot.Generation)
                {
                    return;
                }

                latest = new(snapshot, selected);
                StartWorker();
            }
        }
        private void StartWorker()
        {
            if (running || faulted)
            {
                return;
            }

            running = true;
            worker = Task.Run(Process);
        }
        internal Task StopAsync()
        {
            bool notify;
            lock (gate)
            {
                notify = !closed;
                if (notify)
                {
                    closed = true;
                    stopNotification = true;
                }
            }
            if (notify)
            {
                try
                {
                    stopping.Cancel();
                }
                catch (Exception error)
                {
                    lock (gate)
                    {
                        failures.Add(error);
                    }
                }
                finally { lock (gate) { stopNotification = false; StartWorker(); } }
            }
            return completion.Task;
        }
        private bool Desired(Selection selection)
        {
            if (selection.Snapshot.HostGeneration != hostGeneration || !ReferenceEquals(selection.Snapshot.Host, host) || !registry.IsCurrent(selection.Snapshot))
            {
                return false;
            }

            lock (gate)
            {
                return !closed && !faulted && ReferenceEquals(latest, selection);
            }
        }
        private async Task Process()
        {
            try
            {
                while (true)
                {
                    Selection? desired;
                    Active? previous;
                    bool stop;
                    lock (gate)
                    {
                        desired = latest;
                        previous = active;
                        stop = closed;
                        if (!stop && (desired is null || processed == desired.Snapshot.Generation && previous?.Completion.IsCompleted != true))
                        {
                            running = false;
                            return;
                        }
                    }
                    if (previous is not null)
                    {
                        if (!stop && !previous.Completion.IsCompleted && desired is not null && Desired(desired) &&
                            previous.Selection.Entry?.Generation == desired.Entry?.Generation && ReferenceEquals(previous.Selection.Entry?.Participant, desired.Entry?.Participant))
                        {
                            if (previous.Binding.IsCurrent() || Renew(previous, desired))
                            {
                                processed = desired.Snapshot.Generation;
                                continue;
                            }
                        }
                        lock (gate)
                        {
                            active = null;
                            if (previous.Completion.IsCompleted)
                            {
                                terminated = previous.Selection.Entry;
                            }

                            settings.Unbind(hostGeneration, previous.Binding.Current.Stamp.ParticipantGeneration, previous.Settings);
                        }
                        await End(previous).ConfigureAwait(false);
                    }
                    if (stop)
                    {
                        Exception[] errors;
                        lock (gate)
                        {
                            running = false;
                            if (stopNotification)
                            {
                                return;
                            }

                            errors = failures.ToArray();
                        }
                        if (errors.Length == 0)
                        {
                            completion.TrySetResult();
                        }
                        else
                        {
                            completion.TrySetException(new AggregateException(errors));
                        }

                        stopping.Dispose();
                        return;
                    }
                    if (desired?.Entry is { } entry && !(terminated?.Generation == entry.Generation && ReferenceEquals(terminated.Participant, entry.Participant)) && Desired(desired))
                    {
                        await Prepare(desired).ConfigureAwait(false);
                    }
                    lock (gate)
                    {
                        processed = desired!.Snapshot.Generation;
                    }
                }
            }
            catch (Exception error)
            {
                Exception[] all;
                lock (gate)
                {
                    faulted = true;
                    running = false;
                    failures.Add(error);
                    all = failures.ToArray();
                }
                lock (retentionGate)
                {
                    retained.Add(this);
                }

                completion.TrySetException(new AggregateException("Preview owner transition did not prove closure.", all));
            }
        }
        private bool Renew(Active previous, Selection desired)
        {
            IProviderBindingLease? next = null, old = null;
            try
            {
                if (!registry.TryAcquireBinding(desired.Snapshot, desired.Entry!.Descriptor.Identity, ExecutionDomain.Preview, out next) || next is null ||
                    !ReferenceEquals(next.Host, host) || next.Stamp.HostGeneration != hostGeneration || next.Stamp.ParticipantGeneration != previous.Binding.Current.Stamp.ParticipantGeneration ||
                    !next.IsCurrent || !Desired(desired))
                {
                    return false;
                }

                lock (gate)
                {
                    if (closed || !ReferenceEquals(active, previous) || !ReferenceEquals(latest, desired) || !next.IsCurrent)
                    {
                        return false;
                    }

                    old = previous.Binding.Replace(next);
                    next = null;
                }
                return true;
            }
            finally
            {
                var errors = new List<Exception>();
                try
                {
                    next?.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
                try
                {
                    old?.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
                if (errors.Count != 0)
                {
                    throw new AggregateException("Preview binding renewal cleanup failed.", errors);
                }
            }
        }
        private async Task Prepare(Selection selection)
        {
            IProviderBindingLease? binding = null;
            IPreparedColorPreview? owner = null;
            ScopedCompositeFramePresenter? scoped = null;
            BindingSlot? slot = null;
            CancellationTokenSource? token = null;
            Task? ownerCompletion = null;
            Task<PreviewOwnerTerminalResult>? terminal = null;
            bool committed = false, adopted = false, commitAttempted = false;
            var renewalGate = new object();
            bool preparationOpen = true;
            Exception? preparationFailure = null;
            try
            {
                if (!registry.TryAcquireBinding(selection.Snapshot, selection.Entry!.Descriptor.Identity, ExecutionDomain.Preview, out binding) || binding is null)
                {
                    return;
                }

                if (!ReferenceEquals(binding.Host, host) || !binding.IsCurrent || !Desired(selection))
                {
                    return;
                }

                token = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
                slot = new(binding);
                bool CurrentPreparation()
                {
                    lock (renewalGate)
                    {
                        if (!preparationOpen)
                        {
                            return adopted && slot!.Current.IsCurrent;
                        }

                        if (binding!.IsCurrent && Desired(selection))
                        {
                            return true;
                        }

                        Selection? nextSelection;
                        lock (gate)
                        {
                            nextSelection = !closed && !faulted ? latest : null;
                        }

                        if (nextSelection?.Entry is not { } nextEntry || selection.Entry is not { } original
                            || nextEntry.Generation != original.Generation || !ReferenceEquals(nextEntry.Participant, original.Participant)
                            || !Desired(nextSelection))
                        {
                            return false;
                        }

                        IProviderBindingLease? next = null;
                        try
                        {
                            if (!registry.TryAcquireBinding(nextSelection.Snapshot, nextEntry.Descriptor.Identity, ExecutionDomain.Preview, out next)
                                || next is null || !ReferenceEquals(next.Host, host) || next.Stamp.HostGeneration != hostGeneration
                                || next.Stamp.ParticipantGeneration != binding.Stamp.ParticipantGeneration || !next.IsCurrent || !Desired(nextSelection))
                            {
                                return false;
                            }

                            var previous = slot!.Replace(next);
                            binding = next;
                            next = null;
                            selection = nextSelection;
                            previous.Dispose();
                            return binding.IsCurrent && Desired(selection);
                        }
                        finally { next?.Dispose(); }
                    }
                }
                slot.SetPreparationCurrent(CurrentPreparation);
                scoped = new(presenter, registrar, token.Token, beforeFirstPlayer, slot.IsCurrent);
                var participant = (IColorManagedPreview)binding.Provider;
                if (!CurrentPreparation())
                {
                    return;
                }

                lock (gate)
                {
                    terminated = selection.Entry; // 実際に行った一回の Prepare の試行を記録する。
                }

                if (PreviewStartupTrace.Enabled)
                {
                    PreviewStartupTrace.Record("prepare-begin", hostGeneration, binding.Stamp.ParticipantGeneration);
                }

                var accepted = participant.TryPrepare(host, new(hostGeneration, binding.Stamp.ParticipantGeneration, scoped, refresh, token.Token), out owner, out var reason);
                if (PreviewStartupTrace.Enabled)
                {
                    PreviewStartupTrace.Record("prepare-result", hostGeneration, binding.Stamp.ParticipantGeneration, $"accepted={accepted};reason={reason}");
                }

                lock (gate)
                {
                    startupReason = reason;
                }

                if (owner is null)
                {
                    return;
                }

                ownerCompletion = owner.Completion ?? throw new InvalidOperationException("Preview owner has no completion.");
                terminal = owner.TerminalCompletion ?? throw new InvalidOperationException("Preview owner has no terminal completion.");
                if (terminal.IsCompleted)
                {
                    terminal = null;
                    return;
                }
                if (ownerCompletion.IsCompleted || !accepted || !CurrentPreparation())
                {
                    return;
                }

                var service = owner.Settings ?? throw new InvalidOperationException("Preview owner has no settings.");
                if (terminal.IsCompleted)
                {
                    terminal = null;
                    return;
                }
                if (!CurrentPreparation())
                {
                    return;
                }

                commitAttempted = true;
                Volatile.Write(ref displayReserved, 1);
                if (PreviewStartupTrace.Enabled)
                {
                    PreviewStartupTrace.Record("commit-begin", hostGeneration, binding.Stamp.ParticipantGeneration);
                }

                var commitAccepted = owner.Commit(out var commitReason);
                if (PreviewStartupTrace.Enabled)
                {
                    PreviewStartupTrace.Record("commit-result", hostGeneration, binding.Stamp.ParticipantGeneration, $"accepted={commitAccepted};reason={commitReason}");
                }

                if (!commitAccepted)
                {
                    return;
                }

                committed = true;
                if (ownerCompletion.IsCompleted || !CurrentPreparation())
                {
                    return;
                }

                lock (renewalGate)
                {
                    preparationOpen = false;
                    slot.SetPreparationCurrent(null);
                    lock (gate)
                    {
                        if (closed || !ReferenceEquals(latest, selection) || !binding.IsCurrent || !settings.Bind(hostGeneration, binding.Stamp.ParticipantGeneration, service))
                        {
                            return;
                        }

                        active = new(selection, slot, owner, service, token, scoped, ownerCompletion, terminal);
                        adopted = true;
                    }
                }
                _ = Observe(active!);
            }
            catch (Exception error) { preparationFailure = error; }
            finally
            {
                if (!adopted)
                {
                    lock (renewalGate)
                    {
                        preparationOpen = false;
                        slot?.SetPreparationCurrent(null);
                    }
                    // プロパティーの取得中にタスクを完了させ、その直後に例外を投げる場合がある。
                    // この所有期間の Commit、Abort、Revoke より後に得られた結果だけを使う。
                    if (!commitAttempted && terminal?.IsCompleted == true)
                    {
                        terminal = null;
                    }

                    await EndResources(binding, owner, token, scoped, committed, ownerCompletion, terminal, preparationFailure).ConfigureAwait(false);
                    if (commitAttempted)
                    {
                        Volatile.Write(ref displayReserved, 0);
                    }
                }
            }
        }
        private async Task Observe(Active observed)
        {
            try
            {
                await observed.Completion.ConfigureAwait(false);
            }
            catch { /* End が、終了結果がこの操作のものかを照合する。 */ }
            lock (gate)
            {
                if (!ReferenceEquals(active, observed))
                {
                    return;
                }

                settings.Unbind(hostGeneration, observed.Binding.Current.Stamp.ParticipantGeneration, observed.Settings);
                terminated = observed.Selection.Entry;
                StartWorker();
            }
        }
        private async Task End(Active previous)
        {
            await EndResources(previous.Binding.Current, previous.Owner, previous.Stopping, previous.Presenter,
                true, previous.Completion, previous.Terminal, null).ConfigureAwait(false);
            Volatile.Write(ref displayReserved, 0);
        }
        private async Task EndResources(IProviderBindingLease? binding, IPreparedColorPreview? owner, CancellationTokenSource? token,
            ScopedCompositeFramePresenter? scoped, bool committed, Task? knownCompletion, Task<PreviewOwnerTerminalResult>? terminal, Exception? primary)
        {
            var errors = new List<Exception>();
            if (primary is not null)
            {
                errors.Add(primary);
            }

            try
            {
                token?.Cancel();
            }
            catch (Exception error) { errors.Add(error); }
            try
            {
                if (owner is not null)
                {
                    if (committed)
                    {
                        owner.Revoke();
                    }
                    else
                    {
                        owner.Abort();
                    }
                }
            }
            catch (Exception error) { errors.Add(error); }
            if (scoped is not null)
            {
                try
                {
                    await scoped.Completion.ConfigureAwait(false);
                }
                catch (Exception error) { errors.Add(error); }
            }

            bool proved = owner is null;
            if (owner is not null)
            {
                try
                {
                    await (knownCompletion ?? owner.Completion).ConfigureAwait(false);
                    proved = true;
                }
                catch (Exception error)
                {
                    errors.Add(error);
                    if (terminal is not null && binding is not null)
                    {
                        try
                        {
                            var result = await terminal.ConfigureAwait(false);
                            proved = result is not null && result.HostGeneration == hostGeneration && result.OwnerGeneration == binding.Stamp.ParticipantGeneration && result.Outcome == PreviewOwnerTerminalOutcome.Isolated;
                        }
                        catch (Exception terminalFailure) { errors.Add(terminalFailure); }
                    }
                }
            }
            if (!proved || scoped?.Completion.IsCompletedSuccessfully == false)
            {
                lock (gate)
                {
                    unconfirmed.Add(new object?[] { binding, owner, token, scoped });
                }

                lock (retentionGate)
                {
                    retained.Add(this);
                }

                throw new AggregateException("Preview owner closure is unconfirmed.", errors);
            }
            try
            {
                scoped?.Dispose();
            }
            catch (Exception error) { errors.Add(error); }
            try
            {
                token?.Dispose();
            }
            catch (Exception error) { errors.Add(error); }
            try
            {
                binding?.Dispose();
            }
            catch (Exception error) { errors.Add(error); }
            // 隔離を伴う終了を確認できた場合は差し替えを許可する。Stop では失敗を引き続き報告する。
            lock (gate)
            {
                failures.AddRange(errors);
            }
        }
    }
}
