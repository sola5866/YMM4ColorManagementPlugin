using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Bindings.Effects;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
namespace YMM4ColorManagementPlugin.PluginApi.Registration
{
    internal sealed partial class ParticipantRegistry
    {
        private EffectHostAvailability effectAvailability;
        private long standaloneProcessors;
        public EffectHostAvailability EffectAvailability
        {
            get
            {
                lock (gate)
                {
                    return effectAvailability;
                }
            }
        }
        public long StandaloneProcessorCount
        {
            get
            {
                lock (gate)
                {
                    return standaloneProcessors;
                }
            }
        }

        public ManagedEffectProcessorTicket OpenProcessor(ManagedEffectProcessorOpenRequest request) => OpenProcessor(request, false);
        public ManagedEffectProcessorTicket OpenWrappedProcessor(ManagedEffectProcessorOpenRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (request.ProcessorSupportsManagedTransaction)
            {
                throw new ArgumentException("wrapped-processor-must-be-ordinary");
            }

            return OpenProcessor(request, true);
        }
        private ManagedEffectProcessorTicket OpenProcessor(ManagedEffectProcessorOpenRequest request, bool wrapped)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(request.EffectDescriptor);
            HostRegistration owner;
            long observedGeneration;
            lock (gate)
            {
                observedGeneration = hostGeneration;
                // ホストが存在しない場合に限り、色フレームを要求しない処理器を単体の sRGB 想定で受け付ける。
                if (!closing && effectAvailability == EffectHostAvailability.Absent)
                {
                    if (request.RequiresColorFrameAccess || request.RgbRequest is not null)
                    {
                        return RejectedEffect(observedGeneration, "color-frame-effect-host-absent");
                    }

                    standaloneProcessors = checked(standaloneProcessors + 1);
                    return new(EffectHostAvailability.Absent, ManagedEffectProcessorMode.StandaloneAssumedSrgb, "host-absent",
                        EffectSafetyBasis.OpaqueYmm4CodeValues, observedGeneration, 0, null, ReleaseStandalone, () => false);
                }
                if (closing || effectAvailability != EffectHostAvailability.Active || activeHost is null || activeHost.IsDisposed)
                {
                    return RejectedEffect(observedGeneration, "effect-host-not-active");
                }

                owner = activeHost;
                if (!hostDescriptor!.Roles.Contains(PluginRole.Effect))
                {
                    return RejectedEffect(observedGeneration, "effect-host-role-unavailable");
                }

                if (request.EffectIdentity is not { IsValid: true } effect || effect.HostGeneration != observedGeneration ||
                    request.ProcessorIdentity is not { IsValid: true } processor || processor.HostGeneration != observedGeneration ||
                    request.FactoryScopeIdentity is { } factory && (!factory.IsValid || factory.HostGeneration != observedGeneration) ||
                    request.RgbRequest is { } rgbIdentity && rgbIdentity.Frame.Root.HostGeneration != observedGeneration)
                {
                    return RejectedEffect(observedGeneration, "effect-native-identity-unavailable");
                }

                owner.Borrows = checked(owner.Borrows + 1);
            }
            IManagedEffectProcessorSession? session = null;
            var transferred = false;
            try
            {
                var service = owner.Host.Effects;
                if (service is null)
                {
                    return RejectedEffect(observedGeneration, "effect-host-service-missing");
                }

                if (request.RequiresColorFrameAccess && !service.SupportsColorFrameEffects)
                {
                    return RejectedEffect(observedGeneration, "color-frame-effect-capability-unavailable");
                }

                if (request.RgbRequest is { } rgb && (wrapped || request.RgbCapabilities?.Supports(rgb) != true ||
                    service.RgbFrameCapabilities?.Supports(rgb) != true))
                {
                    return RejectedEffect(observedGeneration, "rgb-frame-effect-capability-unavailable");
                }

                if (!EffectCurrent(owner, observedGeneration))
                {
                    return RejectedEffect(observedGeneration, "effect-host-stale");
                }

                if (!wrapped && !request.ProcessorSupportsManagedTransaction)
                {
                    if (request.RequiresColorFrameAccess || request.RgbRequest is not null)
                    {
                        return RejectedEffect(observedGeneration, "color-frame-effect-capability-incompatible");
                    }

                    return new(EffectHostAvailability.Active, ManagedEffectProcessorMode.StandardInheritedRgb, "effect-capability-incompatible",
                        EffectSafetyBasis.InheritedInputRgb, observedGeneration, 0, null, null, () => false);
                }
                session = service.OpenProcessorSession(request) ?? throw new InvalidOperationException("effect-session-missing");
                var mode = session.Mode;
                var safety = session.SafetyBasis;
                var operation = session.OperationGeneration;
                var reason = session.DiagnosticReason;
                if (!Enum.IsDefined(mode) || !Enum.IsDefined(safety) || operation <= 0 || string.IsNullOrWhiteSpace(reason) ||
                    mode is ManagedEffectProcessorMode.StandaloneAssumedSrgb or ManagedEffectProcessorMode.Rejected ||
                    mode == ManagedEffectProcessorMode.ManagedContext && safety != EffectSafetyBasis.None ||
                    mode == ManagedEffectProcessorMode.StandardInheritedRgb && safety != EffectSafetyBasis.InheritedInputRgb ||
                    wrapped && mode != ManagedEffectProcessorMode.StandardInheritedRgb ||
                    (request.RequiresColorFrameAccess || request.RgbRequest is not null) && mode != ManagedEffectProcessorMode.ManagedContext ||
                    !EffectCurrent(owner, observedGeneration))
                {
                    return RejectedEffect(observedGeneration, "effect-session-invalid-or-stale");
                }

                var ticket = new ManagedEffectProcessorTicket(EffectHostAvailability.Active, mode, reason, safety,
                    observedGeneration, operation, session, () => ReleaseEffectBorrow(owner), () => EffectCurrent(owner, observedGeneration));
                transferred = true;
                session = null;
                return ticket;
            }
            catch (Exception error)
            {
                return RejectedEffect(observedGeneration, "effect-host-open-failed:" + error.GetType().Name, EffectHostAvailability.Faulted);
            }
            finally
            {
                if (!transferred)
                {
                    try
                    {
                        session?.Dispose();
                    }
                    finally { ReleaseEffectBorrow(owner); }
                }
            }
        }
        private ManagedEffectProcessorTicket RejectedEffect(long generation, string reason, EffectHostAvailability? availability = null) =>
            new(availability ?? EffectAvailability, ManagedEffectProcessorMode.Rejected, reason, EffectSafetyBasis.UnsafePartialActivation, generation, 0, null, null, () => false);
        private bool EffectCurrent(HostRegistration owner, long generation)
        {
            lock (gate)
            {
                return !closing && effectAvailability == EffectHostAvailability.Active && !owner.IsDisposed && ReferenceEquals(activeHost, owner) && hostGeneration == generation;
            }
        }
        private void ReleaseStandalone()
        {
            lock (gate)
            {
                if (--standaloneProcessors < 0)
                {
                    throw new InvalidOperationException("standalone-processor-reference-underflow");
                }
            }
        }
        private void ReleaseEffectBorrow(HostRegistration owner)
        {
            lock (gate)
            {
                if (--owner.Borrows < 0)
                {
                    throw new InvalidOperationException("effect-host-reference-underflow");
                }

                owner.TryCompleteClosure();
            }
        }
        public bool ReportEffectHostFault(IManagedEffectHost expected)
        {
            ArgumentNullException.ThrowIfNull(expected);
            IColorManagementHost? current;
            long generation;
            lock (gate)
            {
                current = host;
                generation = hostGeneration;
            }
            if (current?.Effects is not { } service || !ReferenceEquals(service, expected))
            {
                return false;
            }

            lock (gate)
            {
                if (!ReferenceEquals(host, current) || hostGeneration != generation || effectAvailability != EffectHostAvailability.Active)
                {
                    return false;
                }

                effectAvailability = EffectHostAvailability.Faulted;
                return true;
            }
        }
    }
}
