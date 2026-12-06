using Vortice.DXGI;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Delivery;
using YMM4ColorManagementPlugin.Preview.Planning;
using YMM4ColorManagementPlugin.Preview.Planning.Routes;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Draw
{
    internal static class ManagedPreviewExecution
    {
        internal static TImage Execute<TImage>(WindowsDisplayFramePlan plan, WindowsManagedPreviewTargetDescriptor target,
            PreviewTransformDrawScope<TImage> draw) where TImage : class
        {
            var deliveryMatches = target.Route switch
            {
                PreviewDisplayRouteKind.MonitorIccSdrIcc => plan.MonitorIccDelivery is not null &&
                    target.SwapChainFormat == Format.B8G8R8A8_UNorm,
                PreviewDisplayRouteKind.SdrAcmScRgb or PreviewDisplayRouteKind.HdrScRgb => plan.ManagedDelivery is { } delivery &&
                    delivery.DisplayMode == target.Parameters.ObservedMode && target.SwapChainFormat == Format.R16G16B16A16_Float,
                _ => false
            };
            if (!deliveryMatches || !target.TargetContractReady)
            {
                throw new NotSupportedException("preview-display-route-unsupported");
            }

            if (plan.CommonTone.Apply)
            {
                if (plan.CommonTone.OperatorId is not ("Bt2390EquivalentWhiteRgbScale" or
                    "Bt2390LuminanceIctcpCompression" or "Bt2020RgbClip" or "HlgReferenceDisplayAdaptationBt2100"))
                {
                    throw new NotSupportedException("preview-common-plan-unsupported");
                }

                draw.ExecuteCommon();
            }

            return draw.ExecuteDisplay();
        }
    }
}
