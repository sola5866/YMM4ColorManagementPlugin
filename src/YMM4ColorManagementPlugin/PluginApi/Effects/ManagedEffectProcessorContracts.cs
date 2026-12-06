using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
namespace YMM4ColorManagementPlugin.PluginApi.Effects
{
    internal static class ManagedEffectContractIds
    {
        public const string CapabilityId = "ymm4-managed-video-effect-v1";
        public const string StandardBt709Srgb = "legacy-bt709-srgb-effect-v1";
        public const string StandaloneAssumedSrgb = "legacy-standalone-assumed-srgb-v1";
        public const string BoundaryOperator = "legacy-compatibility-boundary-operator-v1";
        public const string ToneOperator = "linear-bt2020-channel-clip-v1";
        public const string GamutOperator = "linear-bt709-channel-clip-v1";
        public const string RangeOperator = "legacy-straight-range-clip-v1";
        public const string AlphaPolicy = "safe-straight-rgb-premultiply-v1";
    }
    internal sealed class ManagedEffectDescriptor
    {
        public ManagedEffectDescriptor(string effectCapabilityId, string standaloneFallbackContractId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(effectCapabilityId);
            ArgumentException.ThrowIfNullOrWhiteSpace(standaloneFallbackContractId);
            EffectCapabilityId = effectCapabilityId;
            StandaloneFallbackContractId = standaloneFallbackContractId;
        }
        public string EffectCapabilityId
        {
            get;
        }
        public string StandaloneFallbackContractId
        {
            get;
        }
    }
    /// <summary>ホストが UI および一フレームの処理に渡すために確定したプロジェクト出力設定です。実行資源を保持しません。</summary>
    internal sealed record ManagedEffectProjectColorContext(HostObjectId Project, long Generation,
        ColorEncoding Encoding, ManagedEffectProcessingSemantics Semantics, double SdrWhiteNits)
    {
        public double? HdrPeakNits
        {
            get; init;
        }
        internal string? OutputColorSpaceId
        {
            get; init;
        }
        /// <summary>入力の配置白です。従来の出力設定のみの通知では null のままにします。</summary>
        public double? InputSdrWhiteNits
        {
            get; init;
        }
        /// <summary>処理対象シーンの HDR トーンマッピング目標ピークです。単位は nit です。</summary>
        public double? TimelineHdrTargetPeakNits
        {
            get; init;
        }
        // 世代 0 は従来の出力設定のみの通知を表す。追加の項目は変更不可の定義を保持し、
        // フレームやネイティブ資源を評価する権限は持たない。
        public long ProcessingGeneration
        {
            get; init;
        }
        public ColorEncoding? WorkingEncoding
        {
            get; init;
        }
        public ManagedEffectProcessingSemantics? WorkingSemantics
        {
            get; init;
        }
        public IColorDefinitionView? WorkingDefinitions
        {
            get; init;
        }
    }
    internal enum EffectHostAvailability
    {
        Absent, ActivationPending, Active, Faulted, Incompatible, RestartRequired
    }
    internal enum ManagedEffectProcessorMode
    {
        ManagedContext, StandardInheritedRgb, StandaloneAssumedSrgb, Rejected
    }
    internal enum EffectSafetyBasis
    {
        None, InheritedInputRgb, OpaqueYmm4CodeValues, UnsafePartialActivation
    }

    /// <summary>単体の生成ではホストが発行した識別情報を持ちません。カラーマネジメント経路やラッパーへの接続には、ホストの正確な ID が必要です。</summary>
    internal sealed record ManagedEffectProcessorOpenRequest(HostObjectId? EffectIdentity, HostObjectId? ProcessorIdentity,
        HostObjectId? FactoryScopeIdentity, ManagedEffectDescriptor EffectDescriptor,
        bool ProcessorSupportsManagedTransaction)
    {
        public bool RequiresColorFrameAccess
        {
            get; init;
        }
        public RgbFrameRequest? RgbRequest
        {
            get; init;
        }
        public RgbFrameCapabilities? RgbCapabilities
        {
            get; init;
        }
    }
    internal interface IManagedEffectProcessorSession : IDisposable
    {
        ManagedEffectProcessorMode Mode
        {
            get;
        }
        EffectSafetyBasis SafetyBasis
        {
            get;
        }
        long OperationGeneration
        {
            get;
        }
        string DiagnosticReason
        {
            get;
        }
    }
    internal interface IManagedEffectHost
    {
        bool SupportsColorFrameEffects => false;
        RgbFrameCapabilities? RgbFrameCapabilities => null;
        IManagedEffectProcessorSession OpenProcessorSession(ManagedEffectProcessorOpenRequest request);
    }
    internal static class EffectColorEncodingReferencePolicy
    {
        public static EffectReferenceKind Resolve(string transferId, EffectReferenceKind fallback)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(transferId);
            if (!Enum.IsDefined(fallback))
            {
                throw new ArgumentOutOfRangeException(nameof(fallback));
            }

            if (transferId.Equals("bt709", StringComparison.OrdinalIgnoreCase) || transferId.Equals("bt1886", StringComparison.OrdinalIgnoreCase) ||
                transferId.Equals("srgb", StringComparison.OrdinalIgnoreCase) || transferId.Equals("pq", StringComparison.OrdinalIgnoreCase))
            {
                return EffectReferenceKind.DisplayReferred;
            }

            return transferId.Equals("hlg", StringComparison.OrdinalIgnoreCase) ? EffectReferenceKind.SceneReferred : fallback;
        }
    }
}
