using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using SourceColorResolution = YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning.SourceColorResolution;
// フレーム要求ごとの経路実行と公開結果を調停する。
using Vortice.Direct2D1;
using System.Diagnostics;
using System.IO;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.VideoOutput;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.InputFormats;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Session;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution
{
    internal sealed class FfmpegVideoInputSession
    {
        private readonly object gate = new();
        private readonly object requestGate = new();
        private readonly FfmpegDecodeSession decoder;
        private readonly VideoInputRouteResolver executionRoutes;
        private readonly Direct2DOutputGraph outputGraph;
        private readonly ID2D1DeviceContext outputContext;
        private readonly InputMemoryHost memoryHost;
        private StandardSrgbVideoFrame? standardFrame;
        private bool standardStopped;
        private readonly List<Task> standardCleanup = [];
        private readonly VideoInputResourceInventory.SourceLease resourceInventoryLease;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Completion => completion.Task;
        private InputFrameRequest? update;
        private RawVideoFrame? pendingFrame;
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
            this.resourceInventoryLease = resourceInventoryLease;

        }

        internal static FfmpegVideoInputSession CreateTakingDecodeSession(
            Vortice.Direct2D1.ID2D1DeviceContext context,
            FfmpegDecodeSession decoder,
            string sourcePath,
            InputCreationContext creation)
        {
            ArgumentNullException.ThrowIfNull(decoder);
            ArgumentNullException.ThrowIfNull(creation);
            VideoInputRouteResolver? executionRoutes = null;
            Direct2DOutputGraph? outputGraph = null;
            ID2D1DeviceContext? ownedContext = null;
            VideoInputResourceInventory.SourceLease? resourceInventoryLease = null;
            try
            {
                ArgumentNullException.ThrowIfNull(context);
                ownedContext = context.QueryInterface<ID2D1DeviceContext>();
                outputGraph = new Direct2DOutputGraph(ownedContext);
                // ソフトウェアで復号した未変換の面も、同一デバイス上の GPU 色変換経路に渡す。
                executionRoutes = VideoInputRouteResolver.ResolveCurrent(ownedContext, memoryHost: creation.ResourceMemory);
                resourceInventoryLease = VideoInputResourceInventory.SourceStarted(sourcePath);
                var session = new FfmpegVideoInputSession(
                    decoder, executionRoutes, outputGraph, ownedContext, resourceInventoryLease, creation);
                ownedContext = null;
                return session;
            }
            catch (Exception creationError)
            {
                var cleanupErrors = new List<Exception>();
                TryDispose(() => executionRoutes?.Dispose(), cleanupErrors);
                TryDispose(() => outputGraph?.Dispose(), cleanupErrors);
                TryDispose(() => ownedContext?.Dispose(), cleanupErrors);
                TryDispose(decoder.Dispose, cleanupErrors);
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

        internal TimeSpan Duration => TimeSpan.FromTicks(decoder.DurationTicks);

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
                    PrepareBytecode(resolvedFrame!, operation);
                    operation.ThrowIfCancellationRequested();
                    return resolvedFrame!.PresentationIndex;
                }
                var frame = ResolveFrame(time.Ticks, update, cancellation);
                if (update is null)
                {
                    PrepareBytecode(frame, operation);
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
                var ticks = Math.Clamp(time.Ticks, 0, Math.Max(0, decoder.DurationTicks - 1));
                var ticket = new object();
                preparedPreviewCursor = null;
                using var selection = decoder.DecodeFrameForRawPreparation(ticks, ticket, operation,
                    static (_, _) => true, boundedPreview: true, preferGpu: CanUseHardwareDecode || decoder.IsVulkanProResDecoder);
                PrepareBytecode(selection, operation);
                operation.ThrowIfCancellationRequested();
                preparedPreviewCursor = ticket;
                return selection.PresentationIndex;
            }
        }

        private void PrepareBytecode(DecodedFrameSelection frame, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            // 既存の素材 RGB シェーダーを事前に用意し、
            // 変更不可の数値計画だけを保持する。実際に使う入力色の割り当ては要求処理側で受け取る。
            // 先読みではフォールバックフラグを含むホストの既定の自動設定を仮定する。
            // 単体動作や設定変更時には、採用前にキー全体を照合する。
            var assignment = new SourceColorAssignmentRequest(SourceColorAssignmentMode.Auto, 1,
                DecodedColorPrimaries.Unknown, DecodedColorTransfer.Unknown, DecodedColorMatrix.Unknown, DecodedColorRange.Unknown, true, true, AllowAssumedColorFallback: true);
            var preparation = new CanonicalPlanPreparationRequest(prefetchedPlan, assignment);
            if (!preparation.TryPrepare(frame.Storage, frame.ColorEvidence, out var prepared, out _))
            {
                return;
            }

            var plan = prepared!.Plan;
            try
            {
                if (frame.GpuInput is not null)
                {
                    D3D11DecodedInputToSourceRgbConverter.PrepareBytecode(plan, cancellation);
                }
                else if (D3D11CpuPackedRgbToSourceRgbConverter.Supports(plan))
                {
                    D3D11CpuPackedRgbToSourceRgbConverter.GetBytecode(plan, true, cancellation);
                }
                else if (D3D11CpuPlanarRgbToSourceRgbConverter.Supports(plan))
                {
                    D3D11CpuPlanarRgbToSourceRgbConverter.GetBytecode(plan, true, cancellation);
                }
                else if (D3D11CpuPlanarYuvToSourceRgbConverter.Supports(plan))
                {
                    D3D11CpuPlanarYuvToSourceRgbConverter.GetBytecode(plan, true, cancellation);
                }
                else if (D3D11CpuSemiPlanarYuvToSourceRgbConverter.Supports(plan))
                {
                    D3D11CpuSemiPlanarYuvToSourceRgbConverter.GetBytecode(plan, true, cancellation);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error)
            {
                VideoInputRuntimeDiagnostics.Write(new
                {
                    kind = "video-input-static-preparation-failed",
                    error = error.GetType().FullName,
                    detail = error.Message
                });
            }
            cancellation.ThrowIfCancellationRequested();
            prefetchedPlan = prepared;
        }

        internal RawVideoFrame PrepareFrame(TimeSpan time, InputFrameRequest request)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed != 0, this);
                if (update is not null)
                {
                    throw new InvalidOperationException("A source request is already active.");
                }

                request.RequireCurrent();
                update = request;
                try
                {
                    Update(time);
                    request.RequireCurrent();
                    var ready = pendingFrame ?? throw new InvalidOperationException("No raw frame was prepared.");
                    pendingFrame = null;
                    return ready;
                }
                finally { update = null; var pending = pendingFrame; pendingFrame = null; pending?.Dispose(); }
            }
        }

        private BitmapBrushUpdate? bitmapBrush;

        // 標準出力の作成前に同じ復号結果の独立参照を取り、標準出力の発行後だけ読取り側へ渡す。
        internal IDisposable ObserveSourceRgbUpdate(Action<TimeSpan, object?> publish)
            => ObserveBitmapBrushUpdate(static (_, _) => { }, keepSourceColor: false, publish);
        private sealed class BitmapBrushUpdate(FfmpegVideoInputSession owner,
            Action<TimeSpan, StandardSrgbVideoFrame?> publish, bool keepSourceColor, Action<TimeSpan, object?>? publishSource) : IDisposable
        {
            private bool closed;
            internal readonly int Thread = Environment.CurrentManagedThreadId;
            internal bool KeepSourceColor { get; } = keepSourceColor;
            internal Action<TimeSpan, object?>? PublishSource { get; } = publishSource;
            internal void Publish(TimeSpan time, StandardSrgbVideoFrame? frame) => publish(time, frame);
            public void Dispose()
            {
                lock (owner.gate)
                {
                    if (closed)
                    {
                        return;
                    }

                    if (Thread != Environment.CurrentManagedThreadId || !ReferenceEquals(owner.bitmapBrush, this))
                    {
                        throw new InvalidOperationException("Bitmap brush video update scope changed.");
                    }

                    owner.bitmapBrush = null;
                    closed = true;
                }
            }
        }
        internal IDisposable ObserveBitmapBrushUpdate(Action<TimeSpan, StandardSrgbVideoFrame?> publish)
            => ObserveBitmapBrushUpdate(publish, keepSourceColor: false);

        internal IDisposable ObserveBitmapBrushUpdate(Action<TimeSpan, StandardSrgbVideoFrame?> publish, bool keepSourceColor,
            Action<TimeSpan, object?>? publishSource = null)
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
                var raw = PrepareFrame(time, new("standalone", assignment, 1, creationCancellation, static () => { })
                {
                    IsStandalone = true
                });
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
                    next = StandardSrgbVideoFrame.Create(outputContext, memoryHost, raw, TrackStandardCleanup, forBrush,
                    keepSourceColor: forBrush && brush!.KeepSourceColor);
                }
                catch { standardStopped = true; throw; }
                try
                {
                    try
                    {
                        outputGraph.BindStandard(next.Bitmap, geometry);
                    }
                    catch { standardStopped = true; next.Quarantine(); throw; }
                    var previous = standardFrame;
                    standardFrame = next;
                    next = null!;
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
        private void TrackStandardCleanup(Task task)
        {
            standardCleanup.RemoveAll(static previous => previous.IsCompletedSuccessfully);
            if (!task.IsCompletedSuccessfully)
            {
                standardCleanup.Add(task);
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
            out SourceColorAssignmentRequest assignment,
            out SourceColorResolution resolution,
            out SourceRgbReconstructionPlan plan,
            out VideoInputCapabilityAssessment capability,
            out CanonicalPlanFailure planFailure)
        {
            assignment = preparation.Assignment;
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
                executionRoutes.HasGpuRoute && !executionRoutes.IsH1SubmissionStopped,
                decoded.GpuInput is null ? VideoInputGpuInputLocation.CpuPayload
                    : VideoInputGpuInputLocation.GpuDecodedTexture);
            if (capability.CanAdopt)
            {
                return true;
            }

            planFailure = CanonicalPlanFailure.UnsupportedColorMetadata;
            return false;
        }

        internal void Update(TimeSpan time)
        {
            var required = VideoFramePrefetchBudget.EnterRequired();
            DecodedFrameSelection? publishedForPrefetch = null;
            try
            {
                UpdateRequired(time, out publishedForPrefetch);
            }
            finally
            {
                required.Dispose();
                // 必須の公開処理を終えた後で、ワーカーが先読みを始められるか判断する。
                if (publishedForPrefetch is not null)
                {
                    decoder.QueuePacketPrefetch(publishedForPrefetch);
                }
            }
        }

        private void UpdateRequired(TimeSpan time, out DecodedFrameSelection? publishedForPrefetch)
        {
            publishedForPrefetch = null;
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            long generation;
            lock (requestGate)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
                generation = ++latestUpdateGeneration;
                activePreviewDecode?.Cancel();
            }
            CancellationTokenSource? previewDecode = null;
            try
            {
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(disposed != 0, this);
                    if (generation != Volatile.Read(ref latestUpdateGeneration))
                    {
                        return;
                    }

                    var timingEnabled = VideoInputRuntimeDiagnostics.IsEnabled;
                    var requestStart = timingEnabled ? Stopwatch.GetTimestamp() : 0;
                    var currentUpdate = update ?? throw new InvalidOperationException("Video Update requires its Host scope.");
                    RequireUpdate(currentUpdate);
                    var snapshot = currentUpdate;
                    if (!snapshot.IsExport)
                    {
                        previewDecode = new CancellationTokenSource();
                        lock (requestGate)
                        {
                            if (generation != latestUpdateGeneration)
                            {
                                return;
                            }

                            activePreviewDecode = previewDecode;
                        }
                    }
                    var preparation = new CanonicalPlanPreparationRequest(preparedPlan,
                        snapshot.Assignment, prefetchedPlan);
                    var frame = ResolveFrame(time.Ticks, snapshot,
                        previewDecode?.Token ?? CancellationToken.None, preparation);
                    var decodeEnd = timingEnabled ? Stopwatch.GetTimestamp() : 0;
                    lock (requestGate)
                    {
                        if (generation != latestUpdateGeneration)
                        {
                            return;
                        }

                        if (!TryPublish(frame, time.Ticks, snapshot, preparation, out var failure))
                        {
                            throw new InvalidDataException(
                                $"The source color request cannot produce a canonical plan: {failure}.");
                        }
                        // 公開が成功し、現在も有効な要求に対してだけキャッシュを更新する。
                        preparedPlan = preparation.Prepared;
                        if (!snapshot.IsExport)
                        {
                            publishedForPrefetch = frame;
                        }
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
                            executionDomain = (snapshot.IsExport ? "Export" : "Preview"),
                            requestedTicks = time.Ticks,
                            selectedTimelineTicks = frame.Timing.TimelineTicks,
                            preparationAndFrameSelectionTicks = decodeEnd - requestStart,
                            conversionPublicationCommitTicks = requestEnd - decodeEnd,
                            requestTotalTicks = requestEnd - requestStart,
                            status = "completed",
                            stopwatchFrequency = Stopwatch.Frequency,
                        });
                    }
                }
            }
            catch (OperationCanceledException) when (previewDecode?.IsCancellationRequested == true
                && generation != Volatile.Read(ref latestUpdateGeneration))
            {
            }
            finally
            {
                if (previewDecode is not null)
                {
                    lock (requestGate)
                    {
                        if (ReferenceEquals(activePreviewDecode, previewDecode))
                        {
                            activePreviewDecode = null;
                        }
                    }
                    previewDecode.Dispose();
                }
            }
        }

        private DecodedFrameSelection ResolveFrame(long requestedTicks,
            InputFrameRequest? snapshot,
            CancellationToken cancellationToken = default,
            CanonicalPlanPreparationRequest? preparation = null)
        {
            var allowOrderedCopy = preparation is not null;
            var boundedTicks = Math.Clamp(requestedTicks, 0, Math.Max(0, decoder.DurationTicks - 1));
            var h1Enabled = CanUseHardwareDecode;
            var assignment = h1Enabled && snapshot is not null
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
            var probeFrameId = H1WaitProbe.NewFrameId();
            // 同一世代の引き継ぎ券が持つのは、ネイティブデコーダーの位置だけ。
            // フレームの実体化には現在の要求と入力色の割り当てを使う。
            var continuation = previewUpdate ? preparedPreviewCursor : null;
            preparedPreviewCursor = null;
            var allowSpeculativeStart = !previewUpdate || previewDemand.Observe(boundedTicks, snapshot!.SnapshotId,
                h1Enabled, decoder.FramePrefetchAdoptions);
            using var probeScope = H1WaitProbe.Enter(probeFrameId);
            DecodedFrameSelection next;
            if (h1Enabled && assignment is not null)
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
            && executionRoutes.GpuAdapterLuid == adapter && !executionRoutes.IsH1SubmissionStopped;

        private static bool IsMemoryCapacityFailure(Exception? error)
            => error is InputMemoryLimitException or OutOfMemoryException
                || error?.HResult == unchecked((int)0x8007000E)
                || error is AggregateException aggregate && aggregate.InnerExceptions.Any(IsMemoryCapacityFailure)
                || error?.InnerException is { } inner && IsMemoryCapacityFailure(inner);

        internal static bool CanRetryOnSoftware(VideoInputExecutionResult execution) =>
            execution.Status is (VideoInputExecutionStatus.Unsupported or VideoInputExecutionStatus.FailedBeforeSubmission)
            && execution.Error is not OperationCanceledException
            && !IsMemoryCapacityFailure(execution.Error);

        private bool TryPublish(
            DecodedFrameSelection decoded,
            long requestedTicks,
            InputFrameRequest snapshot,
            CanonicalPlanPreparationRequest preparation,
            out CanonicalPlanFailure planFailure,
            bool allowSoftwareFallback = true)
        {
            using var probeScope = H1WaitProbe.Enter(resolvedProbeFrameId);
            var timingEnabled = VideoInputRuntimeDiagnostics.IsEnabled;
            var planningStart = timingEnabled ? Stopwatch.GetTimestamp() : 0;
            var assessed = TryAssessFrame(decoded, preparation,
                out var assignment, out var resolution, out var plan, out var capability, out planFailure);
            if (timingEnabled)
            {
                VideoInputRuntimeDiagnostics.Write(new
                {
                    timestamp = DateTimeOffset.Now,
                    kind = "video-input-color-plan-stage",
                    sourceInstanceId = resourceInventoryLease.SourceInstanceId,
                    frameId = H1WaitProbe.CurrentFrameId,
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
                return false;
            }
            if (VideoInputRuntimeDiagnostics.IsEnabled)
            {
                VideoInputRuntimeDiagnostics.Write(new
                {
                    timestamp = DateTimeOffset.Now,
                    kind = "video-input-frame-capability",
                    sourceInstanceId = resourceInventoryLease.SourceInstanceId,
                    frameId = H1WaitProbe.CurrentFrameId,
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
                execution = executionRoutes.Route.ExecuteVulkanSelection(decoded, plan, executionContext);
                VideoInputRuntimeDiagnostics.Write(new
                {
                    kind = "video-input-prores-vulkan-d3d11",
                    sourceInstanceId = resourceInventoryLease.SourceInstanceId,
                    sourceIdentity = resourceInventoryLease.SourcePath,
                    requestedTicks,
                    status = execution.Status.ToString(),
                    reason = execution.Reason,
                    error = execution.Error?.ToString(),
                });
            }
            else
            {
                execution = decoded.GpuInput is not null
                    ? executionRoutes.ExecuteGpuSelection(decoded, executionContext, resolvedRoute)
                    : executionRoutes.Execute(
                        decoded.CpuFrame ?? throw new InvalidDataException("The selected frame has no pixel payload."),
                        executionContext, resolvedRoute);
            }
            if (allowSoftwareFallback && (decoded.GpuInput is not null || decoded.VulkanInput is not null)
                && CanRetryOnSoftware(execution))
            {
                decoded.Dispose();
                preparedPreviewCursor = null;

                resolvedFrame = null;
                resolvedTicks = long.MinValue;
                var software = DecodedFrameSelection.FromCpu(
                    decoder.DecodeFrameOnSoftwareForSequential(requestedTicks,
                        cursorKey: snapshot.SnapshotId));
                resolvedFrame = software;
                resolvedTicks = Math.Clamp(requestedTicks, 0, Math.Max(0, decoder.DurationTicks - 1));
                resolvedForPreview = false;
                resolvedProbeFrameId = 0;
                return TryPublish(software, requestedTicks, snapshot, preparation,
                    out planFailure, allowSoftwareFallback: false);
            }
            if (execution.Status != VideoInputExecutionStatus.Completed
                || execution.Candidate is null)
            {
                throw new InvalidDataException(
                    $"The selected video-input route failed: {execution.Status} ({execution.Reason}).",
                    execution.Error);
            }
            var candidate = execution.Candidate;
            try
            {
                var currentUpdate = update ?? throw new OperationCanceledException("Source request ended.");
                RequireUpdate(currentUpdate);
                if (pendingFrame is not null)
                {
                    throw new InvalidOperationException("Source request already prepared a frame.");
                }

                if (candidate.Resource is not ID2D1Bitmap1)
                {
                    throw new InvalidDataException("Video candidate must be a native bitmap.");
                }

                pendingFrame = new RawVideoFrame(candidate, decoded, resolution, decoder.Geometry.Transform);
                candidate = null;
                RequireUpdate(currentUpdate);
                return true;
            }
            finally { candidate?.Dispose(); }
        }

        internal void Dispose()
        {
            lock (requestGate)
            {
                latestUpdateGeneration++;
                activePreviewDecode?.Cancel();
            }
            lock (gate)
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                {
                    return;
                }

                preparedPreviewCursor = null;

                var errors = new List<Exception>();
                TryDispose(() => pendingFrame?.Dispose(), errors);
                pendingFrame = null;
                TryDispose(outputGraph.Dispose, errors);
                if (errors.Count != 0)
                {
                    TryDispose(() => standardFrame?.Quarantine(), errors);
                }

                TryDispose(() => standardFrame?.Dispose(), errors);
                standardFrame = null;
                TryDispose(executionRoutes.Dispose, errors);
                TryDispose(outputContext.Dispose, errors);
                preparedPlan = null;
                prefetchedPlan = null;
                TryDispose(() => resolvedFrame?.Dispose(), errors);
                TryDispose(decoder.Dispose, errors);
                _ = FinishCompletionAsync(CompleteCleanupAsync(Task.WhenAll(standardCleanup), decoder.CleanupCompletion, errors.ToArray(), resourceInventoryLease));
                if (errors.Count != 0)
                {
                    throw new AggregateException("The FFmpeg video input session could not be fully disposed.", errors);
                }
            }
        }

        private async Task FinishCompletionAsync(Task cleanup)
        {
            try
            {
                await cleanup.ConfigureAwait(false);
                completion.TrySetResult();
            }
            catch (Exception error) { completion.TrySetException(error); }
        }
        private static async Task CompleteCleanupAsync(Task frameCompletion, Task decoderCompletion, Exception[] errors,
            VideoInputResourceInventory.SourceLease? diagnosticLease)
        {
            var failures = new List<Exception>(errors);
            foreach (var task in new[] { frameCompletion, decoderCompletion })
            {
                try
                {
                    await task.ConfigureAwait(false);
                }
                catch (Exception error) { failures.Add(error); }
            }
            // 診断スコープを閉じても、片付けの失敗を成功として扱わない。
            // 診断用 COM と隔離中の GPU 資源には、それぞれ独立した寿命がある。
            if (diagnosticLease is not null)
            {
                TryDispose(diagnosticLease.Dispose, failures);
            }

            if (failures.Count != 0)
            {
                throw new AggregateException("Video source cleanup failed.", failures);
            }
        }

        private static void TryDispose(Action action, List<Exception> errors)
        {
            try
            {
                action();
            }
            catch (Exception error) { errors.Add(error); }
        }
    }
}
