using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.FrameInputs;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Presentation;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Preview.Diagnostics;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Rendering;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using YukkuriMovieMaker.Commons;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Preview.DisplayState.MonitorIcc;
using YMM4ColorManagementPlugin.Preview.Planning.MonitorIcc;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Rendering.MonitorIcc
{
    // タイムラインの表示に合わせ、YMM4 の DrawImage へ渡す画像だけをモニター ICC で補正する。
    // 描画先や Draw の区間は YMM4 が管理する。
    // コントローラー、影の合成、Present も既存の処理が担当する。
    internal static class MonitorIccSdrIccRouteExecutor
    {
        private static readonly ConditionalWeakTable<object, MonitorIccSdrMonitorIccTransformState> MonitorIccStates = new();
        private static readonly ConditionalWeakTable<object, DirectPlanState> DirectPlanStates = new();
        private static readonly ConcurrentDictionary<string, byte> LoggedEvents = new(StringComparer.Ordinal);

        // 描画先が存在するかを計画の実行に渡す。
        // モニター ICC が有効なら確定済みのプロファイルで画像を補正し、
        // ICC が使えない描画先ではタイムラインの基本表示変換を使う。
        public static ID2D1Image Transform(
            object timelineSource,
            ID2D1Image deliveryInput,
            object? renderTarget,
            object graphicsDevices,
            MonitorIccSdrFramePlan plan,
            INativePreviewFrameTransform frameTransform,
            bool commonPreviewTransformApplied,
            TimelineFrameBounds frameBounds, bool requiresFloat32 = false)
        {
            var profilePath = plan.MonitorProfile?.Path;
            var profileGeneration = plan.MonitorProfile?.GenerationKey ?? "unavailable";
            if (plan.IdentityEnabled)
            {
                LogOnce($"identity|{WindowsDisplayTargetResourceOwner.DiagnosticKey(timelineSource)}|{profileGeneration}", new
                {
                    timestamp = DateTimeOffset.Now,
                    plugin = "YMM4ColorManagementPlugin.Preview.ColorManagement",
                    kind = "standard-draw-monitor-icc",
                    status = "identity",
                    profilePath,
                    monitorProfileGeneration = profileGeneration,
                    hasRenderTarget = renderTarget is not null,
                    note = "Monitor ICC identity was fixed by the active route decision.",
                });
            }

            return ExecuteFixedPlan(plan, deliveryInput, renderTarget is not null, commonPreviewTransformApplied,
                () => ReleaseMonitorIccState(timelineSource),
                (input, source, appearance) => TryApplyMonitorIcc(timelineSource, graphicsDevices, input,
                    plan.MonitorProfile, source, appearance, frameBounds, requiresFloat32),
                (input, applyAppearance) => WindowsTimelineOutputAdapter.Transform(frameTransform, input, applyAppearance),
                () => MarkDirectFailure(timelineSource, plan.DirectGeneration),
                (direct, source, appearance, status) => LogDirectPlanOnce(timelineSource, plan,
                    direct, source, appearance, status));
        }

        internal static bool GetDirectAvailability(object owner, string generation)
        {
            var state = DirectPlanStates.GetValue(owner, static _ => new DirectPlanState());
            if (!string.Equals(state.FailedGeneration, generation, StringComparison.Ordinal))
            {
                state.CreationFailed = false;
                state.FailedGeneration = null;
            }
            return !state.CreationFailed;
        }

        internal static void MarkDirectFailure(object owner, string generation)
        {
            var state = DirectPlanStates.GetValue(owner, static _ => new DirectPlanState());
            state.CreationFailed = true;
            state.FailedGeneration = generation;
        }

        // モニター ICC が成立しない場合の経路は、この確定済み計画から選ぶ。
        // 中核から借用した基本表示変換の内部方針は、その変換側が決める。
        internal static TImage ExecuteFixedPlan<TImage>(MonitorIccSdrFramePlan plan, TImage input,
            bool hasRenderTarget, bool commonApplied, Action releaseMonitorState,
            Func<TImage, MonitorIccSdrMonitorSourceProfile, ProjectPreviewAppearancePlan?, TImage?> tryIcc,
            Func<TImage, bool, TImage> transformBase, Action markDirectFailure,
            Action<MonitorIccSdrDirectPreviewPlan, MonitorIccSdrMonitorSourceProfile, ProjectPreviewAppearancePlan?, string> logDirect)
            where TImage : class
        {
            if (!plan.MonitorIccEnabled || !hasRenderTarget)
            {
                releaseMonitorState();
                return transformBase(input, !commonApplied);
            }
            if (plan.Direct.UseDirectLinearBt2020)
            {
                var direct = tryIcc(input, plan.DirectSourceProfile, plan.Appearance);
                if (direct is not null)
                {
                    logDirect(plan.Direct, plan.DirectSourceProfile, plan.Appearance, "active");
                    return direct;
                }
                markDirectFailure();
                logDirect(plan.Direct with
                {
                    Reason = "direct-effect-creation-failed"
                },
                    plan.DirectSourceProfile, plan.Appearance, "fallback-srgb");
            }
            else if (plan.DirectEnabled)
            {
                logDirect(plan.Direct, plan.Direct.SourceProfile, null, "fallback-srgb");
            }

            var srgb = transformBase(input, !commonApplied);
            return tryIcc(srgb, MonitorIccSdrMonitorSourceProfile.Srgb, null) ?? srgb;
        }

        public static void Dispose(object __instance)
        {
            DirectPlanStates.Remove(__instance);
            if (MonitorIccStates.TryGetValue(__instance, out var monitorState))
            {
                MonitorIccStates.Remove(__instance);
                try
                {
                    monitorState.Dispose();
                }
                catch (Exception ex)
                {
                    LogOnce($"monitor-dispose-error|{RuntimeHelpers.GetHashCode(__instance)}|{ex.GetType().FullName}", new
                    {
                        timestamp = DateTimeOffset.Now,
                        plugin = "YMM4ColorManagementPlugin.Preview.ColorManagement",
                        kind = "standard-draw-monitor-icc",
                        status = "dispose-error",
                        errorType = ex.GetType().Name,
                        error = ex.Message,
                    });
                }
            }

        }

        internal static void DetachInputs(object resourceOwner)
        {
            if (MonitorIccStates.TryGetValue(resourceOwner, out var monitorState))
            {
                monitorState.DetachInput();
            }
        }

        internal static SharpGen.Runtime.ComObject[] TakeNativeResources(object owner)
        {
            DirectPlanStates.Remove(owner);
            if (!MonitorIccStates.TryGetValue(owner, out var state))
            {
                return [];
            }

            MonitorIccStates.Remove(owner);
            return state.TakeNativeResources();
        }

        private static void LogOnce(string key, object entry)
        {
            if (LoggedEvents.TryAdd(key, 0))
            {
                WindowsPipelineDiagnosticLog.Write(entry);
            }
        }

        private static void ReleaseMonitorIccState(object timelineSource)
        {
            if (!MonitorIccStates.TryGetValue(timelineSource, out var state))
            {
                return;
            }

            MonitorIccStates.Remove(timelineSource);
            try
            {
                state.Dispose();
            }
            catch (Exception ex)
            {
                LogOnce($"monitor-release-for-preresolve-error|{WindowsDisplayTargetResourceOwner.DiagnosticKey(timelineSource)}|{ex.GetType().FullName}", new
                {
                    timestamp = DateTimeOffset.Now,
                    plugin = "YMM4ColorManagementPlugin.Preview.ColorManagement",
                    kind = "standard-draw-monitor-icc",
                    status = "release-for-preresolve-error",
                    errorType = ex.GetType().Name,
                    error = ex.Message,
                });
            }
        }

        private static void LogDirectPlanOnce(
            object timelineSource,
            MonitorIccSdrFramePlan framePlan,
            MonitorIccSdrDirectPreviewPlan plan,
            MonitorIccSdrMonitorSourceProfile sourceProfile,
            ProjectPreviewAppearancePlan? appearancePlan,
            string status)
        {
            LogOnce($"pv1|{WindowsDisplayTargetResourceOwner.DiagnosticKey(timelineSource)}|{plan.MonitorProfileKey}|{sourceProfile}|{appearancePlan?.GenerationKey}|{status}|{plan.Reason}", new
            {
                timestamp = DateTimeOffset.Now,
                plugin = "YMM4ColorManagementPlugin.Preview.ColorManagement",
                kind = "legacy-sdr-direct-wide-gamut-preview",
                status,
                action = plan.UseDirectLinearBt2020
                    ? sourceProfile == MonitorIccSdrMonitorSourceProfile.LinearBt709
                        ? "project-linear-bt709-to-monitor-icc-direct"
                        : "linear-bt2020-to-monitor-icc-direct"
                    : "render-scene-to-srgb-to-monitor-icc-fallback",
                bypassPreviewSrgbEncodingShader = plan.BypassPreviewSrgbEncodingShader,
                sourceProfile = sourceProfile.ToString(),
                sourceProfileAsset = sourceProfile == MonitorIccSdrMonitorSourceProfile.LinearBt2020
                    ? "embedded:ITU-R_BT2020_D65_linear.icc"
                    : null,
                sourceContextType = sourceProfile switch
                {
                    MonitorIccSdrMonitorSourceProfile.LinearBt2020 => "D2D1_COLOR_SPACE_CUSTOM",
                    MonitorIccSdrMonitorSourceProfile.LinearBt709 => "D2D1_COLOR_SPACE_SCRGB",
                    _ => "D2D1_COLOR_SPACE_SRGB",
                },
                sourceRenderingIntent = plan.SourceRenderingIntent,
                destinationRenderingIntent = plan.DestinationRenderingIntent,
                alphaMode = plan.AlphaMode,
                monitorProfileKey = plan.MonitorProfileKey,
                projectAppearance = appearancePlan?.ApplyPixels == true ? "clip-only" : "identity",
                projectOutputGamut = appearancePlan?.OutputGamut.ToString(),
                projectSdrWhiteScale = appearancePlan?.SceneWhiteScale,
                projectSdrWhiteNits = appearancePlan?.ProjectSdrWhiteNits,
                previewDeliveryBackend = appearancePlan?.Backend,
                previewDeliveryReason = appearancePlan?.Reason,
                compositeFingerprint = appearancePlan?.CompositeFingerprint,
                projectGeneration = appearancePlan?.GenerationKey,
                canonicalInput = framePlan.CanonicalInput,
                contentPeakNits = framePlan.ContentPeakNits,
                projectOutputProfile = framePlan.ProjectOutputProfile,
                projectHdrPeakNits = framePlan.ProjectHdrPeakNits,
                noReExpansion = framePlan.MustNotReExpand,
                reason = plan.Reason,
                ownership = "timeline-source-persistent-state",
                note = "YMM4 standard Draw owns target, BeginDraw/EndDraw, shadow, controller, and Present.",
            });
        }

        private static ID2D1Image? TryApplyMonitorIcc(
            object timelineSource,
            object graphicsDevices,
            ID2D1Image input,
            MonitorColorProfileDescriptor? profile,
            MonitorIccSdrMonitorSourceProfile sourceProfile,
            ProjectPreviewAppearancePlan? appearancePlan,
            TimelineFrameBounds frameBounds, bool requiresFloat32 = false)
        {
            try
            {
                var devices = graphicsDevices as IGraphicsDevicesAndContext;
                var deviceContext = devices?.DeviceContext;
                var profilePath = profile?.Path;
                if (profile is null || devices is null || deviceContext is null || !frameBounds.IsValid)
                {
                    LogOnce($"monitor-unavailable|{WindowsDisplayTargetResourceOwner.DiagnosticKey(timelineSource)}|{profilePath ?? "none"}|{sourceProfile}", new
                    {
                        timestamp = DateTimeOffset.Now,
                        plugin = "YMM4ColorManagementPlugin.Preview.ColorManagement",
                        kind = "standard-draw-monitor-icc",
                        status = "unavailable",
                        profilePath,
                        sourceProfile = sourceProfile.ToString(),
                        hasDevices = devices is not null,
                        hasDeviceContext = deviceContext is not null,
                        frameWidth = frameBounds.Width,
                        frameHeight = frameBounds.Height,
                    });
                    return null;
                }

                var profileGenerationKey = profile.GenerationKey;
                if (MonitorIccStates.TryGetValue(timelineSource, out var existing)
                    && !existing.Matches(profile, sourceProfile, appearancePlan,
                        frameBounds, deviceContext.NativePointer, requiresFloat32))
                {
                    MonitorIccStates.Remove(timelineSource);
                    existing.Dispose();
                }

                var state = MonitorIccStates.GetValue(
                    timelineSource,
                    _ => new MonitorIccSdrMonitorIccTransformState(devices, deviceContext, profile,
                        sourceProfile, appearancePlan, frameBounds, requiresFloat32));
                state.Attach(input);
                LogOnce($"monitor-active|{WindowsDisplayTargetResourceOwner.DiagnosticKey(timelineSource)}|{profileGenerationKey}|{sourceProfile}|{appearancePlan?.GenerationKey}|{frameBounds.Width}x{frameBounds.Height}", new
                {
                    timestamp = DateTimeOffset.Now,
                    plugin = "YMM4ColorManagementPlugin.Preview.ColorManagement",
                    kind = "standard-draw-monitor-icc",
                    status = "active",
                    action = sourceProfile == MonitorIccSdrMonitorSourceProfile.LinearBt2020
                        ? "linear-bt2020-to-monitor-icc-direct"
                        : sourceProfile == MonitorIccSdrMonitorSourceProfile.LinearBt709
                            ? "project-linear-bt709-to-monitor-icc-direct"
                        : "srgb-to-monitor-icc",
                    profilePath,
                    profileGenerationKey,
                    frameCropPrecision = state.FrameCropPrecision,
                    intermediatePrecision = state.IntermediatePrecision.ToString(),
                    colorManagementQuality = state.ColorManagementQuality.ToString(),
                    sourceProfile = sourceProfile.ToString(),
                    projectAppearance = appearancePlan?.ApplyPixels == true ? "clip-only" : "identity",
                    projectOutputGamut = appearancePlan?.OutputGamut.ToString(),
                    projectSdrWhiteScale = appearancePlan?.SceneWhiteScale,
                    projectSdrWhiteNits = appearancePlan?.ProjectSdrWhiteNits,
                    previewDeliveryBackend = appearancePlan?.Backend,
                    previewDeliveryReason = appearancePlan?.Reason,
                    compositeFingerprint = appearancePlan?.CompositeFingerprint,
                    frameWidth = frameBounds.Width,
                    frameHeight = frameBounds.Height,
                    cropLeft = TimelineFrameBoundsResolver.DeliveryCrop(frameBounds).X,
                    cropTop = TimelineFrameBoundsResolver.DeliveryCrop(frameBounds).Y,
                    cropRight = TimelineFrameBoundsResolver.DeliveryCrop(frameBounds).Z,
                    cropBottom = TimelineFrameBoundsResolver.DeliveryCrop(frameBounds).W,
                    cropCoordinateSpace = "display-pixel-aligned",
                    cropBorderMode = "Hard",
                    ownership = "timeline-source-persistent-state",
                });
                return state.Output;
            }
            catch (Exception ex)
            {
                if (MonitorIccStates.TryGetValue(timelineSource, out var failedState))
                {
                    MonitorIccStates.Remove(timelineSource);
                    failedState.Dispose();
                }
                LogOnce($"monitor-error|{WindowsDisplayTargetResourceOwner.DiagnosticKey(timelineSource)}|{sourceProfile}|{ex.GetType().FullName}", new
                {
                    timestamp = DateTimeOffset.Now,
                    plugin = "YMM4ColorManagementPlugin.Preview.ColorManagement",
                    kind = "standard-draw-monitor-icc",
                    status = "error-fallback-srgb",
                    sourceProfile = sourceProfile.ToString(),
                    errorType = ex.GetType().Name,
                    error = ex.Message,
                });
                return null;
            }
        }

        private sealed class DirectPlanState
        {
            public bool CreationFailed
            {
                get; set;
            }

            public string? FailedGeneration
            {
                get; set;
            }
        }

    }
}
