using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
namespace YMM4ColorManagementPlugin.PluginApi.Registration
{
    /// <summary>プロセス内のレジストリが、すべての役割とホストの登録を一元管理します。
    /// 外部の getter と観測コールバックは、レジストリのゲートの外で実行します。</summary>
    internal sealed partial class ParticipantRegistry
    {
        public static ParticipantRegistry Process { get; } = new();
        internal ParticipantRegistry()
        {
        }
        private readonly object gate = new();
        private readonly Dictionary<ParticipantIdentity, Entry> entries = [];
        private readonly List<SerializedSubscription<ParticipantSnapshot>> observers = [];
        private long snapshotGeneration;
        private long participantGeneration;
        private bool closing;

        public IRegistration Register(IParticipant participant, ParticipantIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(participant);
            ArgumentNullException.ThrowIfNull(identity);
            PluginApiContract.RequireCompatibleAssembly(participant.GetType());
            var descriptor = participant.Descriptor ?? throw new ArgumentException("participant-descriptor-required");
            if (descriptor.Identity != identity)
            {
                throw new ArgumentException("participant-identity-mismatch");
            }

            if (descriptor.CanonicalContractId != PluginApiContract.CanonicalContractId)
            {
                throw new NotSupportedException("participant-contract-incompatible");
            }

            var rgbCapabilities = participant is IRgbFrameCapability rgb
                ? rgb.RgbFrameCapabilities ?? throw new ArgumentException("rgb-capability-missing") : null;
            Entry entry;
            ParticipantSnapshot? snapshot = null;
            SerializedSubscription<ParticipantSnapshot>[] listeners = [];
            lock (gate)
            {
                if (closing)
                {
                    throw new InvalidOperationException("registry-admission-closed");
                }

                if (entries.TryGetValue(identity, out entry!))
                {
                    if (!ReferenceEquals(entry.Participant, participant) || !Equivalent(entry.Descriptor, descriptor) || !Equals(entry.RgbCapabilities, rgbCapabilities))
                    {
                        throw new InvalidOperationException("participant-identity-duplicate");
                    }

                    entry.Owners = checked(entry.Owners + 1);
                }
                else
                {
                    entry = new(participant, descriptor, checked(++participantGeneration), rgbCapabilities);
                    entries.Add(identity, entry);
                    snapshotGeneration = checked(snapshotGeneration + 1);
                    snapshot = SnapshotLocked();
                    listeners = observers.ToArray();
                }
            }
            if (snapshot is not null)
            {
                Publish(listeners, snapshot);
            }

            return new Registration(this, entry);
        }
        /// <summary>ある時点のレジストリだけを使って、対応機能を確認します。
        /// 戻り値から実行やネイティブ読取り、従来の配信を行う権限は得られません。</summary>
        public bool TryNegotiateRgbFrame(ParticipantSnapshot snapshot, ParticipantIdentity identity,
            RgbFrameRequest request, out RgbFrameCapabilities? capabilities, out string reason)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ArgumentNullException.ThrowIfNull(identity);
            ArgumentNullException.ThrowIfNull(request);
            capabilities = null;
            reason = "rgb-registration-stale";
            lock (gate)
            {
                if (closing || !ReferenceEquals(snapshot.Owner, this) || snapshot.Generation != snapshotGeneration ||
                    !entries.TryGetValue(identity, out var entry))
                {
                    return false;
                }

                reason = "rgb-participant-capability-unavailable";
                if (entry.RgbCapabilities is not { } value || !value.Supports(request))
                {
                    return false;
                }

                capabilities = value;
                reason = "rgb-capability-negotiated";
                return true;
            }
        }
        private static bool Equivalent(ParticipantDescriptor left, ParticipantDescriptor right) =>
            left.Identity == right.Identity &&
            left.CanonicalContractId == right.CanonicalContractId && left.ImplementationVersion == right.ImplementationVersion;
        public ParticipantSnapshot CaptureSnapshot()
        {
            lock (gate)
            {
                return SnapshotLocked();
            }
        }
        public bool IsCurrent(ParticipantSnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            lock (gate)
            {
                return !closing && ReferenceEquals(snapshot.Owner, this) && snapshot.Generation == snapshotGeneration;
            }
        }
        public IDisposable Subscribe(Action<ParticipantSnapshot> observer)
        {
            ArgumentNullException.ThrowIfNull(observer);
            var subscription = new SerializedSubscription<ParticipantSnapshot>(observer, RemoveObserver);
            ParticipantSnapshot snapshot;
            lock (gate)
            {
                if (closing)
                {
                    throw new InvalidOperationException("registry-admission-closed");
                }

                observers.Add(subscription);
                snapshot = SnapshotLocked();
            }
            subscription.Publish(snapshot, snapshot.Generation);
            return subscription;
        }
        public void CloseAdmission()
        {
            ParticipantSnapshot snapshot;
            SerializedSubscription<ParticipantSnapshot>[] listeners;
            lock (gate)
            {
                if (closing)
                {
                    return;
                }

                closing = true;
                snapshotGeneration = checked(snapshotGeneration + 1);
                effectAvailability = EffectHostAvailability.Faulted;
                snapshot = SnapshotLocked();
                listeners = observers.ToArray();
            }
            Publish(listeners, snapshot);
        }
        private void RemoveObserver(SerializedSubscription<ParticipantSnapshot> observer)
        {
            lock (gate)
            {
                observers.Remove(observer);
            }
        }
        private ParticipantSnapshot SnapshotLocked() => new(this, entries.Values.OrderBy(entry => entry.Descriptor.Identity.Role)
            .ThenBy(entry => entry.Descriptor.Identity.Id, StringComparer.Ordinal)
            .Select(entry => new RegisteredParticipant(entry.Participant, entry.Descriptor, entry.Generation, entry.RgbCapabilities)).ToArray(),
            snapshotGeneration, host, hostDescriptor, hostGeneration);
        private static void Publish(SerializedSubscription<ParticipantSnapshot>[] listeners, ParticipantSnapshot snapshot)
        {
            foreach (var listener in listeners)
            {
                listener.Publish(snapshot, snapshot.Generation);
            }
        }
        private bool IsCurrent(Entry entry) => !closing && entries.TryGetValue(entry.Descriptor.Identity, out var current) && ReferenceEquals(entry, current);
        private void Release(Entry entry)
        {
            ParticipantSnapshot? snapshot = null;
            SerializedSubscription<ParticipantSnapshot>[] listeners = [];
            TransformActivation? cleanup;
            lock (gate)
            {
                if (!entries.TryGetValue(entry.Descriptor.Identity, out var current) || !ReferenceEquals(entry, current))
                {
                    return;
                }

                if (--entry.Owners != 0)
                {
                    return;
                }

                entries.Remove(entry.Descriptor.Identity);
                snapshotGeneration = checked(snapshotGeneration + 1);
                cleanup = RetireTransformLocked(entry);
                snapshot = SnapshotLocked();
                listeners = observers.ToArray();
            }
            Publish(listeners, snapshot);
            if (cleanup is not null)
            {
                Deactivate(cleanup);
            }
        }
        private sealed class Entry(IParticipant participant, ParticipantDescriptor descriptor, long generation, RgbFrameCapabilities? rgbCapabilities)
        {
            internal RgbFrameCapabilities? RgbCapabilities { get; } = rgbCapabilities;
            internal IParticipant Participant { get; } = participant;
            internal ParticipantDescriptor Descriptor { get; } = descriptor;
            internal long Generation { get; } = generation;
            internal int Owners = 1;
            internal bool Acquiring;
            internal long BackendGeneration;
            internal int Borrows;
            internal TransformActivation? Transform;
            internal readonly HashSet<ExecutionDomain> FaultedDomains = [];
        }
        private sealed class Registration(ParticipantRegistry registry, Entry entry) : IRegistration
        {
            private ParticipantRegistry? owner = registry;
            public ParticipantIdentity Identity => entry.Descriptor.Identity;
            public long Generation => entry.Generation;
            public bool IsCurrent
            {
                get
                {
                    var current = Volatile.Read(ref owner);
                    if (current is null)
                    {
                        return false;
                    }

                    lock (current.gate)
                    {
                        return current.IsCurrent(entry);
                    }
                }
            }
            public void Dispose() => Interlocked.Exchange(ref owner, null)?.Release(entry);
        }
    }
}
