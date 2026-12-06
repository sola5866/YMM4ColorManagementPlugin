using YMM4ColorManagementPlugin.PluginApi.Effects;
namespace YMM4ColorManagementPlugin.PluginApi.Bindings.Effects
{
    /// <summary>処理器のセッションと接続解除を引き取るチケットです。セッション破棄が失敗しても接続解除を試みます。</summary>
    internal sealed class ManagedEffectProcessorTicket : IDisposable
    {
        private readonly object gate = new();
        private IManagedEffectProcessorSession? session;
        private Action? release;
        private bool disposed;
        private readonly Func<bool> current;
        internal ManagedEffectProcessorTicket(EffectHostAvailability availability, ManagedEffectProcessorMode mode,
            string reason, EffectSafetyBasis safety, long hostGeneration, long operationGeneration,
            IManagedEffectProcessorSession? session, Action? release, Func<bool> current)
        {
            Availability = availability;
            Mode = mode;
            DiagnosticReason = reason;
            SafetyBasis = safety;
            HostGeneration = hostGeneration;
            OperationGeneration = operationGeneration;
            this.session = session;
            this.release = release;
            this.current = current;
        }
        public EffectHostAvailability Availability
        {
            get;
        }
        public ManagedEffectProcessorMode Mode
        {
            get;
        }
        public string DiagnosticReason
        {
            get;
        }
        public EffectSafetyBasis SafetyBasis
        {
            get;
        }
        public long HostGeneration
        {
            get;
        }
        public long OperationGeneration
        {
            get;
        }
        public IManagedEffectProcessorSession? Session
        {
            get
            {
                lock (gate)
                {
                    return disposed ? null : session;
                }
            }
        }
        public bool IsCurrent
        {
            get
            {
                lock (gate)
                {
                    return !disposed && current();
                }
            }
        }
        public void Dispose()
        {
            IManagedEffectProcessorSession? owned;
            Action? cleanup;
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                owned = session;
                cleanup = release;
                session = null;
                release = null;
            }
            var failures = new List<Exception>();
            try
            {
                owned?.Dispose();
            }
            catch (Exception error) { failures.Add(error); }
            try
            {
                cleanup?.Invoke();
            }
            catch (Exception error) { failures.Add(error); }
            if (failures.Count == 1)
            {
                throw failures[0];
            }

            if (failures.Count > 1)
            {
                throw new AggregateException("effect-ticket-cleanup-fault", failures);
            }
        }
    }
}
