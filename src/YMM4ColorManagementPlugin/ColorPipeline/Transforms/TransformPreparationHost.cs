using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Registration;
using YMM4ColorManagementPlugin.ColorPipeline.Transforms.Planning;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Transforms
{
    // SDK の登録表に対する、状態を持たない変換準備の窓口。
    // 登録表がプロバイダーの有効化・失効と準備の有効期間を管理し、ネイティブの実行は中核が別途渡す。
    internal sealed class TransformPreparationHost : ITransformHost
    {
        private readonly ParticipantRegistry registry;
        internal TransformPreparationHost(ParticipantRegistry registry) => this.registry = registry ?? throw new ArgumentNullException(nameof(registry));
        public bool TryPrepare(PreparedTransformRequest request, CancellationToken cancellation,
            out IPreparedTransform? transform, out string reason)
        {
            ArgumentNullException.ThrowIfNull(request);
            cancellation.ThrowIfCancellationRequested();
            transform = null;
            var snapshot = registry.CaptureSnapshot();
            var providerId = request.Selection is null ? ColorTransformBackendResolver.AnalyticProviderId : ColorTransformBackendResolver.OpenColorIOProviderId;
            var candidates = snapshot.Participants.Where(value => value.Descriptor.Identity.Role == PluginRole.Transform
                && value.Participant is ITransformParticipant participant && participant.Provider.Descriptor.ProviderId == providerId).Take(2).ToArray();
            cancellation.ThrowIfCancellationRequested();
            if (candidates.Length != 1)
            {
                reason = candidates.Length == 0 ? "prepared-participant-unavailable" : "prepared-participant-ambiguous";
                return false;
            }
            if (!registry.TryAcquireBinding(snapshot, candidates[0].Descriptor.Identity, request.ExecutionDomain, out var acquired))
            {
                cancellation.ThrowIfCancellationRequested();
                reason = "prepared-binding-unavailable";
                return false;
            }
            IProviderBindingLease? binding = acquired;
            IPreparedTransform? candidate = null;
            Exception? original = null;
            try
            {
                if (binding is not ITransformProviderBindingLease typed)
                {
                    reason = "prepared-binding-role-mismatch";
                    return false;
                }
                var selected = typed.TransformDescriptor.ProviderId == providerId;
                cancellation.ThrowIfCancellationRequested();
                if (!selected)
                {
                    reason = "prepared-provider-changed";
                    return false;
                }
                var result = PreparedTransformBinding.Prepare(typed, request, cancellation);
                candidate = result.Transform;
                if (result.Code != ColorTransformBackendResultCode.Supported)
                {
                    reason = result.DiagnosticId;
                    return false;
                }
                cancellation.ThrowIfCancellationRequested();
                if (candidate is null || !registry.IsCurrent(snapshot) || !binding.IsCurrent)
                {
                    reason = "prepared-binding-stale";
                    return false;
                }
                binding.Dispose();
                binding = null;
                cancellation.ThrowIfCancellationRequested();
                if (!registry.IsCurrent(snapshot))
                {
                    reason = "prepared-binding-stale";
                    return false;
                }
                transform = candidate;
                candidate = null;
                reason = "";
                return true;
            }
            catch (Exception failure) { original = failure; throw; }
            finally
            {
                var failures = new List<Exception>();
                try
                {
                    candidate?.Dispose();
                }
                catch (Exception failure) { failures.Add(failure); }
                try
                {
                    binding?.Dispose();
                }
                catch (Exception failure) { failures.Add(failure); }
                if (failures.Count != 0)
                {
                    if (original is not null)
                    {
                        failures.Insert(0, original);
                    }

                    var failure = new AggregateException("Transform admission cleanup failed.", failures);
                    if (original is OperationCanceledException cancelled && cancelled.CancellationToken == cancellation)
                    {
                        throw new OperationCanceledException("Transform admission cancelled; cleanup failed.", failure, cancellation);
                    }

                    throw failure;
                }
            }
        }
    }
}
