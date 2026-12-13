using YMM4ColorManagementPlugin.Preview.Presentation;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Preview.FrameInputs;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.Preview.Rendering.MonitorIcc;
using YMM4ColorManagementPlugin.Preview.Rendering.ScRgb;
using YMM4ColorManagementPlugin.Preview.Diagnostics;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Preview.Planning;
using YMM4ColorManagementPlugin.Preview.Planning.Routes;

namespace YMM4ColorManagementPlugin.Preview.Rendering
{
    // 共通のプレビュー変換が必要な場合は、表示経路へ分岐する前に一度だけ行う。
    // 表示経路の実行側にはこのフレームで確定した不変の計画を渡す。
    internal static class WindowsDisplayTransform
    {
        internal static ID2D1Image Transform(
            WindowsDisplayTargetResourceOwner resourceOwner,
            ID2D1Image nativeOutput,
            object? renderTarget,
            object graphicsDevices,
            WindowsManagedPreviewTargetDescriptor target,
            ManagedPreviewFrameFacts context, PreviewToneMappingState settings, INativePreviewFrameTransform frameTransform)
        {
            RegisterTargetStages(resourceOwner, target.Route);
            var frameBounds = new TimelineFrameBounds(context.Width, context.Height);
            var useMonitorIccSdr = target.Route == PreviewDisplayRouteKind.MonitorIccSdrIcc;
            var baseApplies = useMonitorIccSdr && frameTransform.GetBaseTransformPlan().ApplyPixels;
            // 直接変換が無効でも、モニター ICC 経路では表示先の世代を確認する。
            // 世代が変われば、以前の世代で記録した直接変換の失敗をリセットする。
            var directAvailable = useMonitorIccSdr && MonitorIccSdrIccRouteExecutor.GetDirectAvailability(resourceOwner,
                WindowsDisplayFramePlanResolver.GetMonitorIccDirectGenerationKey(target.GenerationKey, target.Decision));
            var plan = WindowsDisplayFramePlanResolver.Resolve(context, settings, target.Decision, target.TransportReady,
                target.ColorDeliveryReady, target.SwapChainFormat != Format.Unknown, target.GenerationKey, baseApplies, directAvailable);
            PreviewToneMappingRuntimeStatus.Update(target.Decision, plan.CommonTone, plan.ProjectSdrWhiteNits, plan.Settings);
            using var draw = new PreviewTransformDrawScope<ID2D1Image>(nativeOutput, plan.CommonTone.Apply,
                input => PreviewPostCompositeToneMappingTransform.TryTransform(resourceOwner, input, plan.CommonTone,
                    graphicsDevices, out var mapped, requiresFloat32: true) ? mapped : null,
                (input, commonApplied) => plan.MonitorIccDelivery is { } icc
                    ? MonitorIccSdrIccRouteExecutor.Transform(resourceOwner, input, renderTarget, graphicsDevices, icc,
                        frameTransform, commonApplied, frameBounds, requiresFloat32: true)
                    : WindowsManagedScRgbRouteExecutor.Transform(resourceOwner, input, graphicsDevices,
                        CreateTargetDiagnosticSnapshot(target), plan.ManagedDelivery!, plan.Settings, frameBounds, requiresFloat32: true));
            return ManagedPreviewExecution.Execute(plan, target, draw);
        }

        internal static WindowsManagedPreviewTargetDiagnosticSnapshot CreateTargetDiagnosticSnapshot(
            WindowsManagedPreviewTargetDescriptor target) => new(
                target.GenerationKey,
                target.Parameters.ObservedMode.ToString(),
                target.Route.ToString(),
                target.SwapChainFormat.ToString(),
                target.ColorSpaceTagged,
                target.AcmDeliveryReady,
                target.HdrDeliveryReady,
                target.Parameters.MaxLuminanceNits,
                target.Parameters.MaxFullFrameLuminanceNits);

        private static void RegisterTargetStages(WindowsDisplayTargetResourceOwner owner, PreviewDisplayRouteKind route)
        {
            owner.RegisterStage(
                "common-tone",
                () => PreviewPostCompositeToneMappingTransform.DetachInput(owner),
                () => PreviewPostCompositeToneMappingTransform.Dispose(owner),
                () => PreviewPostCompositeToneMappingTransform.TakeNativeResources(owner));
            switch (route)
            {
                case PreviewDisplayRouteKind.MonitorIccSdrIcc:
                    owner.RegisterStage(
                        "legacy-monitor-icc",
                        () => MonitorIccSdrIccRouteExecutor.DetachInputs(owner),
                        () => MonitorIccSdrIccRouteExecutor.Dispose(owner),
                        () => MonitorIccSdrIccRouteExecutor.TakeNativeResources(owner));
                    break;
                case PreviewDisplayRouteKind.SdrAcmScRgb:
                case PreviewDisplayRouteKind.HdrScRgb:
                    owner.RegisterStage(
                        "windows-managed-scrgb",
                        () => WindowsManagedScRgbRouteExecutor.DetachInputs(owner),
                        () => WindowsManagedScRgbRouteExecutor.Dispose(owner),
                        () => WindowsManagedScRgbRouteExecutor.TakeNativeResources(owner));
                    break;
            }
        }
    }
}
