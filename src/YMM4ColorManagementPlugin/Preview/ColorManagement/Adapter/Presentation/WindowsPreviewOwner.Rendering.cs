using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Draw;
using YMM4ColorManagementPlugin.Preview.Diagnostics;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using System.Diagnostics;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter;
using YMM4ColorManagementPlugin.Preview.Presentation;
using System.Numerics;
using System.Runtime.ExceptionServices;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation;
using YukkuriMovieMaker.Commons;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Delivery;
using YMM4ColorManagementPlugin.Preview.DisplayState;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Rendering;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;
namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Presentation
{
    internal sealed partial class WindowsPreviewOwner
    {
        [ThreadStatic] private static NativeFrame? nativeFrame;
        internal static Action? BeforeGpuPollForTests
        {
            get; set;
        }
        internal static Action? BeforeConsumerGpuPollForTests
        {
            get; set;
        }
        internal static Action? BeforeConfirmationForTests
        {
            get; set;
        }
        internal static bool HasNativeFrameForTests => nativeFrame is not null;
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
        internal static bool PrepareUpdated(UpdatedTimelineDrawFrame updated, IGraphicsDevicesAndContext devices, object player,
            IColorGraphicsSession session, FrameLease image, Action<ID2D1Image, Action, Action> publish) =>
            Prepare(updated.Frame.Info.Frame.Source, null, updated.Frame, updated.Canvas, null, devices, player, publish,
                updated: updated, typedSession: session, typedInput: image);

        internal static bool Prepare(HostObjectId source, ICompositeFramePresenter? presenter,
            CompositeFrameInfo frame, TimelineFrameBounds bounds, object? nativeIdentity,
            IGraphicsDevicesAndContext devices, object player, Action<ID2D1Image, Action, Action> publish,
            DirectXCompositeFrameAcquire? nativeAcquire = null, UpdatedTimelineDrawFrame? updated = null,
            IColorGraphicsSession? typedSession = null, FrameLease? typedInput = null)
        {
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
            IDisposable? nativeAdmission = null;
            try
            {
                if (nativeAcquire is not null)
                {
                    nativeAdmission = (owner.activation?.Presenter as YMM4ColorManagementPlugin.PluginApi.Preview.IPreviewNativeDrawAdmission)?.TryEnterNativeDraw()
                        ?? throw new InvalidOperationException("Native display owner admission is closed.");
                }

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

                var identity = nativeIdentity as DirectXFrameIdentityOwner;
                if (updated is null && identity is null)
                {
                    throw new InvalidOperationException("Rendering-issued context required.");
                }

                var usesNativeDraw = updated is not null || nativeAcquire is not null;
                Volatile.Write(ref binding.Confirmation, null);
                var observedRevision = Volatile.Read(ref owner.observationRevision);
                // 共用 Draw がフレームを受け付ける前に確定した表示条件を使う。
                var decision = binding.Decision;
                var connection = owner.snapshots as PreviewDisplayObservations
                    ?? throw new InvalidOperationException("Preview has no display observation connection.");
                var preferences = binding.Preferences;
                var feature = preferences.FeatureSnapshot;
                var colorDisabled = !feature.Preferences.ColorDisplayEnabled;
                var decidePresentation = connection.DecidePresentation ?? ManagedPresentationPolicy.Decide;
                var presentation = decidePresentation(!colorDisabled, decision.IsAvailable,
                    decision.Snapshot.ActiveMode == PreviewDisplayModeKind.Unknown,
                    decision.NativePixelFormat() == binding.Actual.PixelFormat && decision.NativeColorSpace() == binding.Actual.ColorSpace,
                    decision.RequiresScRgb, usesNativeDraw);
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
                var policy = owner.host.Preview?.GetPolicy() ?? new YMM4ColorManagementPlugin.PluginApi.Preview.PreviewGlobalPolicy
                {
                    ManagedPipelineEnabled = true,
                    AppearanceEnabled = true,
                    MonitorIccEnabled = true,
                    DirectWideGamutEnabled = true,
                    ToneMapping = preferences.ToneSnapshot,
                };
                var context = WindowsCompositeFrameContext.Create(frame, preferences.ToneSnapshot, policy);
                var frameResources = binding.TakeResources(devices, bounds.Width, bounds.Height, actual.TargetGeneration, frame.Info.Frame.Source);
                var resourceOwner = frameResources.Owner;
                DirectXPreviewSubmission? submission = null;
                var native = frameResources.Native;
                bool closed = false, frameEntered = false;
                var thread = Environment.CurrentManagedThreadId;
                void Poll(Func<CompositeFrameStatus> poll, string phase)
                {
                    var watch = Stopwatch.StartNew();
                    CompositeFrameStatus status;
                    while ((status = poll()) == CompositeFrameStatus.Busy)
                    {
                        if (watch.Elapsed > TimeSpan.FromSeconds(10))
                        {
                            throw new TimeoutException("Display " + phase + " GPU proof pending.");
                        }

                        Thread.Yield();
                    }
                    if (status != CompositeFrameStatus.Success)
                    {
                        throw new InvalidOperationException("Display " + phase + " GPU proof failed: " + status);
                    }
                }
                void Finish(bool successful)
                {
                    if (closed)
                    {
                        return;
                    }

                    if (thread != Environment.CurrentManagedThreadId)
                    {
                        throw new InvalidOperationException("Display Draw lease changed thread.");
                    }

                    closed = true;
                    Exception? primary = null;
                    var gpuSafe = false;
                    var isolationSafe = false;
                    try
                    {
                        if (successful)
                        {
                            try
                            {
                                if (usesNativeDraw)
                                {
                                    BeforeGpuPollForTests?.Invoke();
                                }

                                BeforeConsumerGpuPollForTests?.Invoke();
                                Poll(submission!.CompleteConsumer, "consumer");
                                gpuSafe = true;
                            }
                            catch (Exception error) { primary = error; gpuSafe = submission!.ConsumerCompleted; }
                        }
                        if (frameEntered && ReferenceEquals(nativeFrame, native))
                        {
                            nativeFrame = null;
                        }
                        // SDK の Draw が中断した場合は、直接描画グラフへの参照が残ることがある。
                        if (usesNativeDraw && (!drawDirectly || gpuSafe))
                        {
                            frameResources.EndFrame(ref primary);
                        }

                        FrameResources.Cleanup(() => WindowsPreviewApiContext.Remove(resourceOwner), ref primary);
                        if (gpuSafe)
                        {
                            binding.ReturnCompletedResources(frameResources, ref primary);
                        }
                        else
                        {
                            FrameResources.Cleanup(() => submission?.Dispose(), ref primary);
                            isolationSafe = frameResources.IsolateAfterFailedProof(ref primary);
                        }
                        if (primary is not null)
                        {
                            if (!gpuSafe && !isolationSafe)
                            {
                                owner.RetainUnconfirmed(frameResources.Base, resourceOwner, native.Shadow);
                            }

                            owner.Fail(primary);
                            ExceptionDispatchInfo.Capture(primary).Throw();
                        }
                        if (successful)
                        {
                            BeforeConfirmationForTests?.Invoke();
                            Volatile.Write(ref binding.Confirmation, new NativeDisplayTargets.DisplayConfirmation(frame.Info.Frame, decision.Generation, context.ToneMapping.Generation, actual.TargetGeneration, observedRevision, feature.Revision));

                            if (binding.FeatureSuspended)
                            {
                                binding.FeatureSuspended = false;
                                WindowsProbeLog.Shutdown("display-feature-enabled", owner, $"FeatureRevision={feature.Revision}; Route={decision.Route}; TargetGeneration={actual.TargetGeneration}; Frame={frame.Info.Frame}.");
                            }
                            if (binding.ObservationSuspended)
                            {
                                binding.ObservationSuspended = false;
                                WindowsProbeLog.Shutdown("display-observation-recovered", owner, $"Route={decision.Route}; Reason={decision.Reason}; TargetGeneration={actual.TargetGeneration}; ObservationRevision={observedRevision}; Frame={frame.Info.Frame}; Generation={decision.Generation}.");
                            }
                        }
                    }
                    catch (Exception error) { owner.Fail(error); throw; }
                    finally { try { nativeAdmission?.Dispose(); } finally { use.Dispose(); } }
                }
                transferred = true; // 準備の途中で失敗した場合も、所有者の利用権は以降 Finish が返す。
                try
                {
                    if (nativeFrame is not null)
                    {
                        throw new InvalidOperationException("Display frame reentered.");
                    }

                    nativeFrame = native;
                    frameEntered = true;
                    var transform = frameResources.BeginFrame(context);
                    WindowsPreviewApiContext.Set(resourceOwner, context, transform);
                    var format = descriptor.IsFp16 ? PixelFormat.Rgba16Float : PixelFormat.Bgra8Unorm;
                    var surfaces = frameResources.Surfaces ??= new(devices.DeviceContext, bounds.Width, bounds.Height, format, allocateTarget: !drawDirectly);
                    void Encode(ID2D1Image input, Action<ID2D1Image> consume) => consume(WindowsDisplayOutputAdapter.Transform(resourceOwner, input, target, devices, descriptor, frame.Info, bounds));
                    var result = updated is not null
                        ? DirectXPreviewSubmission.TryPrepareTyped(updated, typedSession!, typedInput!, devices.DeviceContext, format,
                            Encode, out submission, surfaces, drawDirectly)
                        : nativeAcquire is not null
                            ? DirectXPreviewSubmission.TryPrepareNative(nativeAcquire, frame, bounds, identity!, devices.DeviceContext, format, Encode, out submission, surfaces, drawDirectly)
                            : DirectXPreviewSubmission.TryPrepare(presenter!, source, frame, bounds, identity!, devices.DeviceContext, format, Encode, out submission, surfaces);
                    if (result != CompositeFrameStatus.Success || submission is null)
                    {
                        throw new InvalidOperationException("Display submission rejected: " + result);
                    }

                    if (!usesNativeDraw)
                    {
                        BeforeGpuPollForTests?.Invoke();
                        Poll(submission.Poll, "producer");
                        Exception? detachFailure = null;
                        frameResources.EndFrame(ref detachFailure);
                        if (detachFailure is not null)
                        {
                            ExceptionDispatchInfo.Capture(detachFailure).Throw();
                        }
                    }
                }
                catch (Exception primary)
                {
                    owner.Fail(primary);
                    try
                    {
                        Finish(false);
                    }
                    catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                    throw;
                }
                try
                {
                    publish(usesNativeDraw ? submission!.QueuedNativeOutput : submission!.PreparedOutput, () => Finish(true), () => Finish(false));
                    transferred = true;
                }
                catch (Exception primary) { try { Finish(false); } catch (Exception cleanup) { throw new AggregateException(primary, cleanup); } throw; }
                return true;
            }
            finally
            {
                if (!transferred)
                {
                    try
                    {
                        nativeAdmission?.Dispose();
                    }
                    finally { use.Dispose(); }
                }
            }
        }
    }
}
