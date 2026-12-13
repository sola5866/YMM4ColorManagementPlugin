using YMM4ColorManagementPlugin.Preview.Rendering;
using YMM4ColorManagementPlugin.Preview.Diagnostics;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using System.Numerics;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YMM4ColorManagementPlugin.Preview.DisplayState;
using YMM4ColorManagementPlugin.Rendering.DirectX;
namespace YMM4ColorManagementPlugin.Preview.Presentation
{
    internal sealed partial class WindowsPreviewOwner
    {
        [ThreadStatic] private static NativeFrame? nativeFrame;
        internal sealed class NativeFrame(IGraphicsDevicesAndContext devices)
        {
            internal readonly IGraphicsDevicesAndContext Devices = devices;
            internal ControllerShadowResources? Shadow;
        }
        internal static void DrawShadow(ID2D1DeviceContext6 dc, ID2D1Bitmap1 target,
            ID2D1Image shadow, Vector2 offset, InterpolationMode interpolation)
        {
            var frame = nativeFrame ?? throw new InvalidOperationException("FP16 shadow has no admitted display frame.");
            frame.Shadow ??= new ControllerShadowResources(frame.Devices, target);
            frame.Shadow.Draw(dc, target, shadow, offset, interpolation);
        }
        internal static bool PrepareUpdated(IExternalColorDrawScope scope, IGraphicsDevicesAndContext devices,
            object player, out NativeManagedDraw draw)
        {
            draw = default;
            var frame = scope.Timeline;
            var owner = Current;
            if (owner is null)
            {
                return false;
            }

            var use = owner.Enter(false);
            if (use is null)
            {
                return false;
            }

            var transferred = false;
            try
            {
                lock (owner.gate)
                {
                    if (!owner.committed)
                    {
                        return false;
                    }
                }

                var target = owner.NativeTargets.TryGetTarget(player)
                    ?? throw new InvalidOperationException("Native display target absent.");
                var binding = NativeDisplayTargets.Get(target);
                if (binding is null || !ReferenceEquals(binding.Owner, owner) || binding.Actual is null)
                {
                    throw new InvalidOperationException("Native target was not constructed by this display owner.");
                }

                var observedRevision = Volatile.Read(ref owner.observationRevision);
                // 共用 Draw がフレームを受け付ける前に確定した表示条件を使う。
                var decision = binding.Decision;
                var preferences = binding.Preferences;
                var feature = preferences.FeatureSnapshot;
                var colorDisabled = !feature.Preferences.ColorDisplayEnabled;
                var presentation = ManagedPresentationPolicy.Decide(!colorDisabled, decision.IsAvailable,
                    decision.Snapshot.ActiveMode == PreviewDisplayModeKind.Unknown,
                    decision.NativePixelFormat() == binding.Actual.PixelFormat && decision.NativeColorSpace() == binding.Actual.ColorSpace,
                    decision.RequiresScRgb, hasNativeFrame: true);
                if (presentation.RestoreStock)
                {
                    // Windows の観測が不足または矛盾しているときは、ネイティブ描画先が壊れたとは判定できない。
                    // ウィンドウの監視を維持し、その間はホストが標準 SDR の提示条件を決める。
                    lock (owner.gate)
                    {
                        if (owner.failures.Count != 0 || owner.unconfirmed.Count != 0)
                        {
                            throw new InvalidOperationException("Display observation unavailable after an owner failure: " + decision.Reason);
                        }
                    }

                    try
                    {
                        if (!binding.ForceStock)
                        {
                            NativeDisplayTargets.RestoreStock(target);
                        }
                    }
                    catch (Exception restoration) { owner.Fail(restoration); throw; }
                    if (colorDisabled && !binding.FeatureSuspended)
                    {
                        WindowsProbeLog.Shutdown("display-feature-disabled-stock-restored", owner, $"FeatureRevision={feature.Revision}; TargetGeneration={binding.Actual?.TargetGeneration}.");
                    }

                    if (!colorDisabled && !binding.ObservationSuspended)
                    {
                        var snapshot = decision.Snapshot;
                        WindowsProbeLog.Shutdown("display-observation-unavailable-stock-restored", owner,
                            $"Reason={decision.Reason}; ActiveColorMode={snapshot.ActiveColorMode}; AdvancedColorSupported={snapshot.AdvancedColorSupported}; AdvancedColorActive={snapshot.AdvancedColorActive}; HdrSupported={snapshot.HdrSupported}; WideColorSupported={snapshot.WideColorSupported}; Generation={snapshot.GenerationKey}; ObservationRevision={observedRevision}.");
                    }
                    binding.ObservationSuspended = !colorDisabled;
                    binding.FeatureSuspended = colorDisabled;

                    return false;
                }
                if (decision.IsAvailable)
                {
                    binding.ForceStock = false;
                }

                if (presentation.Recreate)
                {
                    NativeDisplayTargets.Recreate(target);
                }

                var actual = NativeDisplayTargets.InspectActual(target);
                if (!actual.GpuRetirementSupported)
                {
                    throw new NotSupportedException("Actual target queue cannot retire display frames.");
                }

                var descriptor = WindowsManagedPreviewTargetDescriptor.From(decision, actual);
                if (!descriptor.TargetContractReady)
                {
                    var factoryCurrent = owner.NativeTargets.ReadFactoryCurrent(target);
                    var rejection = new InvalidOperationException($"Display target unavailable. Route={decision.Route}; Reason={decision.Reason}; Available={decision.IsAvailable}; FactoryCurrent={factoryCurrent}; PixelFormat={actual.PixelFormat}; ColorSpace={actual.ColorSpace}; RequestedPixelFormat={decision.NativePixelFormat()}; RequestedColorSpace={decision.NativeColorSpace()}; ColorSpaceTagged={actual.ColorSpaceTagged}; TargetGeneration={actual.TargetGeneration}.");
                    lock (owner.gate)
                    {
                        if (owner.failures.Count != 0 || owner.unconfirmed.Count != 0)
                        {
                            throw rejection;
                        }
                    }
                    // この呼び出しでは、表示用の GPU 処理はまだ始まっていない。
                    // 所有スレッド上で標準描画先への復元を確認できた場合に限り、ホストの標準 SDR 提示へ進める。
                    try
                    {
                        NativeDisplayTargets.RestoreStock(target);
                        owner.Forget(target);
                    }
                    catch (Exception restoration)
                    {
                        restoration.Data["Rejected display target"] = rejection.Message;
                        owner.Fail(restoration);
                        throw;
                    }
                    WindowsProbeLog.Shutdown("display-target-unavailable-stock-restored", owner, rejection.Message);
                    owner.Revoke();
                    return false;
                }
                var drawDirectly = presentation.DrawNativeGraph;
                if (frame.ProjectHdrPeakNits is not { } peak || frame.Graph.ImageInfo.Precision != DrawPrecision.Float32)
                {
                    throw new NotSupportedException("The completed frame does not declare FP32 working RGB and project peak luminance.");
                }

                var context = new ManagedPreviewFrameFacts(frame.ProjectOutputProfile, frame.ProjectSdrWhiteNits, peak,
                    true, frame.MustNotReExpand, frame.ContentFingerprint, frame.ContentPeakNits ?? 0, true, true, true,
                    frame.Width, frame.Height);
                void Confirm()
                {
                    Volatile.Write(ref binding.Confirmation, new NativeDisplayTargets.DisplayConfirmation(frame.Graph.UpdateId, frame.Position,
                        decision.Generation, preferences.Generation, actual.TargetGeneration, observedRevision, feature.Revision));

                    if (binding.FeatureSuspended)
                    {
                        binding.FeatureSuspended = false;
                        WindowsProbeLog.Shutdown("display-feature-enabled", owner, $"FeatureRevision={feature.Revision}; Route={decision.Route}; TargetGeneration={actual.TargetGeneration}; Frame={frame.Graph.UpdateId}.");
                    }
                    if (binding.ObservationSuspended)
                    {
                        binding.ObservationSuspended = false;
                        WindowsProbeLog.Shutdown("display-observation-recovered", owner, $"Route={decision.Route}; Reason={decision.Reason}; TargetGeneration={actual.TargetGeneration}; Frame={frame.Graph.UpdateId}; Generation={decision.Generation}.");
                    }
                }

                transferred = true;
                draw = owner.PrepareNativeManagedDraw(scope, devices, binding, target, descriptor, context,
                    preferences.ToneSnapshot, drawDirectly, use, Confirm);
                return true;
            }
            finally
            {
                if (!transferred)
                {
                    use.Dispose();
                }
            }
        }
    }
}
