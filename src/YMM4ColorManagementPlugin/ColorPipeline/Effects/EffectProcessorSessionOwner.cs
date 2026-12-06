using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Effects
{
    /// <summary>一つの中核世代で処理器の受け入れと、新規処理器を生成するファクトリーの安全性を管理します。
    /// ネイティブのエフェクトとファクトリーの識別は中核、単体経路と登録は SDK が担当します。
    /// セッションの破棄だけではネイティブ処理や GPU 処理の完了を確認できません。</summary>
    internal sealed class EffectProcessorSessionOwner : IManagedEffectHost, IDisposable
    {
        private readonly object gate = new();
        private readonly long hostGeneration;
        private readonly HashSet<Session> sessions = [];
        private long operationGeneration;
        private bool closed;
        internal EffectProcessorSessionOwner(long hostGeneration)
        {
            if (hostGeneration <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(hostGeneration));
            }

            this.hostGeneration = hostGeneration;
        }

        public bool SupportsColorFrameEffects => true;
        public IManagedEffectProcessorSession OpenProcessorSession(ManagedEffectProcessorOpenRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            _ = RequireIdentity(request.EffectIdentity);
            _ = RequireIdentity(request.ProcessorIdentity);
            _ = RequireIdentity(request.FactoryScopeIdentity);
            ArgumentNullException.ThrowIfNull(request.EffectDescriptor);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                var next = checked(operationGeneration + 1);
                if (request.RequiresColorFrameAccess && !request.ProcessorSupportsManagedTransaction)
                {
                    throw new NotSupportedException("color-frame-effect-managed-session-required");
                }

                var managed = request.ProcessorSupportsManagedTransaction;
                var session = new Session(this, managed ? ManagedEffectProcessorMode.ManagedContext : ManagedEffectProcessorMode.StandardInheritedRgb,
                    managed ? EffectSafetyBasis.None : EffectSafetyBasis.InheritedInputRgb, next,
                    managed ? "managed-context-v1" : "legacy-bt709-srgb-boundary-v1");
                sessions.Add(session);
                operationGeneration = next;
                return session;
            }
        }
        private HostObjectId RequireIdentity(HostObjectId? value)
        {
            if (value is not { } id)
            {
                throw new ArgumentException("Host-issued processor identities are required.");
            }

            ValidateIdentity(id);
            return id;
        }
        private void ValidateIdentity(HostObjectId id)
        {
            if (!id.IsValid || id.HostGeneration != hostGeneration)
            {
                throw new ArgumentException("Processor identity belongs to another Host generation.");
            }
        }
        internal int SessionCount
        {
            get
            {
                lock (gate)
                {
                    return sessions.Count;
                }
            }
        }
        public void Dispose()
        {
            lock (gate)
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                foreach (var session in sessions)
                {
                    session.closed = true;
                }

                sessions.Clear();
            }
        }
        private sealed class Session(EffectProcessorSessionOwner owner, ManagedEffectProcessorMode mode, EffectSafetyBasis safety, long generation, string reason)
            : IManagedEffectProcessorSession
        {
            internal bool closed;
            public ManagedEffectProcessorMode Mode { get; } = mode;
            public EffectSafetyBasis SafetyBasis { get; } = safety;
            public long OperationGeneration { get; } = generation;
            public string DiagnosticReason { get; } = reason;
            public void Dispose()
            {
                lock (owner.gate)
                {
                    if (closed)
                    {
                        return;
                    }

                    closed = true;
                    owner.sessions.Remove(this);
                }
            }
        }
    }
}
