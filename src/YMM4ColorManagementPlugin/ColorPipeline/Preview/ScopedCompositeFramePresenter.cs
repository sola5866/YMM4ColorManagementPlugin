using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Preview;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Preview
{
    /// <summary>新しい取得とルート登録の権限を閉じます。既存の GPU チケットはそれぞれの完了経路をたどります。
    /// Completion は CPU コールバックと登録の後片付け結果を報告します。</summary>
    internal sealed class ScopedCompositeFramePresenter : ICompositeFramePresenter, ICompositeFrameRootRegistrar, IPreviewOwnerStartup, IPreviewNativeDrawAdmission, IDisposable
    {
        private static readonly object retentionGate = new();
        private static readonly HashSet<ScopedCompositeFramePresenter> retained = [];
        private readonly object gate = new();
        private readonly ICompositeFramePresenter presenter;
        private readonly ICompositeFrameRootRegistrar registrar;
        private readonly Func<bool> beforeFirstPlayer;
        private readonly Func<bool> bindingCurrent;
        private readonly HashSet<Registration> roots = [];
        private readonly List<Exception> failures = [];
        private readonly List<object> failedResources = [];
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenRegistration cancellation;
        private int acquisitions;
        private bool closed;
        internal Task Completion => completion.Task;
        internal ScopedCompositeFramePresenter(ICompositeFramePresenter presenter, ICompositeFrameRootRegistrar registrar, CancellationToken stopping, Func<bool>? beforeFirstPlayer = null, Func<bool>? bindingCurrent = null)
        {
            this.presenter = presenter ?? throw new ArgumentNullException(nameof(presenter));
            this.registrar = registrar ?? throw new ArgumentNullException(nameof(registrar));
            this.beforeFirstPlayer = beforeFirstPlayer ?? (() => false);
            this.bindingCurrent = bindingCurrent ?? (() => true);
            cancellation = stopping.Register(Stop);
        }
        private bool Enter()
        {
            if (!bindingCurrent())
            {
                return false;
            }

            lock (gate)
            {
                if (closed)
                {
                    return false;
                }

                acquisitions++;
                return true;
            }
        }
        private void Exit()
        {
            lock (gate)
            {
                acquisitions--;
                if (!closed || acquisitions != 0)
                {
                    return;
                }

                if (failures.Count == 0)
                {
                    completion.TrySetResult();
                }
                else
                {
                    completion.TrySetException(new AggregateException("Preview acquisition cleanup failed.", failures));
                }
            }
        }
        private void Failure(object resource, Exception error)
        {
            lock (gate)
            {
                failedResources.Add(resource);
                failures.Add(error);
            }
            lock (retentionGate)
            {
                retained.Add(this);
            }
        }
        bool IPreviewNativeDrawAdmission.IsNativeDrawCurrent
        {
            get
            {
                if (!bindingCurrent())
                {
                    return false;
                }

                lock (gate)
                {
                    return !closed;
                }
            }
        }
        IDisposable? IPreviewNativeDrawAdmission.TryEnterNativeDraw() => Enter() ? new NativeDrawAdmission(this) : null;
        private sealed class NativeDrawAdmission(ScopedCompositeFramePresenter owner) : IDisposable
        {
            private ScopedCompositeFramePresenter? held = owner;
            public void Dispose() => Interlocked.Exchange(ref held, null)?.Exit();
        }
        public bool CanStartBeforeFirstPlayer
        {
            get
            {
                if (!Enter())
                {
                    return false;
                }

                try
                {
                    return beforeFirstPlayer();
                }
                finally { Exit(); }
            }
        }
        public CompositeFrameStatus TryGetCurrentFrame(HostObjectId source, out CompositeFrameInfo? frame)
        {
            if (!Enter())
            {
                frame = null;
                return CompositeFrameStatus.ProviderStopped;
            }
            try
            {
                return presenter.TryGetCurrentFrame(source, out frame);
            }
            finally { Exit(); }
        }
        public CompositeFrameStatus TryUseCurrentFrame(HostObjectId source, FrameStamp frame, ExecutionContextStamp context, Action<ICompositeFrameReadScope> consumer, out ICompositeFrameSubmission? submission)
        {
            if (!Enter())
            {
                submission = null;
                return CompositeFrameStatus.ProviderStopped;
            }
            try
            {
                return presenter.TryUseCurrentFrame(source, frame, context, consumer, out submission);
            }
            finally { Exit(); }
        }
        public CompositeFrameStatus TryRegisterRoot(HostObjectId source, Func<bool> requestDraw, out ICompositeFrameRootRegistration? registration)
        {
            ArgumentNullException.ThrowIfNull(requestDraw);
            registration = null;
            if (!Enter())
            {
                return CompositeFrameStatus.ProviderStopped;
            }

            ICompositeFrameRootRegistration? native = null;
            Exception? primary = null;
            try
            {
                var result = registrar.TryRegisterRoot(source, () => { if (!Enter()) { return false; } try { return requestDraw(); } finally { Exit(); } }, out native);
                if (result != CompositeFrameStatus.Success || native is null)
                {
                    return result == CompositeFrameStatus.Success ? CompositeFrameStatus.Unavailable : result;
                }

                lock (gate)
                {
                    if (!closed)
                    {
                        var owned = new Registration(this, native);
                        roots.Add(owned);
                        registration = owned;
                        native = null;
                        return result;
                    }
                }
                return CompositeFrameStatus.ProviderStopped;
            }
            catch (Exception error) { primary = error; Failure(registrar, error); throw; }
            finally
            {
                try
                {
                    if (native is not null)
                    {
                        Release(native);
                    }
                }
                catch (Exception cleanup) { if (primary is not null) { throw new AggregateException(primary, cleanup); } throw; }
                finally { Exit(); }
            }
        }
        private void Release(ICompositeFrameRootRegistration resource)
        {
            try
            {
                resource.Dispose();
            }
            catch (Exception error) { Failure(resource, error); throw; }
        }
        private sealed class Registration(ScopedCompositeFramePresenter owner, ICompositeFrameRootRegistration inner) : ICompositeFrameRootRegistration
        {
            private int disposed;
            public CompositeFrameStatus PumpBeforeDraw(ExecutionContextStamp context)
            {
                if (Volatile.Read(ref disposed) != 0 || !owner.Enter())
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                try
                {
                    return inner.PumpBeforeDraw(context);
                }
                finally { owner.Exit(); }
            }
            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                {
                    return;
                }

                lock (owner.gate)
                {
                    owner.roots.Remove(this);
                    owner.acquisitions++;
                }
                try
                {
                    owner.Release(inner);
                }
                finally { owner.Exit(); }
            }
        }
        private void Stop()
        {
            Registration[] registrations;
            lock (gate)
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                acquisitions++;
                registrations = roots.ToArray();
                roots.Clear();
            }
            var errors = new List<Exception>();
            try
            {
                foreach (var root in registrations)
                {
                    try
                    {
                        root.Dispose();
                    }
                    catch (Exception error) { errors.Add(error); }
                }
            }
            finally { Exit(); }
            if (errors.Count != 0)
            {
                throw new AggregateException(errors);
            }
        }
        public void Dispose()
        {
            cancellation.Unregister();
            Stop();
        }
    }
}
