using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Presentation;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Preview.FrameInputs;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Rendering.MonitorIcc;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Rendering.ScRgb;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Rendering;
using YMM4ColorManagementPlugin.Preview.Diagnostics;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Preview.Planning;
using YMM4ColorManagementPlugin.Preview.Connection;
using YMM4ColorManagementPlugin.Preview.Planning.Routes;

using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Delivery;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Draw
{
    // 共通のプレビュー変換が必要な場合は、表示経路へ分岐する前に一度だけ行う。
    // 表示経路の実行側にはこのフレームで確定した不変の計画を渡す。
    internal static class WindowsDisplayOutputAdapter
    {
        internal static ID2D1Image Transform(
            object resourceOwner,
            ID2D1Image nativeOutput,
            object? renderTarget,
            object graphicsDevices,
            WindowsManagedPreviewTargetDescriptor target,
            ColorFrameInfo frame, TimelineFrameBounds frameBounds)
        {
            RegisterTargetStages(resourceOwner, target.Route);
            var context = WindowsPreviewApiContext.Get(resourceOwner);
            var settings = WindowsPreviewApiContext.GetToneMapping(resourceOwner);
            var frameTransform = WindowsPreviewApiContext.GetFrameTransform(resourceOwner);
            var useMonitorIccSdr = target.Route == PreviewDisplayRouteKind.MonitorIccSdrIcc;
            var baseApplies = useMonitorIccSdr && frameTransform.GetBaseTransformPlan().ApplyPixels;
            // 直接変換が無効でも、モニター ICC 経路では表示先の世代を確認する。
            // 世代が変われば、以前の世代で記録した直接変換の失敗をリセットする。
            var directAvailable = useMonitorIccSdr && MonitorIccSdrIccRouteExecutor.GetDirectAvailability(resourceOwner,
                WindowsDisplayFramePlanResolver.GetMonitorIccDirectGenerationKey(target.GenerationKey, target.Decision));
            var facts = (context.ProjectOutputProfile, context.ProjectSdrWhiteNits, context.ProjectHdrPeakNits,
                context.IsWorkingRgb, context.MustNotReExpand, context.ContentFingerprint, context.ContentPeakNits,
                context.AppearanceEnabled, context.MonitorIccEnabled, context.DirectWideGamutEnabled, frameBounds.Width, frameBounds.Height);
            bool formatKnown = target.SwapChainFormat != Format.Unknown;
            var decision = target.Decision;
            var update = ReadFrameUpdate(frame);
            WindowsDisplayFramePlan plan;
            if (decision.Planner is { } planner)
            {
                var prepared = planner(decision.PlanObservation!, facts, update,
                    (settings.Method, settings.DisplayPeakLuminanceNits, settings.Generation),
                    (target.TransportReady, target.ColorDeliveryReady, formatKnown, target.GenerationKey, baseApplies, directAvailable));
                if (prepared("frame-update") is not ManagedPreviewFrameUpdate plannedUpdate || plannedUpdate != update)
                {
                    throw new InvalidOperationException("Preview planned a different update from the borrowed Draw.");
                }

                plan = ManagedPreviewPlanTransport.Unpack(prepared, settings, decision);
            }
            else
            {
                plan = WindowsDisplayFramePlanResolver.Resolve(new ManagedPreviewFrameFacts(facts.ProjectOutputProfile,
                    facts.ProjectSdrWhiteNits, facts.ProjectHdrPeakNits, facts.IsWorkingRgb, facts.MustNotReExpand,
                    facts.ContentFingerprint, facts.ContentPeakNits, facts.AppearanceEnabled, facts.MonitorIccEnabled,
                    facts.DirectWideGamutEnabled, facts.Width, facts.Height, update), settings, decision, target.TransportReady,
                    target.ColorDeliveryReady, formatKnown, target.GenerationKey, baseApplies, directAvailable);
            }

            PreviewToneMappingRuntimeStatus.Update(target.Decision, plan.CommonTone, plan.ProjectSdrWhiteNits, plan.Settings);
            using var draw = new PreviewTransformDrawScope<ID2D1Image>(nativeOutput, plan.CommonTone.Apply,
                input => PreviewPostCompositeToneMappingTransform.TryTransform(resourceOwner, input, plan.CommonTone,
                    graphicsDevices, out var mapped, context.RequiresFloat32) ? mapped : null,
                (input, commonApplied) => plan.MonitorIccDelivery is { } icc
                    ? MonitorIccSdrIccRouteExecutor.Transform(resourceOwner, input, renderTarget, graphicsDevices, icc,
                        frameTransform, commonApplied, frameBounds, context.RequiresFloat32)
                    : WindowsManagedScRgbRouteExecutor.Transform(resourceOwner, input, graphicsDevices,
                        CreateTargetDiagnosticSnapshot(target), plan.ManagedDelivery!, plan.Settings, frameBounds, context.RequiresFloat32));
            return ManagedPreviewExecution.Execute(plan, target, draw);
        }

        private static ManagedPreviewFrameUpdate ReadFrameUpdate(ColorFrameInfo frame)
        {
            // 画素を借りる前にフレームの情報を参照同一性で照合済み。
            // この変換スコープで使う画素は、作業色の符号化から線形 BT.2020 に復号済み。
            var stamp = frame.Frame;
            var color = frame.Encoding;
            var semantics = frame.RgbSemantics ?? throw new InvalidOperationException("The admitted working frame lacks RGB semantics.");
            var bounds = frame.DrawingBounds;
            return ((stamp.Root.HostGeneration, stamp.Root.LocalId, stamp.Source.LocalId, (int)stamp.Domain,
                    stamp.Generation, stamp.UpdateSequence, stamp.Position.Ticks),
                (frame.PixelEncoding.SemanticIdentity, color.Primaries.ToString(), color.Transfer.ToString(), color.Matrix.ToString(),
                    color.Range.ToString(), color.Alpha.ToString(), frame.PixelFormat.ToString(),
                    color.ReferenceWhite, color.NominalPeak, color.UnitNits, semantics.ReferenceKind.ToString(),
                    semantics.Luminance.ToString(), semantics.HlgOotf == HlgOotfRequirement.Required),
                (bounds.Left, bounds.Top, bounds.Right, bounds.Bottom));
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

        internal static void Dispose(object resourceOwner)
        {
            if (resourceOwner is WindowsDisplayTargetResourceOwner targetOwner)
            {
                targetOwner.Dispose();
                return;
            }
            WindowsDisplayCleanup.RunBestEffort(
                "output-adapter",
                () => MonitorIccSdrIccRouteExecutor.Dispose(resourceOwner),
                () => WindowsManagedScRgbRouteExecutor.Dispose(resourceOwner),
                () => PreviewPostCompositeToneMappingTransform.Dispose(resourceOwner));
        }

        internal static void CompleteFrame(object resourceOwner)
        {
            if (resourceOwner is WindowsDisplayTargetResourceOwner targetOwner)
            {
                WindowsDisplayCleanup.RunBestEffort("frame-terminal", targetOwner.DetachBorrowedInputs);
                return;
            }
            CompleteFrameBestEffort(
                () => MonitorIccSdrIccRouteExecutor.DetachInputs(resourceOwner),
                () => WindowsManagedScRgbRouteExecutor.DetachInputs(resourceOwner),
                () => PreviewPostCompositeToneMappingTransform.DetachInput(resourceOwner));
        }

        internal static void CompleteFrameBestEffort(
            Action detachLegacy,
            Action detachWindowsManaged,
            Action detachCommonToneMapping) =>
            WindowsDisplayCleanup.RunBestEffort(
                "frame-terminal",
                detachLegacy,
                detachWindowsManaged,
                detachCommonToneMapping);

        private static void RegisterTargetStages(object resourceOwner, PreviewDisplayRouteKind route)
        {
            if (resourceOwner is not WindowsDisplayTargetResourceOwner owner)
            {
                return;
            }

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
