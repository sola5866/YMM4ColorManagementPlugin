using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.FrameInputs;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Presentation;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Rendering;
using System.Collections.Concurrent;
using YMM4ColorManagementPlugin.Preview.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using YukkuriMovieMaker.Commons;
using YMM4ColorManagementPlugin.Preview.Planning.ScRgb;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Rendering.ScRgb
{
    internal static class WindowsManagedPreviewTransform
    {
        private static readonly ConditionalWeakTable<object, TransformState<Crop, WindowsManagedPreviewShader, ID2D1Image>> States = new();
        private static readonly ConcurrentDictionary<string, byte> LoggedEvents = new(StringComparer.Ordinal);

        public static bool TryTransform(
            object timelineSource,
            ID2D1Image nativeOutput,
            object graphicsDevices,
            WindowsManagedPreviewTargetDiagnosticSnapshot target,
            WindowsManagedPreviewDeliveryPlan plan,
            PreviewToneMappingState toneMappingSettings,
            TimelineFrameBounds frameBounds,
            out ID2D1Image output, bool requiresFloat32 = false)
        {
            output = nativeOutput;
            var performanceStarted = WindowsDisplayPerformanceDiagnostics.StartTimestamp();
            var performanceSucceeded = false;
            try
            {
                var devices = graphicsDevices as IGraphicsDevicesAndContext;
                if (devices is null)
                {
                    LogPlan(timelineSource, target, null, toneMappingSettings, "inactive", "timeline-devices-field-unavailable");
                    return false;
                }

                if (!frameBounds.IsValid)
                {
                    LogPlan(timelineSource, target, null, toneMappingSettings, "inactive", "timeline-frame-bounds-invalid");
                    return false;
                }

                if (!plan.ApplyPixels && !plan.ClearOutput)
                {
                    Dispose(timelineSource);
                    LogPlan(timelineSource, target, plan, toneMappingSettings, "inactive", plan.Reason);
                    return false;
                }

                var precisionGeneration = target.GenerationKey + (requiresFloat32 ? "/rgb32" : "/legacy");
                if (!States.TryGetValue(timelineSource, out var state)
                    || !state.Matches(plan, frameBounds, devices.DeviceContext.NativePointer, precisionGeneration))
                {
                    WindowsDisplayPerformanceDiagnostics.RecordInstant("transform-cache-miss");
                    Dispose(timelineSource);
                    var createStarted = WindowsDisplayPerformanceDiagnostics.StartTimestamp();
                    var createSucceeded = false;
                    try
                    {
                        state = new TransformState<Crop, WindowsManagedPreviewShader, ID2D1Image>(
                            plan, frameBounds,
                            () => new Crop(devices.DeviceContext),
                            (crop, bounds) => { crop.Rectangle = TimelineFrameBoundsResolver.DeliveryCrop(bounds); if (requiresFloat32) { WindowsD2D1FloatPrecision.RequireFloat32(crop, devices.DeviceContext); } },
                            static crop => crop.BorderMode = BorderMode.Hard,
                            static crop => crop.Output,
                            () => new WindowsManagedPreviewShader(devices),
                            static (shader, value) => shader.Configure(value),
                            static shader => shader.Output,
                            static (crop, input) => crop.SetInput(0, input, true),
                            static (shader, input) => shader.SetInput(0, input, true),
                            devices.DeviceContext.NativePointer, precisionGeneration,
                            initializeShader: shader =>
                            {
                                if (requiresFloat32)
                                {
                                    WindowsD2D1FloatPrecision.RequireFloat32(shader, devices.DeviceContext);
                                }
                            });
                        createSucceeded = true;
                    }
                    finally
                    {
                        WindowsDisplayPerformanceDiagnostics.Record(
                            "transform-resource-create",
                            createStarted,
                            createSucceeded);
                    }
                    States.Add(timelineSource, state);
                }
                else
                {
                    WindowsDisplayPerformanceDiagnostics.RecordInstant("transform-cache-hit");
                }

                state.Configure(plan, frameBounds);
                state.Attach(nativeOutput);
                output = state.Output;
                LogPlan(timelineSource, target, plan, toneMappingSettings, plan.ClearOutput ? "clear" : "active", plan.Reason);
                performanceSucceeded = true;
                return true;
            }
            catch (Exception ex)
            {
                return HandleFailure(RuntimeHelpers.GetHashCode(timelineSource), target.GenerationKey,
                    ex, () => Dispose(timelineSource), LogOnce);
            }
            finally
            {
                WindowsDisplayPerformanceDiagnostics.Record(
                    "transform-total",
                    performanceStarted,
                    performanceSucceeded);
            }
        }

        internal static bool HandleFailure(
            int ownerIdentity, string targetGeneration, Exception failure,
            Action cleanup, Action<string, object> log)
        {
            var cleanupFailed = false;
            try
            {
                cleanup();
            }
            catch (Exception cleanupFailure)
            {
                cleanupFailed = true;
                failure = new AggregateException("Windows managed transform and cleanup failed.", failure, cleanupFailure);
            }
            // 画素変換の失敗と資源の後片付けの失敗は別々に記録する。
            // どちらも AggregateException であっても、後から判明した後片付けの失敗を残す。
            log($"error|{ownerIdentity}|{targetGeneration}|{failure.GetType().FullName}|cleanup={cleanupFailed}", new
            {
                timestamp = DateTimeOffset.Now,
                plugin = "YMM4ColorManagementPlugin.Preview.ColorManagement",
                kind = "windows-managed-preview-delivery",
                status = "error",
                targetGeneration,
                errorType = failure.GetType().Name,
                error = failure.ToString(),
            });
            return false;
        }

        public static void Dispose(object timelineSource)
        {
            if (!States.TryGetValue(timelineSource, out var state))
            {
                return;
            }

            States.Remove(timelineSource);
            try
            {
                state.Dispose();
            }
            catch { PreviewNativeIsolation.Retain(state.TakeNativeResources()); throw; }
        }

        internal static SharpGen.Runtime.ComObject[] TakeNativeResources(object owner)
        {
            if (!States.TryGetValue(owner, out var state))
            {
                return [];
            }

            States.Remove(owner);
            return state.TakeNativeResources();
        }

        public static void DetachInput(object resourceOwner)
        {
            if (States.TryGetValue(resourceOwner, out var state))
            {
                state.DetachInput();
            }
        }

        private static void LogPlan(
            object timelineSource,
            WindowsManagedPreviewTargetDiagnosticSnapshot target,
            WindowsManagedPreviewDeliveryPlan? plan,
            PreviewToneMappingState toneMappingSettings,
            string status,
            string reason)
        {
            if (LoggedEvents.TryAdd($"plan|{WindowsDisplayTargetResourceOwner.DiagnosticKey(timelineSource)}|{target.GenerationKey}|{plan?.GenerationKey}|{status}|{reason}", 0))
            {
                WindowsPipelineDiagnosticLog.Write(new
                {
                    timestamp = DateTimeOffset.Now,
                    plugin = "YMM4ColorManagementPlugin.Preview.ColorManagement",
                    kind = "windows-managed-preview-delivery",
                    status,
                    previewDisplayMode = target.DisplayMode,
                    activeRoute = target.ActiveRoute,
                    deliveryBackend = "WindowsManagedFp16",
                    outputGamut = plan?.ProjectOutputGamut.ToString(),
                    deliveryKind = plan?.DeliveryKind.ToString(),
                    projectDynamicRange = plan?.ProjectDynamicRange.ToString(),
                    preserveExtendedScRgb = plan?.PreserveExtendedScRgb,
                    maxSceneValue = plan?.MaxSceneValue,
                    inputMaxSceneValue = plan?.InputMaxSceneValue,
                    whiteScale = plan?.ScRgbScale,
                    toneMappingStatus = plan?.ToneMapping.Apply == true ? "active" : "inactive",
                    toneMappingEnabled = toneMappingSettings.IsActive,
                    toneMappingAlgorithm = toneMappingSettings.Algorithm.ToString(),
                    toneMappingOperator = plan?.ToneMapping.OperatorId,
                    toneMappingSourcePeakNits = plan?.ToneMapping.SourcePeakNits,
                    toneMappingTargetPeakNits = plan?.ToneMapping.TargetPeakNits,
                    toneMappingKneeStart = plan?.ToneMapping.Parameters.KneeStart,
                    toneMappingReason = plan?.ToneMapping.Reason,
                    projectSdrWhiteNits = plan?.ProjectSdrWhiteNits,
                    projectHdrPeakNits = plan?.ProjectHdrPeakNits,
                    osSdrWhiteNits = plan?.OsSdrWhiteNits,
                    displayMinLuminanceNits = plan?.DisplayMinLuminanceNits,
                    displayMaxLuminanceNits = plan?.DisplayMaxLuminanceNits,
                    displayMaxFullFrameLuminanceNits = plan?.DisplayMaxFullFrameLuminanceNits,
                    clearOutput = plan?.ClearOutput,
                    iccApplied = false,
                    transferApplied = "none-linear",
                    swapChainFormat = target.SwapChainFormat,
                    requestedColorSpace = "RgbFullG10NoneP709",
                    colorSpaceTagged = target.ColorSpaceTagged,
                    acmDeliveryReady = target.AcmDeliveryReady,
                    hdrDeliveryReady = target.HdrDeliveryReady,
                    targetGeneration = target.GenerationKey,
                    deliveryGeneration = plan?.GenerationKey,
                    reason,
                });
            }

            if (plan is not null)
            {
                if (LoggedEvents.TryAdd($"tone-map|{WindowsDisplayTargetResourceOwner.DiagnosticKey(timelineSource)}|{plan.ToneMapping.GenerationKey}", 0))
                {
                    WindowsPipelineDiagnosticLog.Write(new
                    {
                        timestamp = DateTimeOffset.Now,
                        plugin = "YMM4ColorManagementPlugin.Preview.ColorManagement",
                        kind = "preview-tone-mapping-plan",
                        status = plan.ToneMapping.Apply ? "active" : "inactive",
                        enabled = toneMappingSettings.IsActive,
                        method = toneMappingSettings.Method,
                        settingsGeneration = toneMappingSettings.Generation,
                        displayPeakLuminanceNits = toneMappingSettings.DisplayPeakLuminanceNits,
                        rawMonitorMaxLuminanceNits = target.RawMonitorMaxLuminanceNits,
                        rawMonitorMaxFullFrameLuminanceNits = target.RawMonitorMaxFullFrameLuminanceNits,
                        sourcePeakNits = plan.ToneMapping.SourcePeakNits,
                        resolvedTargetPeakNits = plan.ToneMapping.TargetPeakNits,
                        kneeStart = plan.ToneMapping.Parameters.KneeStart,
                        toneMappingOperator = plan.ToneMapping.OperatorId,
                        displayMode = target.DisplayMode,
                        activeRoute = target.ActiveRoute,
                        targetGeneration = target.GenerationKey,
                        deliveryGeneration = plan.GenerationKey,
                        fallbackReason = plan.ToneMapping.Reason,
                        previewOwnerIdentity = WindowsDisplayTargetResourceOwner.DiagnosticKey(timelineSource),
                    });
                }
            }
        }

        private static void LogOnce(string key, object entry)
        {
            if (LoggedEvents.TryAdd(key, 0))
            {
                WindowsPipelineDiagnosticLog.Write(entry);
            }
        }

        // 同じ資源所有の実装をネイティブ実行と失敗注入の試験で使う。
        // 生成関数から正常に返った資源を引き取る。戻る前の失敗では生成側が後片付けする。
        internal sealed class TransformState<TCrop, TShader, TImage> : IDisposable
            where TCrop : class, IDisposable
            where TShader : class, IDisposable
            where TImage : class, IDisposable
        {
            private readonly TCrop? frameCrop;
            private readonly TImage? frameCropOutput;
            private readonly TShader? shader;
            private readonly TImage? output;
            private readonly Action<TCrop, TimelineFrameBounds> setBounds;
            private readonly Action<TShader, WindowsManagedPreviewDeliveryPlan> configureShader;
            private readonly Action<TCrop, TImage?> setCropInput;
            private readonly Action<TShader, TImage?> setShaderInput;
            private readonly nint resourceContext;
            private readonly string targetGeneration;
            private TimelineFrameBounds frameBounds;
            private int disposed;
            private int nativeTransferred;

            internal TransformState(
                WindowsManagedPreviewDeliveryPlan plan,
                TimelineFrameBounds frameBounds,
                Func<TCrop> createCrop,
                Action<TCrop, TimelineFrameBounds> setBounds,
                Action<TCrop> initializeCrop,
                Func<TCrop, TImage> getCropOutput,
                Func<TShader> createShader,
                Action<TShader, WindowsManagedPreviewDeliveryPlan> configureShader,
                Func<TShader, TImage> getOutput,
                Action<TCrop, TImage?> setCropInput,
                Action<TShader, TImage?> setShaderInput,
                nint resourceContext = default,
                string targetGeneration = "",
                Action<TShader>? initializeShader = null)
            {
                this.frameBounds = frameBounds;
                this.setBounds = setBounds;
                this.configureShader = configureShader;
                this.setCropInput = setCropInput;
                this.setShaderInput = setShaderInput;
                this.resourceContext = resourceContext;
                this.targetGeneration = targetGeneration;
                try
                {
                    // 安全に後片付けできるよう、プロパティを設定する前に Crop の参照を保持する。
                    // オブジェクト初期化子の設定中に例外が起きると、代入が行われず後片付けできなくなる。
                    frameCrop = createCrop() ?? throw new InvalidOperationException("Managed crop creation returned null.");
                    setBounds(frameCrop, frameBounds);
                    initializeCrop(frameCrop);
                    frameCropOutput = getCropOutput(frameCrop) ?? throw new InvalidOperationException("Managed crop output creation returned null.");
                    shader = createShader() ?? throw new InvalidOperationException("Managed shader creation returned null.");
                    initializeShader?.Invoke(shader);
                    configureShader(shader, plan);
                    output = getOutput(shader) ?? throw new InvalidOperationException("Managed output creation returned null.");
                    setShaderInput(shader, frameCropOutput);
                }
                catch (Exception initializationFailure)
                {
                    try
                    {
                        Dispose();
                    }
                    catch (Exception cleanupFailure)
                    {
                        throw new AggregateException(
                            "Managed transform initialization and rollback failed.",
                            initializationFailure, cleanupFailure);
                    }
                    throw;
                }
            }

            public TImage Output => output!;

            // フレームや内容の世代が変わっても、描画グラフの資源を使い回せる条件は変わらない。
            // グラフを再利用する場合も Configure は現在の色変換計画を適用する。
            public bool Matches(WindowsManagedPreviewDeliveryPlan plan, TimelineFrameBounds candidateFrameBounds,
                nint candidateContext = default, string candidateTargetGeneration = "") =>
                Volatile.Read(ref disposed) == 0
                && resourceContext == candidateContext
                && string.Equals(targetGeneration, candidateTargetGeneration, StringComparison.Ordinal)
                && frameBounds == candidateFrameBounds;

            public void Configure(WindowsManagedPreviewDeliveryPlan plan, TimelineFrameBounds newFrameBounds)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
                if (frameBounds != newFrameBounds)
                {
                    setBounds(frameCrop!, newFrameBounds);
                    frameBounds = newFrameBounds;
                }
                configureShader(shader!, plan);
            }

            public void Attach(TImage input)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
                if (!ReferenceEquals(input, frameCropOutput) && !ReferenceEquals(input, output))
                {
                    setCropInput(frameCrop!, input);
                }
            }

            public void DetachInput()
            {
                if (Volatile.Read(ref disposed) == 0)
                {
                    setCropInput(frameCrop!, null);
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                {
                    return;
                }

                List<Exception>? failures = null;
                void Attempt(Action release)
                {
                    try
                    {
                        release();
                    }
                    catch (Exception ex) { (failures ??= []).Add(ex); }
                }
                if (frameCrop is not null)
                {
                    Attempt(() => setCropInput(frameCrop, null));
                }

                if (shader is not null)
                {
                    Attempt(() => setShaderInput(shader, null));
                }

                if (output is not null)
                {
                    Attempt(output.Dispose);
                }

                if (shader is not null)
                {
                    Attempt(shader.Dispose);
                }

                if (frameCropOutput is not null)
                {
                    Attempt(frameCropOutput.Dispose);
                }

                if (frameCrop is not null)
                {
                    Attempt(frameCrop.Dispose);
                }

                if (failures is not null)
                {
                    PreviewNativeIsolation.Retain(TakeNativeResources());
                }

                if (failures?.Count == 1)
                {
                    ExceptionDispatchInfo.Capture(failures[0]).Throw();
                }

                if (failures?.Count > 1)
                {
                    throw new AggregateException("Managed transform cleanup failed.", failures);
                }
            }

            internal SharpGen.Runtime.ComObject[] TakeNativeResources()
            {
                if (Interlocked.Exchange(ref nativeTransferred, 1) != 0)
                {
                    return [];
                }

                Interlocked.Exchange(ref disposed, 1);
                return new IDisposable?[] { output, shader, frameCropOutput, frameCrop }
                    .OfType<SharpGen.Runtime.ComObject>()
                    .Where(static value => value.NativePointer != 0).ToArray();
            }
        }
    }
}
