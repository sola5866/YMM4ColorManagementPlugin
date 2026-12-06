using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using System.Collections.Frozen;

namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    internal sealed class TransformProviderDescriptor
    {
        public TransformProviderDescriptor(string providerId, string providerVersion,
            IEnumerable<ColorTransformOperation> supportedOperations)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
            ArgumentException.ThrowIfNullOrWhiteSpace(providerVersion);
            ArgumentNullException.ThrowIfNull(supportedOperations);
            var operations = supportedOperations.ToFrozenSet();
            if (operations.Any(operation => !Enum.IsDefined(operation)))
            {
                throw new ArgumentException("transform-operation-invalid");
            }

            ProviderId = providerId;
            ProviderVersion = providerVersion;
            SupportedOperations = operations;
        }
        public string ProviderId
        {
            get;
        }
        public string ProviderVersion
        {
            get;
        }
        public IReadOnlySet<ColorTransformOperation> SupportedOperations
        {
            get;
        }
    }

    internal readonly record struct TransformChromaticity(double X, double Y);
    internal sealed record TransformPrimaries(TransformChromaticity Red, TransformChromaticity Green,
        TransformChromaticity Blue, TransformChromaticity White);
    internal enum TransformTransferCurve
    {
        Linear, Bt709, Srgb, Gamma, Pq, Hlg
    }
    internal enum TransformMapping
    {
        None, Clip
    }
    internal sealed record ResolvedTransformEncoding(ColorTransformColorDescriptor Description,
        TransformPrimaries Primaries, TransformTransferCurve Curve, double LinearScaleTo100Nits, double HlgSystemGamma);

    /// <summary>変換に使う数値計算の準備です。表示の方針や HLSL 上の配置から独立しています。</summary>
    internal sealed record PreparedTransformRequest(ColorTransformOperation Operation, ExecutionDomain ExecutionDomain,
        ResolvedTransformEncoding Source, ResolvedTransformEncoding Destination, ColorTransformDirection Direction,
        string CanonicalContractVersion, ColorTransformNumericDomain NumericDomain, ColorTransformAlphaContract Alpha,
        TransformMapping ToneMapping, TransformMapping GamutMapping, double MappingPeakScaleTo100Nits,
        TransformPrimaries MappingPrimaries, ColorTransformSelection? Selection);

    internal interface IPreparedTransform : IDisposable
    {
        string ProviderId
        {
            get;
        }
        string PreparationIdentity
        {
            get;
        }
        PreparedTransformRequest Request
        {
            get;
        }
        /// <summary>Retain は元の参照の所有権を移さず、独立した保持参照を返します。</summary>
        IPreparedTransform Retain();
    }

    internal sealed class PreparedTransformResult
    {
        private PreparedTransformResult(ColorTransformBackendResultCode code, string diagnosticId, IPreparedTransform? transform)
        {
            Code = code;
            DiagnosticId = diagnosticId;
            Transform = transform;
        }
        public ColorTransformBackendResultCode Code
        {
            get;
        }
        public string DiagnosticId
        {
            get;
        }
        /// <summary>成功時は所有参照を一つ返します。失敗時に使える準備結果はありません。</summary>
        public IPreparedTransform? Transform
        {
            get;
        }
        public static PreparedTransformResult Success(IPreparedTransform transform)
        {
            ArgumentNullException.ThrowIfNull(transform);
            return new(ColorTransformBackendResultCode.Supported, "", transform);
        }
        public static PreparedTransformResult Failure(ColorTransformBackendResultCode code, string diagnosticId)
        {
            if (!Enum.IsDefined(code) || code == ColorTransformBackendResultCode.Supported)
            {
                throw new ArgumentOutOfRangeException(nameof(code));
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(diagnosticId);
            return new(code, diagnosticId, null);
        }
    }

    internal interface ITransformProvider
    {
        TransformProviderDescriptor Descriptor
        {
            get;
        }
        bool TryActivate(out string reason);
        void Deactivate();
        /// <summary>未対応の要求は資源を取得する前に拒否します。キャンセルには指定されたキャンセル済みトークンを使い、
        /// 後片付けの失敗があれば内部例外として保持します。Dispose は状態の確定していない資源を
        /// 解放または引き渡してから、失敗を報告します。</summary>
        PreparedTransformResult Prepare(PreparedTransformRequest request, CancellationToken cancellation);
    }
    internal interface ITransformParticipant : IParticipant
    {
        ITransformProvider Provider
        {
            get;
        }
    }
    internal interface ITransformHost
    {
        bool TryPrepare(PreparedTransformRequest request, CancellationToken cancellation,
            out IPreparedTransform? transform, out string reason);
    }
}
