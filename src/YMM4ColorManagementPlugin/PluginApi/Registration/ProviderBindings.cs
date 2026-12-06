using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
namespace YMM4ColorManagementPlugin.PluginApi.Registration
{
    internal sealed partial class ParticipantRegistry
    {
        private readonly Dictionary<ITransformProvider, TransformActivation> transformOwners = new(ReferenceEqualityComparer.Instance);
        private long backendGeneration;

        public bool TryAcquireBinding(ParticipantSnapshot snapshot, ParticipantIdentity identity,
            ExecutionDomain domain, out IProviderBindingLease? binding)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ArgumentNullException.ThrowIfNull(identity);
            binding = null;
            if (!Enum.IsDefined(domain))
            {
                return false;
            }

            Entry entry;
            HostRegistration hostOwner;
            const int revision = 1;
            lock (gate)
            {
                if (!SnapshotCurrentLocked(snapshot) || activeHost is null || activeHost.IsDisposed ||
                    !hostDescriptor!.Roles.Contains(identity.Role) || !entries.TryGetValue(identity, out entry!) ||
                    entry.Acquiring || entry.FaultedDomains.Contains(domain) ||
                    identity.Role == PluginRole.Effect && effectAvailability != EffectHostAvailability.Active)
                {
                    return false;
                }

                hostOwner = activeHost;
                if (identity.Role != PluginRole.Transform)
                {
                    binding = CreateBindingLocked(entry, hostOwner, snapshot.Generation, domain, revision);
                    return true;
                }
                entry.Acquiring = true;
            }
            TransformActivation? activation = null;
            var attemptedActivation = false;
            try
            {
                if (entry.Participant is not ITransformParticipant participant)
                {
                    return false;
                }

                var provider = participant.Provider;
                if (provider is null)
                {
                    return false;
                }

                var descriptor = provider.Descriptor;
                if (descriptor is null)
                {
                    return false;
                }

                lock (gate)
                {
                    if (!SnapshotCurrentLocked(snapshot) || !ReferenceEquals(activeHost, hostOwner) || hostOwner.IsDisposed)
                    {
                        return false;
                    }

                    if (transformOwners.TryGetValue(provider, out activation))
                    {
                        if (!activation.Active || activation.Activating || activation.Closing || activation.Faulted || !SameDescriptor(activation.Descriptor, descriptor))
                        {
                            return false;
                        }

                        if (activation.Members != 0 && activation.FaultedDomains.Contains(domain))
                        {
                            return false;
                        }
                    }
                    else
                    {
                        if (transformOwners.Values.Any(owner => owner.Descriptor.ProviderId == descriptor.ProviderId &&
                            (owner.Members != 0 || owner.Activating) && !ReferenceEquals(owner.Provider, provider)))
                        {
                            return false;
                        }

                        activation = new(provider, descriptor)
                        {
                            Activating = true
                        };
                        transformOwners.Add(provider, activation);
                        attemptedActivation = true;
                    }
                }
                if (attemptedActivation)
                {
                    var activated = provider.TryActivate(out _);
                    lock (gate)
                    {
                        activation!.Activating = false;
                        activation.Active = activated;
                    }
                    if (!activated)
                    {
                        return false;
                    }
                }
                lock (gate)
                {
                    if (!SnapshotCurrentLocked(snapshot) || !ReferenceEquals(activeHost, hostOwner) || hostOwner.IsDisposed)
                    {
                        return false;
                    }

                    if (!activation!.Active || activation.Closing || activation.Faulted ||
                        activation.Members != 0 && activation.FaultedDomains.Contains(domain))
                    {
                        return false;
                    }

                    if (entry.Transform is null)
                    {
                        if (activation!.Members == 0)
                        {
                            activation.FaultedDomains.Clear();
                        }

                        entry.Transform = activation;
                        activation.Members++;
                    }
                    else if (!ReferenceEquals(entry.Transform, activation))
                    {
                        return false;
                    }

                    binding = CreateBindingLocked(entry, hostOwner, snapshot.Generation, domain, revision);
                    return true;
                }
            }
            finally
            {
                TransformActivation? cleanup = null;
                lock (gate)
                {
                    entry.Acquiring = false;
                    if (attemptedActivation && activation is not null && activation.Members == 0 && activation.Borrows == 0 && !activation.Closing)
                    {
                        activation.Activating = false;
                        activation.Closing = true;
                        cleanup = activation;
                    }
                }
                if (cleanup is not null)
                {
                    Deactivate(cleanup);
                }
            }
        }
        private static bool SameDescriptor(TransformProviderDescriptor left, TransformProviderDescriptor right) =>
            left.ProviderId == right.ProviderId && left.ProviderVersion == right.ProviderVersion &&
            left.SupportedOperations.SetEquals(right.SupportedOperations);
        private bool SnapshotCurrentLocked(ParticipantSnapshot snapshot) => !closing && ReferenceEquals(snapshot.Owner, this) && snapshot.Generation == snapshotGeneration;
        private IProviderBindingLease CreateBindingLocked(Entry entry, HostRegistration hostOwner, long observedSnapshot, ExecutionDomain domain, int revision)
        {
            if (entry.BackendGeneration == 0)
            {
                entry.BackendGeneration = checked(++backendGeneration);
            }

            entry.Borrows = checked(entry.Borrows + 1);
            hostOwner.Borrows = checked(hostOwner.Borrows + 1);
            if (entry.Transform is not null)
            {
                entry.Transform.Borrows = checked(entry.Transform.Borrows + 1);
            }

            var stamp = new BindingStamp(hostGeneration, observedSnapshot, entry.Generation, entry.BackendGeneration,
                entry.Transform?.Descriptor.ProviderId ?? entry.Descriptor.Identity.Id, revision);
            return ProviderBindingLease.Create(new(this, entry.Participant, hostOwner.Host, stamp, domain,
                entry.Transform?.Provider, entry.Transform?.Descriptor,
                () => BindingCurrent(entry, hostOwner, stamp, domain), () => ReleaseBinding(entry, hostOwner)));
        }
        private bool BindingCurrent(Entry entry, HostRegistration hostOwner, BindingStamp stamp, ExecutionDomain domain)
        {
            lock (gate)
            {
                return !hostOwner.IsDisposed && IsCurrent(entry) && ReferenceEquals(activeHost, hostOwner) &&
                hostGeneration == stamp.HostGeneration && snapshotGeneration == stamp.SnapshotGeneration &&
                entry.BackendGeneration == stamp.BackendGeneration && !entry.FaultedDomains.Contains(domain) &&
                (entry.Descriptor.Identity.Role != PluginRole.Effect || effectAvailability == EffectHostAvailability.Active) &&
                entry.Transform?.FaultedDomains.Contains(domain) != true;
            }
        }
        internal void ReportBindingFault(IProviderBindingLease binding)
        {
            if (binding is not ProviderBindingLease owned || !ReferenceEquals(owned.RegistryOwner, this))
            {
                return;
            }

            var stamp = binding.Stamp;
            var domain = binding.Domain;
            lock (gate)
            {
                var entry = entries.Values.FirstOrDefault(candidate => candidate.Generation == stamp.ParticipantGeneration && candidate.BackendGeneration == stamp.BackendGeneration);
                if (entry?.Transform is { } activation)
                {
                    activation.FaultedDomains.Add(domain);
                }
                else
                {
                    entry?.FaultedDomains.Add(domain);
                }
            }
        }
        // このローカルな所有権移転には sealed な SDK のトランザクションだけを使う。ロック中に参加側やネイティブのコールバックを実行しない。
        internal bool RunCurrentTransfer(IProviderBindingLease binding, CancellationToken cancellation, Func<bool> transfer)
        {
            if (binding is not ProviderBindingLease owned || !ReferenceEquals(owned.RegistryOwner, this))
            {
                return false;
            }

            var stamp = binding.Stamp;
            var domain = binding.Domain;
            lock (gate)
            {
                var entry = entries.Values.FirstOrDefault(value => value.Generation == stamp.ParticipantGeneration && value.BackendGeneration == stamp.BackendGeneration);
                if (entry is null || activeHost is null || cancellation.IsCancellationRequested ||
                    !BindingCurrent(entry, activeHost, stamp, domain))
                {
                    return false;
                }

                return transfer();
            }
        }
        private void ReleaseBinding(Entry entry, HostRegistration hostOwner)
        {
            TransformActivation? cleanup = null;
            lock (gate)
            {
                if (--entry.Borrows < 0 || --hostOwner.Borrows < 0)
                {
                    throw new InvalidOperationException("binding-reference-underflow");
                }

                hostOwner.TryCompleteClosure();
                if (entry.Transform is { } activation)
                {
                    if (--activation.Borrows < 0)
                    {
                        throw new InvalidOperationException("transform-reference-underflow");
                    }

                    if (activation.Members == 0 && activation.Borrows == 0 && !activation.Closing)
                    {
                        activation.Closing = true;
                        cleanup = activation;
                    }
                }
            }
            if (cleanup is not null)
            {
                Deactivate(cleanup);
            }
        }
        private TransformActivation? RetireTransformLocked(Entry entry)
        {
            if (entry.Transform is not { } activation)
            {
                return null;
            }

            if (--activation.Members < 0)
            {
                throw new InvalidOperationException("transform-membership-underflow");
            }

            if (activation.Members != 0 || activation.Borrows != 0 || activation.Closing)
            {
                return null;
            }

            activation.Closing = true;
            return activation;
        }
        private void Deactivate(TransformActivation activation)
        {
            try
            {
                activation.Provider.Deactivate();
                lock (gate)
                {
                    activation.Active = false;
                    transformOwners.Remove(activation.Provider);
                }
            }
            catch
            {
                lock (gate)
                {
                    activation.Active = false;
                    activation.Faulted = true;
                }
                // 供給側は後片付けの失敗を報告する前に、所有権を解放するか、所有権ごと引き渡す。
                throw;
            }
        }
        private sealed class TransformActivation(ITransformProvider provider, TransformProviderDescriptor descriptor)
        {
            internal readonly ITransformProvider Provider = provider;
            internal readonly TransformProviderDescriptor Descriptor = descriptor;
            internal bool Activating, Active, Closing, Faulted;
            internal int Members, Borrows;
            internal readonly HashSet<ExecutionDomain> FaultedDomains = [];
        }
    }
}
