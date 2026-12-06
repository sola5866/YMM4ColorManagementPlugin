using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
namespace YMM4ColorManagementPlugin.PluginApi.Bindings
{
    /// <summary>準備時に、指定された紐付けの独立した保持参照を取得します。古い世代のコールバックは結果を公開できません。</summary>
    internal static class PreparedTransformBinding
    {
        public static PreparedTransformResult Prepare(ITransformProviderBindingLease binding,
            PreparedTransformRequest request, CancellationToken cancellation)
        {
            ArgumentNullException.ThrowIfNull(binding);
            ArgumentNullException.ThrowIfNull(request);
            cancellation.ThrowIfCancellationRequested();
            ITransformProviderBindingLease? held = null;
            IPreparedTransform? preparation = null;
            PreparedTransformResult? result = null;
            Exception? failure = null;
            try
            {
                if (!binding.IsCurrent || binding.Domain != request.ExecutionDomain)
                {
                    return PreparedTransformResult.Failure(ColorTransformBackendResultCode.Unavailable, "binding-not-current");
                }

                held = binding.Retain();
                if (ReferenceEquals(held, binding))
                {
                    held = null;
                    throw new InvalidOperationException("binding-retain-alias");
                }
                var provider = held.TransformProvider;
                var descriptor = held.TransformDescriptor;
                if (!descriptor.SupportedOperations.Contains(request.Operation))
                {
                    return PreparedTransformResult.Failure(ColorTransformBackendResultCode.Unsupported, "operation-unsupported");
                }

                result = provider.Prepare(request, cancellation) ?? throw new InvalidOperationException("preparation-result-missing");
                preparation = result.Transform;
                cancellation.ThrowIfCancellationRequested();
                if (result.Code != ColorTransformBackendResultCode.Supported)
                {
                    if (result.Code == ColorTransformBackendResultCode.Faulted)
                    {
                        Fault(held);
                    }

                    return result;
                }
                if (preparation is null)
                {
                    return PreparedTransformResult.Failure(ColorTransformBackendResultCode.Unavailable, "preparation-missing");
                }

                var providerId = preparation.ProviderId;
                var preparationId = preparation.PreparationIdentity;
                var actualRequest = preparation.Request;
                var current = held.IsCurrent;
                cancellation.ThrowIfCancellationRequested();
                if (providerId != descriptor.ProviderId || string.IsNullOrWhiteSpace(preparationId) || actualRequest != request || !current)
                {
                    return PreparedTransformResult.Failure(ColorTransformBackendResultCode.Unavailable, "preparation-stale-or-invalid");
                }

                var accepted = new BoundPreparation(new(preparation, held, providerId, preparationId, request));
                preparation = null;
                held = null;
                return PreparedTransformResult.Success(accepted);
            }
            catch (Exception error)
            {
                failure = error;
                if (error is not OperationCanceledException canceled || canceled.CancellationToken != cancellation || !cancellation.IsCancellationRequested)
                {
                    if (held is not null)
                    {
                        Fault(held);
                    }
                }

                throw;
            }
            finally
            {
                var cleanup = new List<Exception>();
                try
                {
                    preparation?.Dispose();
                }
                catch (Exception error) { cleanup.Add(error); }
                try
                {
                    held?.Dispose();
                }
                catch (Exception error) { cleanup.Add(error); }
                if (cleanup.Count != 0)
                {
                    if (failure is not null)
                    {
                        cleanup.Insert(0, failure);
                    }

                    if (failure is OperationCanceledException canceled && canceled.CancellationToken == cancellation && cancellation.IsCancellationRequested)
                    {
                        throw new OperationCanceledException("preparation-cancel-cleanup-fault", new AggregateException(cleanup), cancellation);
                    }

                    throw new AggregateException("preparation-cleanup-fault", cleanup);
                }
            }
        }
        private static void Fault(IProviderBindingLease binding)
        {
            if (binding is ProviderBindingLease owned)
            {
                owned.RegistryOwner.ReportBindingFault(binding);
            }
        }

        internal static TResult UseCurrentProvider<TPreparation, TResult>(
            IPreparedTransform preparation, Func<TPreparation, TResult> use)
            where TPreparation : class, IPreparedTransform where TResult : class, IDisposable
        {
            if (preparation is not BoundPreparation bound)
            {
                throw new NotSupportedException("The transform was not prepared by the host registry.");
            }

            var lease = (BoundPreparation)bound.Retain();
            TResult? result = null;
            Exception? primary = null;
            try
            {
                result = lease.UseCurrentProvider(use);
            }
            catch (Exception error) { primary = error; throw; }
            finally
            {
                try
                {
                    lease.Dispose();
                }
                catch (Exception cleanup)
                {
                    if (primary is not null)
                    {
                        throw new AggregateException(primary, cleanup);
                    }

                    try
                    {
                        result?.Dispose();
                    }
                    catch (Exception returned) { throw new AggregateException(cleanup, returned); }
                    throw;
                }
            }
            return result!;
        }

        private sealed class BoundPreparation : IPreparedTransform
        {
            internal sealed class Shared(IPreparedTransform preparation, ITransformProviderBindingLease binding,
                string providerId, string preparationId, PreparedTransformRequest request)
            {
                internal readonly object Gate = new();
                internal readonly IPreparedTransform Preparation = preparation;
                internal readonly ITransformProviderBindingLease Binding = binding;
                internal readonly string ProviderId = providerId, PreparationId = preparationId;
                internal readonly PreparedTransformRequest Request = request;
                internal int References = 1;
            }
            private readonly Shared shared;
            private bool disposed;
            internal BoundPreparation(Shared shared) => this.shared = shared;
            public string ProviderId => shared.ProviderId;
            public string PreparationIdentity => shared.PreparationId;
            public PreparedTransformRequest Request => shared.Request;
            internal TResult UseCurrentProvider<TPreparation, TResult>(Func<TPreparation, TResult> use)
                where TPreparation : class, IPreparedTransform where TResult : class, IDisposable
            {
                if (!shared.Binding.IsCurrent)
                {
                    throw new ObjectDisposedException(nameof(IPreparedTransform), "The transform registration is no longer current.");
                }

                if (shared.Preparation is not TPreparation providerPreparation)
                {
                    throw new NotSupportedException("The selected transform does not implement the Direct2D effect graph.");
                }

                var result = use(providerPreparation);
                if (shared.Binding.IsCurrent)
                {
                    return result;
                }

                var stale = new ObjectDisposedException(nameof(IPreparedTransform), "The transform registration changed during graph construction.");
                try
                {
                    result.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(stale, cleanup); }
                throw stale;
            }

            public IPreparedTransform Retain()
            {
                lock (shared.Gate)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    shared.References = checked(shared.References + 1);
                    return new BoundPreparation(shared);
                }
            }
            public void Dispose()
            {
                bool release;
                lock (shared.Gate)
                {
                    if (disposed)
                    {
                        return;
                    }

                    disposed = true;
                    release = --shared.References == 0;
                }
                if (!release)
                {
                    return;
                }

                var failures = new List<Exception>();
                try
                {
                    shared.Preparation.Dispose();
                }
                catch (Exception failure) { failures.Add(failure); }
                try
                {
                    shared.Binding.Dispose();
                }
                catch (Exception failure) { failures.Add(failure); }
                if (failures.Count == 1)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
                }

                if (failures.Count > 1)
                {
                    throw new AggregateException("Bound preparation and provider binding cleanup failed.", failures);
                }
            }
        }
    }
}
