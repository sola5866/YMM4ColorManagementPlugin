// 表示経路が要求する形式・アルファ・色タグと実際の描画先を照合し、利用可否をその世代に対応付ける。
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Preview;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.Preview.DisplayState;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Preview.Planning.Routes;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Delivery
{
    internal sealed record WindowsManagedPreviewTargetDescriptor(
        bool TransportReady,
        bool AcmDeliveryReady,
        bool HdrDeliveryReady,
        bool Requested,
        bool IsFp16,
        bool ColorSpaceTagged,
        Format SwapChainFormat,
        SwapChainColorSpaceSupportFlags ColorSpaceSupport,
        bool DxgiFactoryCurrent,
        PreviewDisplayRouteDecision Decision,
        long ActualTargetGeneration,
        string GenerationKey,
        string Reason)
    {
        public bool ColorDeliveryReady => AcmDeliveryReady || HdrDeliveryReady;
        public PreviewDisplayRouteKind Route => Decision.Route;
        public PreviewDisplayRouteParameters Parameters => Decision.Parameters;
        public string TargetIdentity => Decision.TargetIdentity;
        public bool TargetContractReady => Decision.IsAvailable
            && (Route switch
            {
                PreviewDisplayRouteKind.MonitorIccSdrIcc => !IsFp16,
                PreviewDisplayRouteKind.SdrAcmScRgb or PreviewDisplayRouteKind.HdrScRgb =>
                    IsFp16 && ColorSpaceTagged,
                _ => false,
            });

        internal static WindowsManagedPreviewTargetDescriptor From(
            PreviewDisplayRouteDecision decision,
            PreviewTargetActualDescriptor actual)
        {
            var fp16 = actual.PixelFormat == PixelFormat.Rgba16Float;
            var ready = decision.IsAvailable
                && actual.PixelFormat == decision.NativePixelFormat()
                && actual.AlphaMode == YMM4ColorManagementPlugin.PluginApi.Frames.AlphaMode.Premultiplied
                && (decision.Route == PreviewDisplayRouteKind.MonitorIccSdrIcc
                    || actual.ColorSpaceTagged);
            return new WindowsManagedPreviewTargetDescriptor(
                ready && fp16,
                ready && decision.Route == PreviewDisplayRouteKind.SdrAcmScRgb,
                ready && decision.Route == PreviewDisplayRouteKind.HdrScRgb,
                decision.Route is PreviewDisplayRouteKind.SdrAcmScRgb or PreviewDisplayRouteKind.HdrScRgb,
                fp16,
                actual.ColorSpaceTagged,
                actual.PixelFormat switch
                {
                    PixelFormat.Rgba16Float => Format.R16G16B16A16_Float,
                    PixelFormat.Bgra8Unorm => Format.B8G8R8A8_UNorm,
                    _ => Format.Unknown,
                },
                actual.ColorSpaceTagged
                    ? SwapChainColorSpaceSupportFlags.Present
                    : SwapChainColorSpaceSupportFlags.None,
                actual.FactoryCurrent,
                decision,
                actual.TargetGeneration,
                decision.Generation + "|" + actual.TargetGeneration,
                ready ? "target-committed" : "target-contract-mismatch");
        }

        internal WindowsManagedPreviewTargetDescriptor WithDecision(
            PreviewDisplayRouteDecision decision) => this with
            {
                Decision = decision,
                GenerationKey = decision.Generation + "|" + ActualTargetGeneration,
                AcmDeliveryReady = TransportReady
                    && decision.Route == PreviewDisplayRouteKind.SdrAcmScRgb,
                HdrDeliveryReady = TransportReady
                    && decision.Route == PreviewDisplayRouteKind.HdrScRgb,
            };

        public static WindowsManagedPreviewTargetDescriptor Unavailable(string reason) => new(
            false,
            false,
            false,
            false,
            false,
            false,
            Format.Unknown,
            SwapChainColorSpaceSupportFlags.None,
            false,
            PreviewDisplayRoutePlanner.Resolve(
                PreviewDisplaySnapshot.Unknown(IntPtr.Zero, reason)),
            0,
            "unavailable|" + reason,
            reason);
    }
}
