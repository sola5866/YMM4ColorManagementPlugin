using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;

namespace YMM4ColorManagementPlugin.PluginApi.Preview
{
    // プレビューの役割ごとの契約と、フレームの受け渡しやセッションに使う値。

    internal sealed class PreviewFrameContext
    {
        public bool RequiresFloat32
        {
            get; init;
        }
        public required string ProjectOutputProfile
        {
            get; init;
        }
        public required double ProjectSdrWhiteNits
        {
            get; init;
        }
        public required double ProjectHdrPeakNits
        {
            get; init;
        }
        public required bool IsWorkingRgb
        {
            get; init;
        }
        public required bool MustNotReExpand
        {
            get; init;
        }
        public required string ContentFingerprint
        {
            get; init;
        }
        public required double ContentPeakNits
        {
            get; init;
        }
        public required bool AppearanceEnabled
        {
            get; init;
        }
        public required bool MonitorIccEnabled
        {
            get; init;
        }
        public required bool DirectWideGamutEnabled
        {
            get; init;
        }
        public required PreviewToneMappingSnapshot ToneMapping
        {
            get; init;
        }
        public required long Generation
        {
            get; init;
        }
    }

    internal sealed class PreviewGlobalPolicy
    {
        public bool PreviewImageFailed
        {
            get; init;
        }
        public required bool ManagedPipelineEnabled
        {
            get; init;
        }
        public required bool AppearanceEnabled
        {
            get; init;
        }
        public required bool MonitorIccEnabled
        {
            get; init;
        }
        public required bool DirectWideGamutEnabled
        {
            get; init;
        }
        public required PreviewToneMappingSnapshot ToneMapping
        {
            get; init;
        }
    }

    internal interface IPreviewRefreshSource
    {
        PreviewRefreshResult RequestRefresh(PreviewRefreshRequest request);
    }

    internal sealed class PreviewRefreshRequest
    {
        public required long ChangeSequence
        {
            get; init;
        }
        public required PreviewRefreshReason Reason
        {
            get; init;
        }
    }

    internal enum PreviewRefreshReason
    {
        ExternalDisplayStateChanged = 0,
        MonitorAssociationChanged = 1,
        MonitorColorProfileChanged = 2,
        ParticipantSettingsChanged = 3,
    }

    internal enum PreviewRefreshResult
    {
        Published = 0,
        Coalesced = 1,
        Unsupported = 2,
        SourceInactive = 3,
        Rejected = 4,
    }

    internal enum PreviewTargetColorSpace
    {
        Srgb = 0,
        ScRgbLinear = 1,
    }

    internal sealed class PreviewTargetRequest
    {
        public required PixelFormat PixelFormat
        {
            get; init;
        }
        public required AlphaMode AlphaMode
        {
            get; init;
        }
        public required PreviewTargetColorSpace ColorSpace
        {
            get; init;
        }
        public required long RequestRevision
        {
            get; init;
        }
        public required bool DeliveryAllowed
        {
            get; init;
        }
        public required string Reason
        {
            get; init;
        }
    }

    internal sealed class PreviewTargetActualDescriptor
    {
        public required PixelFormat PixelFormat
        {
            get; init;
        }
        public required AlphaMode AlphaMode
        {
            get; init;
        }
        public required PreviewTargetColorSpace ColorSpace
        {
            get; init;
        }
        public required long TargetGeneration
        {
            get; init;
        }
        public required int Width
        {
            get; init;
        }
        public required int Height
        {
            get; init;
        }
        public required bool ColorSpaceTagged
        {
            get; init;
        }
        public required bool FactoryCurrent
        {
            get; init;
        }
        public required bool GpuRetirementSupported
        {
            get; init;
        }
    }

    internal interface IPreviewHost
    {
        PreviewGlobalPolicy GetPolicy();
    }
}
