using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms
{
    /// <summary>標準の数値計画を作ります。機能の有効化と結び付けは SDK の登録機構が管理し、
    /// ネイティブ実行側はホストの構成を通じて、所有権付きの準備結果を受け取ります。</summary>
    internal sealed class AnalyticTransformProvider : ITransformProvider
    {
        public TransformProviderDescriptor Descriptor { get; } = new("analytic", "1", [ColorTransformOperation.EffectTransform]);
        public bool TryActivate(out string reason)
        {
            reason = "analytic-prepared-active";
            return true;
        }
        public void Deactivate()
        {
        }
        public PreparedTransformResult Prepare(PreparedTransformRequest request, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var code = Validate(request);
            if (code != ColorTransformBackendResultCode.Supported)
            {
                return PreparedTransformResult.Failure(code, "analytic-request-" + code.ToString().ToLowerInvariant());
            }

            if (!AnalyticTransformPreparation.TryCreateWithValidatedNumerics(request, out var parameters, out var reason))
            {
                return PreparedTransformResult.Failure(ColorTransformBackendResultCode.Invalid, reason);
            }

            cancellation.ThrowIfCancellationRequested();
            return PreparedTransformResult.Success(new AnalyticPreparedTransform(request, parameters!));
        }
        private static ColorTransformBackendResultCode Validate(PreparedTransformRequest request)
        {
            if (request is null || request.Source is null || request.Destination is null || request.MappingPrimaries is null || request.NumericDomain is null || request.Alpha is null)
            {
                return ColorTransformBackendResultCode.Invalid;
            }

            if (!Enum.IsDefined(request.Operation) || !Enum.IsDefined(request.ExecutionDomain) || !Enum.IsDefined(request.Direction)
                || !Enum.IsDefined(request.ToneMapping) || !Enum.IsDefined(request.GamutMapping))
            {
                return ColorTransformBackendResultCode.Invalid;
            }

            if (request.Operation != ColorTransformOperation.EffectTransform || request.ExecutionDomain is not (ExecutionDomain.EffectPreview or ExecutionDomain.EffectExport)
                || request.Direction != ColorTransformDirection.Forward || request.Selection is not null || request.CanonicalContractVersion != "canonical-linear-bt2020-v1"
                || !request.NumericDomain.AllowsNegative || !request.NumericDomain.AllowsOverRange || !request.NumericDomain.RejectsNonFinite
                || !request.Alpha.IsPremultiplied || !request.Alpha.RejectsInvalidPremultiplication)
            {
                return ColorTransformBackendResultCode.Unsupported;
            }

            if (!AnalyticTransformPreparation.HasValidNumerics(request))
            {
                return ColorTransformBackendResultCode.Invalid;
            }

            if (request.Source.Description.ReferenceKind != "scene" || request.Destination.Description.ReferenceKind != "scene"
                || request.Source.Description.MatrixId != "identity-rgb" || request.Destination.Description.MatrixId != "identity-rgb"
                || request.Source.Description.RangeId != "float-unbounded" || request.Destination.Description.RangeId != "float-unbounded")
            {
                return ColorTransformBackendResultCode.Unsupported;
            }

            return ColorTransformBackendResultCode.Supported;
        }
    }

    internal sealed class AnalyticPreparedTransform : IPreparedTransform
    {
        private readonly object gate = new();
        private readonly PreparedTransformRequest request;
        private readonly AnalyticTransformParameters parameters;
        private readonly string identity;
        private bool disposed;
        internal AnalyticPreparedTransform(PreparedTransformRequest request, AnalyticTransformParameters parameters) : this(request, parameters, Guid.NewGuid().ToString("N")) { }
        private AnalyticPreparedTransform(PreparedTransformRequest request, AnalyticTransformParameters parameters, string identity)
        {
            this.request = request;
            this.parameters = parameters;
            this.identity = identity;
        }
        public string ProviderId => "analytic";
        public string PreparationIdentity
        {
            get
            {
                lock (gate)
                {
                    Check();
                    return identity;
                }
            }
        }
        public PreparedTransformRequest Request
        {
            get
            {
                lock (gate)
                {
                    Check();
                    return request;
                }
            }
        }
        internal AnalyticTransformParameters Parameters
        {
            get
            {
                lock (gate)
                {
                    Check();
                    return parameters;
                }
            }
        }
        public IPreparedTransform Retain()
        {
            lock (gate)
            {
                Check();
                return new AnalyticPreparedTransform(request, parameters, identity);
            }
        }
        private void Check() => ObjectDisposedException.ThrowIf(disposed, this);
        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
            }
        }
    }
}
