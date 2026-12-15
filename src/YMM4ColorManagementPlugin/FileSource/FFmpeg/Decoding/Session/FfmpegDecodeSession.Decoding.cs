using System.IO;
using FFmpeg.AutoGen;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Cpu;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.Vulkan;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Opening;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Mapping;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Session
{
    internal sealed unsafe partial class FfmpegDecodeSession
    {
        private int vulkanSoftwareReopenStopped;

        internal void StopVulkanSoftwareReopen() => Volatile.Write(ref vulkanSoftwareReopenStopped, 1);

        private DecodedFrameSelection DecodeWithSoftwareFallback(DecodeRequest request)
        {
            while (true)
            {
                var active = resources;
                if (request.RequireSoftware && (active.HasObservedHardwareFrame || active.IsVulkanProResConfigured))
                {
                    ClearSequentialCursor();
                    if (sourcePath is null || !TryReopenSoftware(request.CancellationToken))
                    {
                        throw new InvalidDataException("The CPU decode route could not be opened.");
                    }

                    continue;
                }
                InvalidDataException? decodeFailure = null;
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                        request.CancellationToken, active.Shutdown.Token, creationCancellation);
                    linked.Token.ThrowIfCancellationRequested();
                    active.Interrupt.BeginRequest(linked.Token, NativeOperationTimeout);
                    deferredCopyRequest = request.DeferCopyCompletion
                        ? new DeferredGpuCopyRequest(request.CancellationToken, active.Shutdown.Token,
                            RetireAfterHardwareCopyFailure, creationCancellation)
                        : null;
                    return DecodeCore(request.RequestedTicks, request.PreferGpu,
                        linked.Token, request.GpuEligible, request.AllowSequential,
                        request.CursorKey, requireGpuRoute: request.RequireGpuRoute, boundedPreview: request.BoundedPreview);
                }
                catch (InvalidDataException exception)
                {
                    decodeFailure = exception;
                }
                finally
                {
                    deferredCopyRequest = null;
                    active.Interrupt.EndRequest();
                }
                ClearSequentialCursor();
                var wasVulkan = active.IsVulkanProResConfigured;
                if (wasVulkan && Volatile.Read(ref vulkanSoftwareReopenStopped) != 0
                    || (!active.HasObservedHardwareFrame && !wasVulkan) || sourcePath is null
                    || !TryReopenSoftware(request.CancellationToken))
                {
                    throw decodeFailure;
                }

                if (wasVulkan)
                {
                    VideoInputRuntimeDiagnostics.Write(new
                    {
                        kind = "video-input-prores-vulkan-fallback",
                        processId = Environment.ProcessId,
                        sourceIdentity = VideoInputRuntimeDiagnostics.NormalizeSourcePath(sourcePath),
                        failure = decodeFailure.Message,
                    });
                }
            }
        }

        private bool TryReopenSoftware(CancellationToken cancellationToken)
        {
            FfmpegDecodeTestHooks.BeforeSoftwareReopen?.Invoke();
            var active = resources;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, active.Shutdown.Token, creationCancellation);
            using var candidate = FfmpegOpenCandidate.TryOpen(
                sourcePath!, runtimeRoot, out var reopenFailure, out _, linked.Token,
                NativeOperationTimeout, mode: FfmpegOpenMode.Software, memoryHost: active.MemoryHost, trackLateCleanup: copyDeviceResources.TrackCleanup);
            if (candidate is null && reopenFailure == FfmpegOpenFailure.TimedOut)
            {
                throw new TimeoutException("FFmpeg software reopen cleanup remains owned by its source scope.");
            }

            if (candidate is null && reopenFailure == FfmpegOpenFailure.Cancelled)
            {
                throw new OperationCanceledException(linked.Token);
            }

            if (candidate is null
                || !FfmpegCandidateObserver.TryObserve(candidate, out var observation, out _, linked.Token)
                || observation is null)
            {
                linked.Token.ThrowIfCancellationRequested();
                return false;
            }
            var replacement = candidate.TakeDecodeResources();
            lock (cleanupGate)
            {
                if (Volatile.Read(ref disposeStarted) != 0)
                {
                    replacement.Dispose();
                    throw new OperationCanceledException(linked.Token);
                }
                Storage = observation.Storage;
                hardwareAdapterLuid = null;
                Geometry = observation.Geometry ?? DecodedVideoGeometry.Create(
                    observation.Storage.Width, observation.Storage.Height, 1, 1, 0);
                Volatile.Write(ref resources, replacement);
            }
            active.Dispose();
            return true;
        }

        internal void RetireAfterHardwareCopyFailure(Exception exception)
        {
            var recorded = Interlocked.CompareExchange(ref terminalFault, exception, null) ?? exception;
            lock (cleanupGate)
            {
                if (cleanupTask is not null)
                {
                    return;
                }

                requests.CompleteAdding();
                resources.Shutdown.Cancel();
                while (requests.TryTake(out var pending))
                {
                    pending.Completion.TrySetException(recorded);
                }

                _ = EnsureCleanupStarted();
            }
        }

        private DecodedFrameSelection DecodeCore(long requestedTicks, bool preferGpu, CancellationToken token,
            Func<DecodedStorageDescriptor, DecodedSourceColorEvidence, bool>? gpuEligible,
            bool allowSequential, string? cursorKey = null, bool allowIndexedSeek = true,
            bool requireGpuRoute = false, bool boundedPreview = false)
        {
            var target = Math.Clamp(requestedTicks, 0, Math.Max(0, DurationTicks - 1));
            var cursorInterval = sequentialCursorTiming;
            var ordinaryGap = GetSequentialMaxGap(cursorInterval.DurationTicks);
            var gap = Math.Max(0, target - cursorInterval.EndTicks);
            var extended = boundedPreview && allowSequential && sequentialCursorValid
                && sequentialCursorUsesPreview == usePreviewTimeline
                && sequentialCursorPreferGpu == preferGpu && sequentialCursorKey == cursorKey
                && target > sequentialLastRequestedTicks && gap > ordinaryGap
                && gap <= PreviewForwardDecodeBudget.MaximumGapTicks;
            var budget = extended ? (PreviewBudgetForTests?.Invoke() ?? new PreviewForwardDecodeBudget()) : null;
            if (extended && PreviewCountersEnabled)
            {
                Interlocked.Increment(ref PreviewForwardAttempts);
            }

            DecodedFrameSelection? result;
            try
            {
                result = DecodeCoreAttempt(requestedTicks, preferGpu, token, gpuEligible,
                allowSequential, cursorKey, allowIndexedSeek, requireGpuRoute, budget);
            }
            finally
            {
                if (budget is not null && PreviewCountersEnabled)
                {
                    Interlocked.Add(ref PreviewForwardPackets, budget.Packets);
                    Interlocked.Add(ref PreviewForwardReceives, budget.Receives);
                    Interlocked.Add(ref PreviewForwardFrames, budget.Frames);
                }
            }
            if (result is not null)
            {
                if (budget is not null && resources.Interrupt.ShouldInterrupt())
                {
                    result.Dispose();
                    ThrowNativeFailure(token, "Preview forward decode failed.");
                }
                if (extended && PreviewCountersEnabled)
                {
                    Interlocked.Increment(ref PreviewForwardResults);
                }

                return result;
            }
            // シーク前にパケットの finally と SelectedFrameOwner の片付けが済んでいる。
            // 元の要求トークンとネイティブ処理の期限を引き継ぎ、再試行で期限を延ばさない。
            if (budget is null)
            {
                throw new InvalidOperationException("decode-attempt-without-selection");
            }

            if (PreviewCountersEnabled)
            {
                Interlocked.Increment(ref PreviewForwardBudgetFallbacks);
            }

            token.ThrowIfCancellationRequested();
            ClearSequentialCursor();
            if (resources.Interrupt.ShouldInterrupt())
            {
                ThrowNativeFailure(token, "Preview forward budget exceeded its request deadline.");
            }

            var fallback = DecodeCoreAttempt(requestedTicks, preferGpu, token, gpuEligible,
                false, cursorKey, true, requireGpuRoute, null)
                ?? throw new InvalidOperationException("decode-seek-without-selection");
            if (resources.Interrupt.ShouldInterrupt())
            {
                fallback.Dispose();
                ThrowNativeFailure(token, "Preview indexed fallback failed.");
            }
            return fallback;
        }

        private static long GetSequentialMaxGap(long frameDuration) => frameDuration > long.MaxValue / 2
            ? long.MaxValue : Math.Max(frameDuration * 2, TimeSpan.FromMilliseconds(100).Ticks);

        private DecodedFrameSelection? DecodeCoreAttempt(long requestedTicks, bool preferGpu, CancellationToken token,
            Func<DecodedStorageDescriptor, DecodedSourceColorEvidence, bool>? gpuEligible,
            bool allowSequential, string? cursorKey = null, bool allowIndexedSeek = true,
            bool requireGpuRoute = false, PreviewForwardDecodeBudget? budget = null, long? earlierKeyframe = null)
        {
            var target = Math.Clamp(requestedTicks, 0, Math.Max(0, DurationTicks - 1));
            var packet = resources.Packet;
            var cursorInterval = sequentialCursorTiming;
            var cursorEnd = cursorInterval.EndTicks;
            var maxGap = GetSequentialMaxGap(cursorInterval.DurationTicks);
            if (budget is not null)
            {
                maxGap = Math.Max(maxGap, PreviewForwardDecodeBudget.MaximumGapTicks);
            }

            var continueSequential = allowSequential && sequentialCursorValid
                && sequentialCursorUsesPreview == usePreviewTimeline
                && sequentialCursorPreferGpu == preferGpu
                && string.Equals(sequentialCursorKey, cursorKey, StringComparison.Ordinal)
                && (usePreviewTimeline ? target >= sequentialLastRequestedTicks : target > sequentialLastRequestedTicks && target >= cursorEnd)
                && target - cursorEnd <= maxGap;
            var indexedSeek = !continueSequential && (earlierKeyframe.HasValue || allowIndexedSeek
                && target >= TimeSpan.TicksPerSecond);
            sequentialCursorValid = false;
            if (!continueSequential)
            {
                Interlocked.Increment(ref nativeSeekCount);
                ClearSequentialCursor();
                var origin = FfmpegFrameContractMapper.StreamOrigin(resources.Stream);
                var seekTimestamp = earlierKeyframe ?? (indexedSeek
                    ? StreamTimestampForTimelineTicks(resources.Stream, origin, target)
                    : origin);
                if (usePreviewTimeline && indexedSeek && !earlierKeyframe.HasValue)
                {
                    previewEarlierKeyframe = FindEarlierIndexedKeyframe(resources.Stream, seekTimestamp);
                }

                var seekOverride = FfmpegDecodeTestHooks.SeekOverride;
                var seekResult = seekOverride?.Invoke()
                    ?? ffmpeg.av_seek_frame(resources.Format, resources.StreamIndex,
                        seekTimestamp, ffmpeg.AVSEEK_FLAG_BACKWARD);
                if (seekResult < 0 && usePreviewTimeline && indexedSeek)
                {
                    throw new IOException("FFmpeg could not seek to the requested preview section.");
                }

                if (seekResult < 0 && indexedSeek)
                {
                    indexedSeek = false;
                    seekResult = seekOverride?.Invoke()
                        ?? ffmpeg.av_seek_frame(resources.Format, resources.StreamIndex,
                            origin, ffmpeg.AVSEEK_FLAG_BACKWARD);
                }
                if (seekResult < 0)
                {
                    ThrowNativeFailure(token, "FFmpeg seek failed.");
                }

                ffmpeg.avcodec_flush_buffers(resources.Decoder);
                resources.ResetSubmittedPacket();
                ffmpeg.av_packet_unref(packet);
                resources.UnrefDecodedFrame();
                DiscardOutputAfterSeek(token);
            }

            if (usePreviewTimeline && continueSequential
                && TrySelectPreviewFrame(target, preferGpu, token, gpuEligible, requireGpuRoute, out var retainedPreview))
            {
                sequentialLastRequestedTicks = target;
                sequentialCursorValid = true;
                return retainedPreview;
            }

            if (continueSequential && sequentialPendingFrame is { } pending)
            {
                var pendingInterval = pending.Timing;
                if (target < pendingInterval.TimelineTicks && sequentialLastCpuFrame is { } previous)
                {
                    sequentialCursorValid = true;
                    sequentialLastRequestedTicks = target;
                    return DecodedFrameSelection.FromCpu(previous);
                }
                if (pendingInterval.Covers(target))
                {
                    sequentialPendingFrame = null;
                    sequentialLastCpuFrame = pending.CpuFrame;
                    sequentialCursorTiming = pending.Timing;
                    sequentialLastRequestedTicks = target;
                    sequentialCursorValid = true;
                    return pending;
                }
            }

            using var selected = new SelectedFrameOwner(this, token, gpuEligible, requireGpuRoute);
            if (continueSequential && sequentialPendingFrame is { } future)
            {
                sequentialPendingFrame = null;
                selected.Replace(future);
            }
            else if (continueSequential && sequentialLastCpuFrame is { } last)
            {
                selected.Replace(DecodedFrameSelection.FromCpu(last));
            }
            var presentationIndex = continueSequential ? sequentialNextPresentationIndex : 0;
            if (continueSequential)
            {
                // パケット先読みが動かなかったか、動画以外のパケットを読んだ場合も、
                // コーデック側に出力が残り得る。追加の入力を送信し、このフレームに GPU 完了マーカーを置く前に、
                // 残っている出力を取り出す。
                prefetchedDecoderOutput = false;
                var buffered = DrainForTarget(target, preferGpu, allowSequential,
                    token, selected, ref presentationIndex, budget);
                if (buffered.BudgetExhausted)
                {
                    return null;
                }

                if (buffered.Decisive)
                {
                    // 現在のカーソルには受理済みの入力履歴がある。
                    // 未受理のパケットがあれば、後続の要求まで所有を維持する。
                    return FinishSelection(buffered, requestedTicks, target, preferGpu,
                        token, gpuEligible, allowSequential, continueSequential,
                        indexedSeek, presentationIndex, packetAccepted: true,
                        cursorKey: cursorKey, requireGpuRoute: requireGpuRoute);
                }
            }
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (budget is not null && !budget.TakePacket())
                {
                    return null;
                }

                FfmpegDecodeTestHooks.BeforeNativeRead?.Invoke(token);
                token.ThrowIfCancellationRequested();
                var read = hasPrefetchedPacket ? 0 : ffmpeg.av_read_frame(resources.Format, packet);
                hasPrefetchedPacket = false;
                if (read < 0)
                {
                    if (read != ffmpeg.AVERROR_EOF)
                    {
                        ThrowNativeFailure(token, $"FFmpeg packet read failed ({read}).");
                    }

                    while (true)
                    {
                        var sendOverride = FfmpegDecodeTestHooks.SendOverride;
                        var flush = sendOverride?.Invoke(true) ?? ffmpeg.avcodec_send_packet(resources.Decoder, null);
                        resources.ThrowMemoryFailure();
                        if (flush >= 0 || flush == ffmpeg.AVERROR_EOF)
                        {
                            break;
                        }

                        if (flush != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                        {
                            ThrowNativeFailure(token, "FFmpeg decoder flush failed.");
                        }

                        var drained = DrainForTarget(target, preferGpu, allowSequential,
                            token, selected, ref presentationIndex, budget);
                        if (drained.BudgetExhausted)
                        {
                            return null;
                        }

                        if (drained.Decisive)
                        {
                            return FinishSelection(drained, requestedTicks, target, preferGpu,
                                token, gpuEligible, allowSequential, continueSequential,
                                indexedSeek, presentationIndex, packetAccepted: false,
                                cursorKey: cursorKey, requireGpuRoute: requireGpuRoute, inputEnded: true);
                        }
                    }
                    while (true)
                    {
                        var drained = DrainForTarget(target, preferGpu, allowSequential,
                            token, selected, ref presentationIndex, budget);
                        if (drained.BudgetExhausted)
                        {
                            return null;
                        }

                        if (drained.Decisive)
                        {
                            return FinishSelection(drained, requestedTicks, target, preferGpu,
                                token, gpuEligible, allowSequential, continueSequential,
                                indexedSeek, presentationIndex, packetAccepted: false,
                                cursorKey: cursorKey, requireGpuRoute: requireGpuRoute, inputEnded: true);
                        }

                        if (drained.EndOfStream)
                        {
                            var final = selected.Take();
                            if (final is null && indexedSeek)
                            {
                                return DecodeCore(requestedTicks, preferGpu, token, gpuEligible,
                                    allowSequential: false, allowIndexedSeek: false,
                                    requireGpuRoute: requireGpuRoute);
                            }

                            if (final is null)
                            {
                                throw new InvalidDataException(
                                    "No decoded frame covers the requested presentation time.");
                            }

                            if (indexedSeek && final.Timing.TimelineTicks > target)
                            {
                                final.Dispose();
                                return DecodeCore(requestedTicks, preferGpu, token, gpuEligible,
                                    allowSequential: false, allowIndexedSeek: false,
                                    requireGpuRoute: requireGpuRoute);
                            }
                            return final;
                        }
                        if (drained.NeedsInput)
                        {
                            throw new InvalidDataException("FFmpeg decoder requested input after the terminal flush.");
                        }
                    }
                }
                var retainedPacket = false;
                try
                {
                    if (packet->stream_index != resources.StreamIndex)
                    {
                        continue;
                    }

                    while (true)
                    {
                        var sendOverride = FfmpegDecodeTestHooks.SendOverride;
                        var sent = sendOverride?.Invoke(false) ?? ffmpeg.avcodec_send_packet(resources.Decoder, packet);
                        resources.ThrowMemoryFailure();
                        if (sent >= 0)
                        {
                            resources.TrackSubmittedPacket(packet);
                            break;
                        }
                        if (sent != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                        {
                            ThrowNativeFailure(token, "FFmpeg packet submission failed.");
                        }

                        var drained = DrainForTarget(target, preferGpu, allowSequential,
                            token, selected, ref presentationIndex, budget);
                        if (drained.BudgetExhausted)
                        {
                            return null;
                        }

                        if (drained.Decisive)
                        {
                            if (allowSequential && drained.CanContinue)
                            {
                                // send_packet はこのパケットを受理していない。
                                // パケットの破棄で有効な復号カーソルが無効にならないよう、
                                // ワーカーが所有する既存の保留領域に所有権を移す。
                                hasPrefetchedPacket = prefetchedDecoderOutput = true;
                                retainedPacket = true;
                            }
                            return FinishSelection(drained, requestedTicks, target, preferGpu,
                                token, gpuEligible, allowSequential, continueSequential,
                                indexedSeek, presentationIndex, packetAccepted: false,
                                cursorKey: cursorKey, requireGpuRoute: requireGpuRoute,
                                packetRetained: retainedPacket);
                        }
                        if (!drained.NeedsInput)
                        {
                            throw new InvalidDataException("FFmpeg did not accept a retained packet after draining output.");
                        }
                    }
                    var result = DrainForTarget(target, preferGpu, allowSequential,
                        token, selected, ref presentationIndex, budget);
                    if (result.BudgetExhausted)
                    {
                        return null;
                    }

                    if (result.Decisive)
                    {
                        return FinishSelection(result, requestedTicks, target, preferGpu,
                            token, gpuEligible, allowSequential, continueSequential,
                            indexedSeek, presentationIndex, packetAccepted: true,
                            cursorKey: cursorKey, requireGpuRoute: requireGpuRoute);
                    }
                }
                finally
                {
                    // 引き渡し後は ClearSequentialCursor または後続の要求が参照を解放する。
                    // 再帰的な代替処理が共有パケットを所有する場合もある。
                    if (!retainedPacket && !hasPrefetchedPacket)
                    {
                        ffmpeg.av_packet_unref(packet);
                    }
                }
            }
        }

        private void DiscardOutputAfterSeek(CancellationToken token)
        {
            // 一部の HEVC 実装では avcodec_flush_buffers 後も出力 FIFO の内容が残る。
            // 新しいパケットを送っていない時点で取得できるフレームはシーク前の位置に属する。
            // 選択候補や完了フレームのキューには入れない。
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (resources.Interrupt.ShouldInterrupt())
                {
                    ThrowNativeFailure(token, "FFmpeg seek output reset exceeded its deadline.");
                }

                var received = FfmpegDecodeTestHooks.ReceiveOverride?.Invoke()
                    ?? ffmpeg.avcodec_receive_frame(resources.Decoder, resources.Frame);
                try
                {
                    resources.ThrowMemoryFailure();
                    if (received == ffmpeg.AVERROR(ffmpeg.EAGAIN) || received == ffmpeg.AVERROR_EOF)
                    {
                        return;
                    }

                    if (received < 0)
                    {
                        ThrowNativeFailure(token, "FFmpeg seek output reset failed.");
                    }

                    resources.TrackDecodedFrame();
                }
                finally
                {
                    resources.UnrefDecodedFrame();
                }
            }
        }

        private static long StreamTimestampForTimelineTicks(AVStream* stream, long origin,
            long timelineTicks)
        {
            var timeBase = stream->time_base;
            if (timeBase.num <= 0 || timeBase.den <= 0)
            {
                return origin;
            }

            var offset = Math.Floor(timelineTicks * (double)timeBase.den
                / (TimeSpan.TicksPerSecond * (double)timeBase.num));
            if (!double.IsFinite(offset) || offset >= long.MaxValue
                || (origin > 0 && offset >= long.MaxValue - origin))
            {
                return long.MaxValue;
            }

            return origin + (long)offset;
        }

        private DecodedFrameSelection FinishSelection(DrainResult result, long requestedTicks,
            long target, bool preferGpu, CancellationToken token,
            Func<DecodedStorageDescriptor, DecodedSourceColorEvidence, bool>? gpuEligible,
            bool allowSequential, bool continued, bool indexedSeek,
            int nextPresentationIndex, bool packetAccepted,
            string? cursorKey, bool requireGpuRoute, bool packetRetained = false, bool inputEnded = false)
        {
            var frame = result.Frame!;
            var chosenStart = usePreviewTimeline ? previewTimeline.GetStart(frame.Timing) : frame.Timing.TimelineTicks;
            if (!selectingPrefetchFrame && (continued || indexedSeek) && chosenStart > target)
            {
                // GPU 経路のカーソルは前回のフレームを要求間で保持しない。
                // 時刻の空白により要求より先のフレームだけが得られた場合は、
                // まずインデックスを使ったシークで手前のフレームを取り直す。
                // それでも先のフレームしか得られなければ、先頭から一回だけ再生し直す。
                // どちらの再試行でも、要求時刻に合うか確認できない先のフレームを返さず、期限も延ばさない。
                frame.Dispose();
                result.FutureFrame?.Dispose();
                if (usePreviewTimeline)
                {
                    var earlier = previewEarlierKeyframe;
                    ClearSequentialCursor();
                    if (!earlier.HasValue)
                    {
                        throw new IOException("No earlier indexed keyframe can resolve the preview request.");
                    }

                    return DecodeCoreAttempt(requestedTicks, preferGpu, token, gpuEligible,
                        allowSequential, cursorKey, requireGpuRoute: requireGpuRoute,
                        budget: new PreviewForwardDecodeBudget(packets: 4096, receives: 8192, frames: 1024),
                        earlierKeyframe: earlier)
                        ?? throw new TimeoutException("Recovering the preview frame exceeded the earlier keyframe decode budget.");
                }
                return DecodeCore(requestedTicks, preferGpu, token, gpuEligible,
                    allowSequential: false, allowIndexedSeek: continued,
                    requireGpuRoute: requireGpuRoute);
            }
            // 入力末尾の取り出しもこのカーソルで処理する。
            // ここで無効にすると、利用側がまだ要求していない完了済みの先読みフレームも失われる。
            if (allowSequential && (packetAccepted || packetRetained || inputEnded) && result.CanContinue)
            {
                sequentialCursorTiming = (usePreviewTimeline ? PreviewCursorTiming : null) ?? frame.Timing;
                sequentialLastRequestedTicks = target;
                sequentialCursorUsesPreview = usePreviewTimeline;
                sequentialNextPresentationIndex = nextPresentationIndex;
                sequentialCursorKey = cursorKey;
                sequentialCursorPreferGpu = preferGpu;
                sequentialLastCpuFrame = usePreviewTimeline ? null : frame.CpuFrame;
                sequentialPendingFrame = result.FutureFrame;
                sequentialCursorValid = true;
            }
            else
            {
                result.FutureFrame?.Dispose();
                ClearSequentialCursor();
            }
            return frame;
        }

        private void ClearSequentialCursor()
        {
            lock (packetPrefetchGate)
            {
                ClearRawCursorTicket();
                ClearPacketPrefetchCandidateLocked();
            }
            try
            {
                framePrefetch.Dispose();
            }
            finally
            {
                ClearPreviewFrames();
                if (hasPrefetchedPacket)
                {
                    ffmpeg.av_packet_unref(resources.Packet);
                }

                hasPrefetchedPacket = false;
                prefetchedDecoderOutput = false;
                sequentialCursorValid = false;
                sequentialCursorKey = null;
                sequentialLastCpuFrame = null;
                var pending = sequentialPendingFrame;
                sequentialPendingFrame = null;
                pending?.Dispose();
            }
        }

        private DrainResult DrainForTarget(long target, bool preferGpu, bool retainFuture,
            CancellationToken token,
            SelectedFrameOwner selected, ref int presentationIndex, PreviewForwardDecodeBudget? budget = null)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (budget is not null && (!budget.HasFrameCapacity || !budget.TakeReceive()))
                {
                    return DrainResult.BudgetStop;
                }

                var receiveOverride = FfmpegDecodeTestHooks.ReceiveOverride;
                var frame = resources.Frame;
                var received = receiveOverride?.Invoke() ?? ffmpeg.avcodec_receive_frame(resources.Decoder, frame);
                resources.ThrowMemoryFailure();
                if (received == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    return DrainResult.NeedInput;
                }

                if (received == ffmpeg.AVERROR_EOF)
                {
                    return usePreviewTimeline ? FinishPreviewDrain(target, preferGpu, token, selected)
                        : new DrainResult(selected.HasFrame, true, false, false, selected.Take(), null);
                }

                if (received < 0)
                {
                    ThrowNativeFailure(token, "FFmpeg frame receive failed.");
                }

                resources.TrackDecodedFrame();
                try
                {
                    if (budget is not null && !budget.TakeFrame())
                    {
                        return DrainResult.BudgetStop;
                    }

                    if (resources.HasObservedHardwareFrame
                        && !FfmpegD3D11VaDecoder.IsHardwareFrame(frame))
                    {
                        throw new InvalidDataException(
                            "The changed D3D11VA frame format cannot use the video-input path.");
                    }

                    if (!FfmpegFrameContractMapper.TryCreateTiming(resources.Stream, frame, out var timing))
                    {
                        throw new InvalidDataException("The decoded frame has no usable timestamp or duration.");
                    }

                    if (usePreviewTimeline && !selectingPrefetchFrame)
                    {
                        var preview = ObservePreviewFrame(frame, timing, presentationIndex++, target, preferGpu, token, selected);
                        if (preview is { } resolved)
                        {
                            return resolved;
                        }

                        continue;
                    }
                    var end = timing.EndTicks;
                    if (selectingPrefetchFrame)
                    {
                        // 先読みでは前回の継続時間から PTS を推定せず、表示順で次の出力を取り出す。
                        // 固定フレームレートでも丸めにより一刻みの空白が生じる。
                        // この空白だけでシークや先頭からの再生を行わない。
                        var next = MaterializeFrame(frame, timing, presentationIndex++, preferGpu,
                            token, selected.GpuEligible, selected.RequireGpuRoute);
                        return new DrainResult(true, false, false, true, next, null);
                    }
                    if (preferGpu && timing.TimelineTicks > target && selected.HasFrame)
                    {
                        return new DrainResult(true, false, false, false, selected.Take(), null);
                    }

                    if (preferGpu && FfmpegD3D11VaDecoder.IsHardwareFrame(frame)
                        && timing.TimelineTicks <= target && target >= end)
                    {
                        selected.ReplaceRetained(frame, timing, presentationIndex++);
                        continue;
                    }
                    var current = MaterializeFrame(frame, timing, presentationIndex++, preferGpu,
                        token, selected.GpuEligible, selected.RequireGpuRoute);
                    if (timing.TimelineTicks > target)
                    {
                        if (!selected.HasFrame)
                        {
                            return new DrainResult(true, false, false, false, current, null);
                        }

                        if (retainFuture && !preferGpu)
                        {
                            return new DrainResult(true, false, false, true, selected.Take(), current);
                        }

                        current.Dispose();
                        return new DrainResult(true, false, false, false, selected.Take(), null);
                    }
                    if (target < end)
                    {
                        selected.Clear();
                        return new DrainResult(true, false, false, true, current, null);
                    }
                    selected.Replace(current);
                }
                finally
                {
                    resources.UnrefDecodedFrame();
                }
            }
        }

        private DecodedFrameSelection MaterializeFrame(AVFrame* frame, DecodedFrameTiming timing,
            int presentationIndex, bool preferGpu, CancellationToken token,
            Func<DecodedStorageDescriptor, DecodedSourceColorEvidence, bool>? gpuEligible,
            bool requireGpuRoute = false)
        {
            token.ThrowIfCancellationRequested();
            if (resources.IsVulkanProResConfigured)
            {
                if (!FfmpegVulkanFrame.Supports(frame))
                {
                    throw new InvalidDataException("The ProRes decoder stopped producing shareable Vulkan frames.");
                }

                var storage = FfmpegFrameContractMapper.CreateStorage(frame, resources);
                var evidence = FfmpegFrameContractMapper.CreateColorEvidence(resources, frame);
                return DecodedFrameSelection.TakingVulkan(FfmpegVulkanFrame.Retain(frame), storage, evidence, timing, presentationIndex);
            }

            var hardware = FfmpegD3D11VaDecoder.IsHardwareFrame(frame);
            if (hardware)
            {
                FfmpegD3D11VaFramePoolMemory.Admit(frame);
            }

            var frameStorage = FfmpegFrameContractMapper.CreateStorage(frame, resources);
            var colorEvidence = FfmpegFrameContractMapper.CreateColorEvidence(resources, frame);
            if (hardware)
            {
                FfmpegDecodeTestHooks.BeforeGpuSurfaceCopy?.Invoke((nint)frame, token);
            }

            if (preferGpu && hardware)
            {
                // 入力を開いた後に解像度が変わる場合がある。
                // GPU のコピー先を確保する前に、実際のフレームの寸法を検査する。
                if (activePrefetchMemory is { } memory
                    && PrefetchCopyBytes(frameStorage) > memory.ByteCount)
                {
                    throw new InvalidDataException("The speculative frame exceeds its reserved texture capacity.");
                }

                if (gpuEligible is not null && !gpuEligible(frameStorage, colorEvidence))
                {
                    if (requireGpuRoute)
                    {
                        throw new InvalidDataException(
                            "The hardware frame cannot use the selected GPU color route.");
                    }
                }
                else
                {
                    var copyState = D3D11VaCopyState.BeforeSubmission;
                    try
                    {
                        var input = FfmpegD3D11VaSurfaceCopier.Copy(frame, token,
                            state => copyState = state, copyDeviceResources, deferredCopyRequest,
                            VideoFramePrefetchBudget.RetainForPending(activePrefetchMemory, activePrefetchAdmission));
                        try
                        {
                            return DecodedFrameSelection.TakingGpu(input, frameStorage,
                                colorEvidence, timing, presentationIndex);
                        }
                        catch
                        {
                            input.Dispose();
                            throw;
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (FfmpegD3D11VaCopyException) { throw; }
                    catch (InputMemoryLimitException) { throw; }
                    catch (OutOfMemoryException) { throw; }
                    catch (Exception error) when (error.HResult == unchecked((int)0x8007000E))
                    {
                        throw new InputMemoryLimitException("decoder-copy-native-allocation", error);
                    }
                    catch (Exception error) when (copyState == D3D11VaCopyState.BeforeSubmission)
                    {
                        if (requireGpuRoute)
                        {
                            throw new InvalidDataException(
                                "The hardware frame could not enter the selected GPU color route.", error);
                        }
                    }
                }
            }

            if (hardware)
            {
                throw new InvalidDataException("The hardware frame requires a software decoder for CPU pixels.");
            }

            var observed = FfmpegFrameContractMapper.CreateStorage(frame, resources);
            return DecodedFrameSelection.FromCpu(FfmpegCpuFrameCopier.CopyFrame(
                frame, observed,
                colorEvidence,
                timing, presentationIndex, resources.MemoryHost?.CpuMemory));
        }

        private void ThrowNativeFailure(CancellationToken token, string message)
        {
            token.ThrowIfCancellationRequested();
            if (resources.Interrupt.ShouldInterrupt())
            {
                throw new TimeoutException($"{message} The FFmpeg operation exceeded its deadline.");
            }

            throw new InvalidDataException(message);
        }
    }
}
