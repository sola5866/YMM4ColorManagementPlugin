using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using SourceColorResolution = YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning.SourceColorResolution;
using Vortice.Direct2D1;
using System.Diagnostics;
using System.IO;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.VideoOutput;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.Vulkan;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Session;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Gpu.D3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Routing;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution
{
    /// <summary>フレーム要求ごとに復号、経路選択、公開を調停する。</summary>
    internal sealed partial class FfmpegVideoInputSession
    {
#pragma warning disable IDE0330 // フレーム要求の同期に使う既存の Monitor とロック順序を維持する。
        private readonly object gate = new();
        private readonly object requestGate = new();
#pragma warning restore IDE0330
        private readonly FfmpegDecodeSession decoder;
        private bool vulkanFramePrepared;
        private readonly VideoInputRouteResolver executionRoutes;
        private readonly Direct2DOutputGraph outputGraph;
        private readonly ID2D1DeviceContext outputContext;
        private readonly InputMemoryHost memoryHost;
        private readonly StandardSrgbVideoFrame.Worker standardOutput;
        private StandardSrgbVideoFrame? standardFrame;
        private bool standardStopped;
        private readonly List<Task> standardCleanup = [];
        private readonly VideoInputResourceInventory.SourceLease resourceInventoryLease;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Completion => completion.Task;
        private InputFrameRequest? update;
        internal Action<CancellationToken>? BeforeFrameCommitForTests { get; set; }
        private DecodedFrameSelection? resolvedFrame;
        private PreparedCanonicalPlan? preparedPlan;
        // この入力ソースの既存ワーカーで任意に準備する候補を一件保持する。候補は実行資源を持たない。
        // Update、復号カーソル、GPU、公開の権限は付与しない。
        private PreparedCanonicalPlan? prefetchedPlan;
        // 準備済みのプレビューフレームと対応する PTS はデコーダーが所有する。
        private object? preparedPreviewCursor;
        private readonly CancellationToken creationCancellation;
        private CancellationTokenSource? activePreviewDecode;
        private long latestUpdateGeneration;
        private long resolvedTicks = long.MinValue;
        private bool resolvedForPreview;
        private long resolvedProbeFrameId;
        private readonly PreviewDecodeDemand previewDemand = new();
        private int disposed;

        private FfmpegVideoInputSession(
            FfmpegDecodeSession decoder,
            VideoInputRouteResolver executionRoutes,
            Direct2DOutputGraph outputGraph,
            ID2D1DeviceContext context,
            VideoInputResourceInventory.SourceLease resourceInventoryLease,
            InputCreationContext creation)
        {
            this.decoder = decoder;
            creationCancellation = creation.CancellationToken;
            this.executionRoutes = executionRoutes;
            this.outputGraph = outputGraph;
            outputContext = context;
            memoryHost = creation.ResourceMemory;
            standardOutput = new(memoryHost);
            this.resourceInventoryLease = resourceInventoryLease;

        }

        internal static FfmpegVideoInputSession CreateTakingDecodeSession(
            Vortice.Direct2D1.ID2D1DeviceContext context,
            FfmpegDecodeSession decoder,
            string sourcePath,
            InputCreationContext creation,
            VideoInputRouteResolver? preparedRoutes = null)
        {
            ArgumentNullException.ThrowIfNull(decoder);
            ArgumentNullException.ThrowIfNull(creation);
            var executionRoutes = preparedRoutes;
            Direct2DOutputGraph? outputGraph = null;
            ID2D1DeviceContext? ownedContext = null;
            VideoInputResourceInventory.SourceLease? resourceInventoryLease = null;
            try
            {
                ArgumentNullException.ThrowIfNull(context);
                ownedContext = context.QueryInterface<ID2D1DeviceContext>();
                outputGraph = new Direct2DOutputGraph(ownedContext);
                // ソフトウェアで復号した未変換の面も、同一デバイス上の GPU 色変換経路に渡す。
                executionRoutes ??= VideoInputRouteResolver.ResolveCurrent(ownedContext, memoryHost: creation.ResourceMemory);
                resourceInventoryLease = VideoInputResourceInventory.SourceStarted(sourcePath);
                var session = new FfmpegVideoInputSession(
                    decoder, executionRoutes, outputGraph, ownedContext, resourceInventoryLease, creation);
                ownedContext = null;
                return session;
            }
            catch (Exception creationError)
            {
                var cleanupErrors = new List<Exception>();
                InputResourceCleanup.TryDispose(() => executionRoutes?.Dispose(), cleanupErrors);
                InputResourceCleanup.TryDispose(() => outputGraph?.Dispose(), cleanupErrors);
                InputResourceCleanup.TryDispose(() => ownedContext?.Dispose(), cleanupErrors);
                InputResourceCleanup.TryDispose(decoder.Dispose, cleanupErrors);
                creation.TrackCleanup(CompleteCleanupAsync(Task.CompletedTask,
                    decoder.CleanupCompletion, cleanupErrors.ToArray(), resourceInventoryLease));
                if (cleanupErrors.Count != 0)
                {
                    throw new AggregateException(
                        "The FFmpeg video input session construction and cleanup both failed.",
                        new[] { creationError }.Concat(cleanupErrors));
                }

                throw;
            }
        }

        internal (long Device, long Queue) PublicationQueue
        {
            get
            {
                using var d2d = outputContext.Device;
                using var d2d2 = d2d.QueryInterface<ID2D1Device2>();
                using var dxgi = d2d2.DxgiDevice;
                using var device = dxgi.QueryInterface<Vortice.Direct3D11.ID3D11Device1>();
                using var immediate = device.ImmediateContext;
                using var queue = immediate.QueryInterface<Vortice.Direct3D11.ID3D11DeviceContext>();
                return (device.NativePointer.ToInt64(), queue.NativePointer.ToInt64());
            }
        }

        internal TimeSpan Duration => TimeSpan.FromTicks(decoder.DurationTicks);

        internal void ConfigureSharedOutputForTests(Action<D3D11CrossDeviceCanonicalBridge.SharedOutputPreparationStage> beforePreparation)
            => executionRoutes.Route.BeforeSharedOutputPreparationForTests = beforePreparation;

        internal ID2D1Image Output
        {
            get
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
                return outputGraph.Output;
            }
        }

        internal int GetFrameIndex(TimeSpan time, CancellationToken cancellation = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(creationCancellation, cancellation);
            var operation = linked.Token;
            using var required = VideoFramePrefetchBudget.EnterRequired();
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            operation.ThrowIfCancellationRequested();
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed != 0, this);
                operation.ThrowIfCancellationRequested();
                decoder.ThrowIfRetired();
                preparedPreviewCursor = null;
                if (update is null && CanUseHardwareDecode)
                {
                    var ticks = Math.Clamp(time.Ticks, 0, Math.Max(0, decoder.DurationTicks - 1));
                    if (!ResolvedFrameCovers(ticks))
                    {

                        // 単体動作のインデックス照会にはホスト側の色決定権限がない。
                        // CPU 用にデコーダーを開き直さず、未変換の GPU 画素を保持する。
                        DecodedFrameSelection? next = decoder.DecodeFrameForRawPreparation(
                            ticks, ticket: null, operation, static (_, _) => true);
                        try
                        {
                            operation.ThrowIfCancellationRequested();
                            resolvedFrame?.Dispose();
                            resolvedFrame = next;
                            next = null;
                            resolvedTicks = ticks;
                            resolvedProbeFrameId = 0;
                            resolvedForPreview = false;
                        }
                        finally { next?.Dispose(); }
                    }
                    PrepareInputColorPlan(resolvedFrame!, operation);
                    operation.ThrowIfCancellationRequested();
                    return resolvedFrame!.PresentationIndex;
                }
                var frame = ResolveFrame(time.Ticks, update, cancellation);
                if (update is null)
                {
                    PrepareInputColorPlan(frame, operation);
                }

                operation.ThrowIfCancellationRequested();
                return frame.PresentationIndex;
            }
        }

        internal int PrefetchPreviewFrame(TimeSpan time, CancellationToken cancellation)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(creationCancellation, cancellation);
            var operation = linked.Token;
            using var required = VideoFramePrefetchBudget.EnterRequired();
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed != 0, this);
                operation.ThrowIfCancellationRequested();
                decoder.ThrowIfRetired();
                var ticks = Math.Clamp(time.Ticks, 0, Math.Max(0, decoder.DurationTicks - 1));
                var ticket = new object();
                preparedPreviewCursor = null;
                using var selection = decoder.DecodeFrameForRawPreparation(ticks, ticket, operation,
                    static (_, _) => true, boundedPreview: true, preferGpu: CanUseHardwareDecode || decoder.IsVulkanProResDecoder);
                PrepareInputColorPlan(selection, operation);
                operation.ThrowIfCancellationRequested();
                preparedPreviewCursor = ticket;
                return selection.PresentationIndex;
            }
        }

        private void PrepareInputColorPlan(DecodedFrameSelection frame, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            // 先読みではホストの既定の自動設定で数値計画を用意し、採用前に実要求のキー全体を照合する。
            var assignment = new SourceColorAssignmentRequest(SourceColorAssignmentMode.Auto, 1,
                DecodedColorPrimaries.Unknown, DecodedColorTransfer.Unknown, DecodedColorMatrix.Unknown, DecodedColorRange.Unknown, true, true, AllowAssumedColorFallback: true);
            var preparation = new CanonicalPlanPreparationRequest(prefetchedPlan, assignment);
            if (!preparation.TryPrepare(frame.Storage, frame.ColorEvidence, out var prepared, out _))
            {
                return;
            }

            cancellation.ThrowIfCancellationRequested();
            prefetchedPlan = prepared;
        }

        internal RawVideoFrame PrepareFrame(TimeSpan time, InputFrameRequest request)
        {
            request.CancellationToken.ThrowIfCancellationRequested();
            var generation = BeginRequest();
            lock (gate)
            {
                return PrepareFrameLocked(time, request, generation);
            }
        }

        // 資源の直列化を待つ前に、直前のプレビューの復号・発行待ちを中断する。
        private long BeginRequest()
        {
            lock (requestGate)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
                var generation = ++latestUpdateGeneration;
                activePreviewDecode?.Cancel();
                return generation;
            }
        }

        private RawVideoFrame PrepareFrameLocked(TimeSpan time, InputFrameRequest request, long generation)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            decoder.ThrowIfRetired();
            if (update is not null)
            {
                throw new InvalidOperationException("A source request is already active.");
            }

            using var operation = CancellationTokenSource.CreateLinkedTokenSource(
                request.CancellationToken, creationCancellation);
            if (!request.IsExport)
            {
                lock (requestGate)
                {
                    RequireGeneration();
                    activePreviewDecode = operation;
                }
            }

            update = request;
            RawVideoFrame? candidate = null;
            try
            {
                RequireUpdate(request);
                operation.Token.ThrowIfCancellationRequested();
                var timingEnabled = VideoInputRuntimeDiagnostics.IsEnabled;
                var requestStart = timingEnabled ? Stopwatch.GetTimestamp() : 0;
                var preparation = new CanonicalPlanPreparationRequest(preparedPlan, request.Assignment, prefetchedPlan);
                long decodeEnd;
                using (VideoFramePrefetchBudget.EnterRequired())
                {
                    var frame = ResolveFrame(time.Ticks, request, operation.Token, preparation);
                    decodeEnd = timingEnabled ? Stopwatch.GetTimestamp() : 0;
                    candidate = PrepareCandidate(frame, time.Ticks, request, preparation, operation.Token);
                    BeforeFrameCommitForTests?.Invoke(operation.Token);
                    RequireUpdate(request);
                    lock (requestGate)
                    {
                        RequireGeneration();
                        operation.Token.ThrowIfCancellationRequested();
                        preparedPlan = preparation.Prepared;
                        if (!request.IsExport)
                        {
                            activePreviewDecode = null;
                        }
                    }
                }

                if (!request.IsExport && resolvedFrame is { } published)
                {
                    decoder.QueuePacketPrefetch(published);
                }
                if (timingEnabled)
                {
                    var requestEnd = Stopwatch.GetTimestamp();
                    VideoInputRuntimeDiagnostics.Write(new
                    {
                        timestamp = DateTimeOffset.Now,
                        kind = "video-input-request-stage",
                        processId = Environment.ProcessId,
                        sourceInstanceId = resourceInventoryLease.SourceInstanceId,
                        frameId = resolvedProbeFrameId,
                        executionDomain = request.IsExport ? "Export" : "Preview",
                        requestedTicks = time.Ticks,
                        selectedTimelineTicks = resolvedFrame!.Timing.TimelineTicks,
                        preparationAndFrameSelectionTicks = decodeEnd - requestStart,
                        conversionPublicationCommitTicks = requestEnd - decodeEnd,
                        requestTotalTicks = requestEnd - requestStart,
                        status = "completed",
                        stopwatchFrequency = Stopwatch.Frequency,
                    });
                }
                var ready = candidate;
                candidate = null;
                return ready;
            }
            finally
            {
                update = null;
                lock (requestGate)
                {
                    if (ReferenceEquals(activePreviewDecode, operation))
                    {
                        activePreviewDecode = null;
                    }
                }
                candidate?.Dispose();
            }

            void RequireGeneration()
            {
                // 書き出しは後から届くプレビューに追い越されても取り消さない。
                if (!request.IsExport && generation != latestUpdateGeneration)
                {
                    throw new OperationCanceledException("The preview request was superseded.", operation.Token);
                }
            }
        }

        private BitmapBrushUpdate? bitmapBrush;

        // 標準出力の作成前に同じ復号結果の独立参照を取り、標準出力の発行後だけ読取り側へ渡す。
        internal IDisposable ObserveSourceRgbUpdate(Action<TimeSpan, RawVideoFrame?> publish)
            => ObserveBitmapBrushUpdate(static (_, _) => { }, keepSourceColor: false, publish);
        internal IDisposable ObserveBitmapBrushUpdate(Action<TimeSpan, StandardSrgbVideoFrame?> publish)
            => ObserveBitmapBrushUpdate(publish, keepSourceColor: false);

        internal IDisposable ObserveBitmapBrushUpdate(Action<TimeSpan, StandardSrgbVideoFrame?> publish, bool keepSourceColor,
            Action<TimeSpan, RawVideoFrame?>? publishSource = null)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed != 0, this);
                if (bitmapBrush is not null)
                {
                    throw new InvalidOperationException("A bitmap brush video Update is active.");
                }

                return bitmapBrush = new(this, publish, keepSourceColor, publishSource);
            }
        }

        internal void UpdateStandard(TimeSpan time)
        {
            var generation = BeginRequest();
            lock (gate)
            {
                if (standardStopped)
                {
                    throw new InvalidOperationException("Standalone source stopped after an unconfirmed GPU submission.");
                }

                var brush = bitmapBrush;
                if (brush is not null && brush.Thread != Environment.CurrentManagedThreadId)
                {
                    throw new InvalidOperationException("Bitmap brush video update is on a different thread.");
                }

                var assignment = new SourceColorAssignmentRequest(SourceColorAssignmentMode.Auto, 1,
                    DecodedColorPrimaries.Unknown, DecodedColorTransfer.Unknown, DecodedColorMatrix.Unknown, DecodedColorRange.Unknown, true, true);
                var raw = PrepareFrameLocked(time, new("standalone", assignment, 1, creationCancellation, static () => { })
                {
                    IsStandalone = true
                }, generation);
                var geometry = raw.Transform;
                // YMM4 の標準ブラシは、ラスタライズ前に変換後の画像原点を差し引く。
                // 画素境界にそろえた平行移動はそこで相殺される。
                var forBrush = brush is { PublishSource: null } && geometry.M11 == 1 && geometry.M22 == 1 && geometry.M12 == 0 && geometry.M21 == 0
                    && float.IsFinite(geometry.M31) && geometry.M31 == MathF.Floor(geometry.M31)
                    && float.IsFinite(geometry.M32) && geometry.M32 == MathF.Floor(geometry.M32)
                    && (brush.KeepSourceColor || raw.Resolution.Effective?.Transfer is DecodedColorTransfer.Bt709 or DecodedColorTransfer.Smpte170M or DecodedColorTransfer.Srgb);
                var publishSource = brush?.PublishSource;
                using var original = publishSource is null ? null : raw.Retain();
                StandardSrgbVideoFrame next;
                try
                {
                    next = standardOutput.Create(outputContext, raw, TrackStandardCleanup, forBrush,
                    keepSourceColor: forBrush && brush!.KeepSourceColor);
                }
                catch { standardStopped = true; throw; }
                try
                {
                    StandardSrgbVideoFrame? previous;
                    // 標準画像の作成中に新しい要求が届いた場合も、旧画像をグラフへ渡さない。
                    lock (requestGate)
                    {
                        creationCancellation.ThrowIfCancellationRequested();
                        if (generation != latestUpdateGeneration)
                        {
                            throw new OperationCanceledException("The standard preview request was superseded.");
                        }
                        try
                        {
                            outputGraph.BindStandard(next.Bitmap, geometry);
                        }
                        catch { standardStopped = true; next.Quarantine(); throw; }
                        previous = standardFrame;
                        standardFrame = next;
                        next = null!;
                    }
                    // グラフから切り離した面だけを返し、ブラシ側の保持が終わるまでは再貸出しない。
                    previous?.Dispose();
                    if (publishSource is not null)
                    {
                        publishSource(time, original?.Retain());
                    }
                    else
                    {
                        brush?.Publish(time, forBrush ? standardFrame : null);
                    }
                }
                finally { next?.Dispose(); }
            }
        }

        internal void Reset()
        {
            lock (gate)
            {
                if (update is not null)
                {
                    throw new InvalidOperationException("A source request is active.");
                }

                preparedPlan = null;
                prefetchedPlan = null;
                preparedPreviewCursor = null;
                previewDemand.Reset();
                var raw = resolvedFrame;
                resolvedFrame = null;
                resolvedTicks = long.MinValue;
                resolvedProbeFrameId = 0;
                try
                {
                    raw?.Dispose();
                }
                finally { decoder.DiscardFramePrefetch(); }
            }
        }
        private void RequireUpdate(InputFrameRequest borrowed)
        {
            borrowed.RequireCurrent();
            borrowed.CancellationToken.ThrowIfCancellationRequested();
            if (disposed != 0 || !ReferenceEquals(update, borrowed))
            {
                throw new OperationCanceledException("Source request is no longer current.");
            }
        }

        private bool TryAssessFrame(
            DecodedFrameSelection decoded,
            CanonicalPlanPreparationRequest preparation,
            out SourceColorResolution resolution,
            out SourceRgbReconstructionPlan plan,
            out VideoInputCapabilityAssessment capability,
            out CanonicalPlanFailure planFailure)
        {
            capability = null!;
            resolution = null!;
            plan = null!;
            if (!preparation.TryPrepare(decoded.Storage, decoded.ColorEvidence, out var prepared, out planFailure))
            {
                return false;
            }

            resolution = prepared!.Resolution;
            plan = prepared.Plan;
            capability = VideoInputCapabilityAssessment.EvaluateForDecodedFrame(
                plan,
                executionRoutes.HasGpuRoute && !executionRoutes.IsGpuSubmissionStopped,
                decoded.GpuInput is null ? VideoInputGpuInputLocation.CpuPayload
                    : VideoInputGpuInputLocation.GpuDecodedTexture);
            if (capability.CanAdopt)
            {
                return true;
            }

            planFailure = CanonicalPlanFailure.UnsupportedColorMetadata;
            return false;
        }

        private DecodedFrameSelection ResolveFrame(long requestedTicks,
            InputFrameRequest? snapshot,
            CancellationToken cancellationToken = default,
            CanonicalPlanPreparationRequest? preparation = null)
        {
            var allowOrderedCopy = preparation is not null;
            var boundedTicks = Math.Clamp(requestedTicks, 0, Math.Max(0, decoder.DurationTicks - 1));
            var hardwareDecodeEnabled = CanUseHardwareDecode;
            var assignment = hardwareDecodeEnabled && snapshot is not null
                ? preparation?.Assignment ?? snapshot.Assignment
                : null;
            var export = snapshot?.IsExport == true;
            // GetFrameIndex/EXO 経路、Unknown、Export にはプレビューの処理方針を適用しない。
            var previewUpdate = preparation is not null && snapshot?.IsPreview == true;
            if (!previewUpdate)
            {
                previewDemand.Reset();
                preparedPreviewCursor = null;
            }
            if (ResolvedFrameCovers(boundedTicks, previewUpdate))
            {
                // タイムラインと素材のフレームレートが異なると、プレビューが同じ素材フレームを再度求める場合がある。
                // 復号済みの画素を再利用し、前回のホスト側の権限は引き継がない。
                cancellationToken.ThrowIfCancellationRequested();
                return resolvedFrame!;
            }
            var probeFrameId = GpuWaitProbe.NewFrameId();
            // 同一世代の引き継ぎ券が持つのは、ネイティブデコーダーの位置だけ。
            // フレームの実体化には現在の要求と入力色の割り当てを使う。
            var continuation = previewUpdate ? preparedPreviewCursor : null;
            preparedPreviewCursor = null;
            var allowSpeculativeStart = !previewUpdate || previewDemand.Observe(boundedTicks, snapshot!.SnapshotId,
                hardwareDecodeEnabled, decoder.FramePrefetchAdoptions);
            using var probeScope = GpuWaitProbe.Enter(probeFrameId);
            DecodedFrameSelection next;
            if (hardwareDecodeEnabled && assignment is not null)
            {
                preparation ??= new CanonicalPlanPreparationRequest(preparedPlan, assignment);
                bool GpuEligible(DecodedStorageDescriptor storage,
                    DecodedSourceColorEvidence evidence)
                {
                    return preparation.TryPrepare(storage, evidence, out var prepared, out _)
                        && D3D11SourceRgbReconstructionOptions.TryCreateDecodedGpuInput(
                            prepared!.Plan, out _, out _);
                }
                next = decoder.DecodeFramePreferGpuForSequentialExport(boundedTicks,
                    cancellationToken, GpuEligible, snapshot?.SnapshotId,
                    prefetchNextPacket: !export, deferCopyCompletion: allowOrderedCopy,
                    prefetchNextFrame: !export && allowOrderedCopy, boundedPreview: previewUpdate,
                    allowSpeculativeStart: allowSpeculativeStart, adoptRawCursorTicket: continuation);
            }
            else if (decoder.IsVulkanProResDecoder)
            {
                next = decoder.DecodeFramePreferVulkanForSequential(boundedTicks, cancellationToken,
                    snapshot?.SnapshotId, previewUpdate, continuation);
            }
            else
            {
                next = DecodedFrameSelection.FromCpu(
                    decoder.DecodeFrameOnSoftwareForSequential(boundedTicks,
                        cancellationToken, snapshot?.SnapshotId, boundedPreview: previewUpdate,
                        adoptRawCursorTicket: continuation));
            }
            resolvedFrame?.Dispose();
            resolvedFrame = next;
            resolvedTicks = boundedTicks;
            resolvedForPreview = previewUpdate;
            resolvedProbeFrameId = probeFrameId;
            if (probeFrameId != 0 && next.GpuInput is not null)
            {
                VideoInputRuntimeDiagnostics.Write(new
                {
                    timestamp = DateTimeOffset.Now,
                    kind = "video-input-h1-frame",
                    processId = Environment.ProcessId,
                    frameId = probeFrameId,
                    sourceInstanceId = resourceInventoryLease.SourceInstanceId,
                    sourceIdentity = resourceInventoryLease.SourcePath,
                    requestedTicks = boundedTicks,
                    presentationIndex = next.PresentationIndex,
                    prefetched = next.GpuInput is FfmpegPrefetchedGpuInput,
                    previewPrefetchPreparations = decoder.PreviewFramePrefetchPreparations,
                    width = next.Storage.Width,
                    height = next.Storage.Height,
                });
            }

            return resolvedFrame;
        }

        private bool ResolvedFrameCovers(long ticks, bool preview = false)
        {
            if (resolvedFrame is null || resolvedFrame.GpuInput is IQueuedDecodedGpuInput { IsCancellationRequested: true })
            {
                return false;
            }
            // 隣り合う PTS は復号ワーカーが把握する。
            // 素材の継続時間が重なっていても、プレビュー時刻が変わればワーカーでフレームを選び直す。
            return preview && resolvedForPreview ? resolvedTicks == ticks
                : !preview && !resolvedForPreview && (resolvedTicks == ticks || resolvedFrame.Timing.Covers(ticks));
        }

        private bool CanUseHardwareDecode => decoder.IsHardwareDecoder
            && decoder.HardwareAdapterLuid is { } adapter
            && executionRoutes.GpuAdapterLuid == adapter && !executionRoutes.IsGpuSubmissionStopped;

        internal static bool IsMemoryCapacityFailure(Exception? error)
            => error is InputMemoryLimitException or OutOfMemoryException
                or VulkanOperationException { MemoryExhausted: true }
                || error?.HResult == unchecked((int)0x8007000E)
                || error is AggregateException aggregate && aggregate.InnerExceptions.Any(IsMemoryCapacityFailure)
                || error?.InnerException is { } inner && IsMemoryCapacityFailure(inner);

        internal static bool CanRetryOnSoftware(VideoInputExecutionResult execution) =>
            execution.Status is (VideoInputExecutionStatus.Unsupported or VideoInputExecutionStatus.FailedBeforeSubmission)
            && execution.Error is not (OperationCanceledException or TimeoutException)
            && !IsMemoryCapacityFailure(execution.Error);

        private RawVideoFrame PrepareCandidate(
            DecodedFrameSelection decoded,
            long requestedTicks,
            InputFrameRequest snapshot,
            CanonicalPlanPreparationRequest preparation,
            CancellationToken cancellationToken,
            bool allowSoftwareFallback = true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var probeScope = GpuWaitProbe.Enter(resolvedProbeFrameId);
            var timingEnabled = VideoInputRuntimeDiagnostics.IsEnabled;
            var planningStart = timingEnabled ? Stopwatch.GetTimestamp() : 0;
            var assessed = TryAssessFrame(decoded, preparation,
                out var resolution, out var plan, out var capability, out var planFailure);
            if (timingEnabled)
            {
                VideoInputRuntimeDiagnostics.Write(new
                {
                    timestamp = DateTimeOffset.Now,
                    kind = "video-input-color-plan-stage",
                    sourceInstanceId = resourceInventoryLease.SourceInstanceId,
                    frameId = GpuWaitProbe.CurrentFrameId,
                    executionDomain = (snapshot.IsExport ? "Export" : "Preview"),
                    requestedTicks,
                    status = assessed ? "completed" : "rejected",
                    failure = planFailure.ToString(),
                    elapsedTicks = Stopwatch.GetTimestamp() - planningStart,
                    stopwatchFrequency = Stopwatch.Frequency,
                });
            }

            if (!assessed)
            {
                throw new InvalidDataException($"The source color request cannot produce a canonical plan: {planFailure}.");
            }
            if (VideoInputRuntimeDiagnostics.IsEnabled)
            {
                VideoInputRuntimeDiagnostics.Write(new
                {
                    timestamp = DateTimeOffset.Now,
                    kind = "video-input-frame-capability",
                    sourceInstanceId = resourceInventoryLease.SourceInstanceId,
                    frameId = GpuWaitProbe.CurrentFrameId,
                    executionDomain = (snapshot.IsExport ? "Export" : "Preview"),
                    status = "completed",
                    source = plan.Source,
                    sourceColor = plan.SourceColor,
                    storageInterpretation = plan.StorageInterpretation.ToString(),
                    rangeExpansion = plan.RangeExpansion,
                    chromaReconstruction = plan.ChromaReconstruction,
                    matrixDecode = plan.MatrixDecode,
                    input = capability.Input.Failure.ToString(),
                    gpuStatic = capability.GpuStatic.Failure.ToString(),
                    gpuRuntime = capability.GpuRuntime.Failure.ToString(),
                    publicationContract = capability.Publication.Failure.ToString(),
                });
            }

            var resolvedRoute = executionRoutes.Resolve(decoded, plan, decoded.GpuInput is not null || decoded.VulkanInput is not null);
            var executionContext = snapshot.IsExport
                ? VideoInputExecutionContext.Export
                : snapshot.IsPreview && !snapshot.IsStandalone
                    ? VideoInputExecutionContext.Preview
                    : VideoInputExecutionContext.Unspecified;
            VideoInputExecutionResult execution;
            if (decoded.VulkanInput is not null)
            {
                execution = executionRoutes.Route.ExecuteVulkanSelection(decoded, plan, executionContext,
                    snapshot.OrderedDestination, TrackStandardCleanup, cancellationToken);
                if (execution.Status == VideoInputExecutionStatus.Completed)
                {
                    vulkanFramePrepared = true;
                    decoder.StopVulkanSoftwareReopen();
                }
                else if (execution.Status == VideoInputExecutionStatus.SubmissionStateUnknown)
                {
                    decoder.RetireAfterHardwareCopyFailure(execution.Error ?? new InvalidOperationException(execution.Reason));
                }
                VideoInputRuntimeDiagnostics.Write(new
                {
                    kind = "video-input-prores-vulkan-d3d11",
                    sourceInstanceId = resourceInventoryLease.SourceInstanceId,
                    sourceIdentity = resourceInventoryLease.SourcePath,
                    requestedTicks,
                    tiling = decoded.VulkanInput.IsLinear ? "Linear" : "Optimal",
                    status = execution.Status.ToString(),
                    reason = execution.Reason,
                    error = execution.Error?.ToString(),
                });
            }
            else if (decoded.GpuInput is not null)
            {
                execution = executionRoutes.ExecuteGpuSelection(decoded, executionContext, resolvedRoute,
                    capability.DecodedGpuOptions, snapshot.OrderedDestination, TrackStandardCleanup, cancellationToken);
            }
            else
            {
                execution = executionRoutes.Execute(
                    decoded.CpuFrame ?? throw new InvalidDataException("The selected frame has no pixel payload."),
                    executionContext, resolvedRoute, snapshot.OrderedDestination, TrackStandardCleanup);
            }
            if (allowSoftwareFallback && (decoded.GpuInput is not null || decoded.VulkanInput is not null && !vulkanFramePrepared)
                && CanRetryOnSoftware(execution))
            {
                cancellationToken.ThrowIfCancellationRequested();
                decoded.Dispose();
                preparedPreviewCursor = null;

                resolvedFrame = null;
                resolvedTicks = long.MinValue;
                var software = DecodedFrameSelection.FromCpu(
                    decoder.DecodeFrameOnSoftwareForSequential(requestedTicks, cancellationToken,
                        cursorKey: snapshot.SnapshotId));
                resolvedFrame = software;
                resolvedTicks = Math.Clamp(requestedTicks, 0, Math.Max(0, decoder.DurationTicks - 1));
                resolvedForPreview = false;
                resolvedProbeFrameId = 0;
                return PrepareCandidate(software, requestedTicks, snapshot, preparation,
                    cancellationToken, allowSoftwareFallback: false);
            }
            if (execution.Status != VideoInputExecutionStatus.Completed
                || execution.Candidate is null)
            {
                if (execution.Status == VideoInputExecutionStatus.Busy && !snapshot.IsExport
                    && execution.Error is D3D11PublicationBusyException busy)
                {
                    throw busy;
                }

                throw new InvalidDataException(
                    $"The selected video-input route failed: {execution.Status} ({execution.Reason}).",
                    execution.Error);
            }
            var candidate = execution.Candidate;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (candidate.Resource is not ID2D1Bitmap1)
                {
                    throw new InvalidDataException("Video candidate must be a native bitmap.");
                }

                var frame = new RawVideoFrame(candidate, decoded, resolution, decoder.Geometry.Transform);
                candidate = null;
                return frame;
            }
            finally { candidate?.Dispose(); }
        }

    }
}
