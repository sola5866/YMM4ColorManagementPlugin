using FFmpeg.AutoGen;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Session
{
    internal sealed unsafe partial class FfmpegDecodeSession
    {
        /// <summary>
        /// フレームの公開処理がデコーダーのデバイスを使い終えた後に、取消可能な先読みをキューに積む。
        /// ネイティブのパケット処理は復号ワーカーが行う。
        /// </summary>
        internal bool QueuePacketPrefetch(DecodedFrameSelection publishedFrame)
        {
            lock (packetPrefetchGate)
            {
                if (Volatile.Read(ref disposeStarted) != 0 || Volatile.Read(ref terminalFault) is not null
                    || packetPrefetchCandidate is not { } request
                    || request.PrefetchQueued
                    || !ReferenceEquals(request.PrefetchSelection, publishedFrame)
                    || request.Generation != latestDecodeGeneration
                    || requests.Count != 0)
                {
                    return false;
                }

                request.PrefetchQueued = true;
                try
                {
                    requests.Add(request);
                    return true;
                }
                catch (InvalidOperationException) when (Volatile.Read(ref disposeStarted) != 0
                    || requests.IsAddingCompleted)
                {
                    ClearPacketPrefetchCandidateLocked();
                    return false;
                }
            }
        }

        private void ClearPacketPrefetchCandidateLocked()
        {
            if (packetPrefetchCandidate is { } candidate)
            {
                candidate.PrefetchSelection = null;
            }

            packetPrefetchCandidate = null;
        }

        /// <summary>
        /// 接続終了後に未使用の準備済みコピーを復号ワーカーで返却する。
        /// バックエンドを保持しているネイティブキャッシュは維持する。
        /// </summary>
        internal void DiscardFramePrefetch()
        {
            lock (packetPrefetchGate)
            {
                ClearPacketPrefetchCandidateLocked();
                ++latestDecodeGeneration;
                packetPrefetchCancellation?.Cancel();
                if (Volatile.Read(ref disposeStarted) != 0 || Volatile.Read(ref terminalFault) is not null)
                {
                    return;
                }

                var release = new DecodeRequest(0, false, false, false, false, null,
                    CancellationToken.None, null, 0, false, false, false)
                {
                    ClearReadyFrames = true
                };
                try
                {
                    requests.Add(release);
                }
                catch (InvalidOperationException) when (Volatile.Read(ref disposeStarted) != 0 || requests.IsAddingCompleted)
                {
                    return;
                } // 終了時にも、ワーカーの finally が同じキューを片付ける。
            }
        }

        private void PrefetchFrame(DecodeRequest request, DecodedFrameTiming published, PreviewNativeFrame? following = null)
        {
            if (!request.PreferGpu || !request.AllowSequential || !request.DeferCopyCompletion
                || request.RequireSoftware || request.CursorKey is null || !sequentialCursorValid
                || !resources.HasObservedHardwareFrame || framePrefetchDisabled)
            {
                return;
            }

            var publishedEnd = published.EndTicks;
            // プレビューは既に復号した隣接フレーム一枚のコピーだけを準備する。
            // 選択用の PTS とネイティブデコーダーの位置は変えない。
            if (following is not null && (framePrefetch.Count != 0
                || !FfmpegD3D11VaDecoder.IsHardwareFrame(following.Frame)))
            {
                return;
            }

            var start = following is null
                ? Math.Max(publishedEnd, framePrefetch.EndTicks) : previewTimeline.GetStart(following.Timing);
            if (published.DurationTicks <= 0 || start >= DurationTicks)
            {
                return;
            }

            var horizon = publishedEnd > long.MaxValue - DecodedFramePrefetchBuffer.HorizonTicks
                ? long.MaxValue : publishedEnd + DecodedFramePrefetchBuffer.HorizonTicks;
            CancellationTokenSource cancellation;
            lock (packetPrefetchGate)
            {
                if (requests.Count != 0 || Volatile.Read(ref disposeStarted) != 0
                    || Volatile.Read(ref terminalFault) is not null || request.Generation != latestDecodeGeneration
                    || creationCancellation.IsCancellationRequested)
                {
                    return;
                }

                cancellation = CancellationTokenSource.CreateLinkedTokenSource(resources.Shutdown.Token, creationCancellation);
                packetPrefetchCancellation = cancellation;
                activeFramePrefetchKey = request.CursorKey;
                // 復号は要求より数フレーム先まで進んでいる場合がある。
                // 新しい要求は、現在の復号位置より先かではなく、先読みを許可した公開済み要求より先かで判定する。
                // 順方向の要求でも、既に準備済みキューに積んだ
                // 早い位置のフレームが必要になる場合がある。
                activeFramePrefetchDemandTicks = request.RequestedTicks;
            }
            var active = resources;
            try
            {
                active.Interrupt.BeginRequest(cancellation.Token, NativeOperationTimeout);
                framePrefetch.Begin(request.CursorKey);
                while (framePrefetch.Count < DecodedFramePrefetchBuffer.FrameLimit && start < horizon && start < DurationTicks)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    // 一回のコピー完了を区切りに、先読みを中断できる。
                    // どれかの入力ソースに必須の復号や公開処理が残っている間は、新しい先読みコマンドを出さない。
                    lock (packetPrefetchGate)
                    {
                        if (requests.Count != 0 || request.Generation != latestDecodeGeneration)
                        {
                            break;
                        }
                    }

                    using var admission = VideoFramePrefetchBudget.TryBeginSpeculation();
                    if (admission is null)
                    {
                        break;
                    }
                    // 先読み枠の使用量は実際のコピー用メモリ予約と別に管理する。
                    // コピー時に観測した形式と、アダプターで共有する容量を使う。
                    var reservedBytes = PrefetchReservationBytesForTests?.Invoke(Storage)
                        ?? PrefetchCopyBytes(Storage);
                    var capacity = GetPrefetchCapacity();
                    var optionalBytes = capacity is null ? 0 : copyDeviceResources.GetOptionalCacheBytes(capacity);
                    var memory = capacity is null ? null :
                        prefetchMemory.TryReserve(reservedBytes, optionalBytes / 2,
                            optionalBytes, capacity.AdapterLuid);
                    if (memory is null)
                    {
                        break;
                    }

                    DecodedFrameSelection? selected = null;
                    // 必須の復号コピーは全形式で後段変換の完了値を使える。
                    // 変換が未確定の先読みは、AVFrame の保持を増やさないよう従来どおり NV12 だけ待機を繰り延べる。
                    var queueCopy = following is not null && Storage.Storage == DecodedPixelStorage.Nv12;
                    try
                    {
                        BeforeFramePrefetchForTests?.Invoke(cancellation.Token);
                        activePrefetchMemory = memory;
                        activePrefetchAdmission = queueCopy ? null : admission;
                        if (queueCopy)
                        {
                            deferredCopyRequest = new DeferredGpuCopyRequest(default, active.Shutdown.Token,
                                RetireAfterHardwareCopyFailure, creationCancellation);
                        }
                        selectingPrefetchFrame = true;
                        selected = following is null
                            ? DecodeCore(start, preferGpu: true, cancellation.Token, static (_, _) => true,
                                allowSequential: true, request.CursorKey, requireGpuRoute: true)
                            : MaterializeFrame(following.Frame, following.Timing, following.Index, preferGpu: true,
                                cancellation.Token, static (_, _) => true, requireGpuRoute: true);
                        cancellation.Token.ThrowIfCancellationRequested();
                        if (selected.GpuInput is not { } input || !queueCopy && input is IQueuedDecodedGpuInput)
                        {
                            break;
                        }

                        if (PrefetchCopyBytes(selected.Storage) > reservedBytes)
                        {
                            break;
                        }

                        var end = selected.Timing.EndTicks;
                        // 同じ時刻区間のフレームでバッファーが埋まらないよう、
                        // 順方向に進まない出力は採用しない。
                        if (following is null && end <= start)
                        {
                            break;
                        }

                        framePrefetch.Begin(request.CursorKey);
                        var owned = selected;
                        selected = null;
                        var reservation = memory;
                        memory = null;
                        if (!framePrefetch.Add(owned, reservation, allowQueuedCopy: queueCopy))
                        {
                            break;
                        }

                        if (following is not null)
                        {
                            Interlocked.Increment(ref previewFramePrefetchPreparations);
                            break;
                        }
                        start = end;
                        if (!sequentialCursorValid)
                        {
                            break;
                        }
                    }
                    finally
                    {
                        activePrefetchMemory = null;
                        activePrefetchAdmission = null;
                        deferredCopyRequest = null;
                        selectingPrefetchFrame = false;
                        try
                        {
                            selected?.Dispose();
                        }
                        finally { memory?.Dispose(); }
                    }
                }
            }
            catch (FfmpegD3D11VaCopyException error)
            {
                // 完了の購読者に通知する前に、先読みの受付を閉じる。
                // これにより、先読み側の finally とワーカー側の catch の間に新しい要求が入り込むのを防ぐ。
                RetireAfterHardwareCopyFailure(error);
                throw;
            }
            catch (Exception error) when (error is OperationCanceledException or InputMemoryLimitException or OutOfMemoryException)
            {
                if (following is null)
                {
                    ClearSequentialCursor();
                }
            }
            catch (Exception)
            {
                // 先読みで入力末尾や未対応フレームに達しても、公開済みフレームは有効。
                // 次に実際の要求が来たときは通常の復号経路を使う。
                if (following is null)
                {
                    ClearSequentialCursor();
                    framePrefetchDisabled = true;
                }
            }
            finally
            {
                active.Interrupt.EndRequest();
                lock (packetPrefetchGate)
                {
                    packetPrefetchCancellation = null;
                    activeFramePrefetchKey = null;
                }
                cancellation.Dispose();
            }
        }

        private InputGpuMemoryBudget? GetPrefetchCapacity()
        {
            var host = resources.MemoryHost;
            var capacity = hardwareAdapterLuid is long luid ? host?.GetAdapterMemory(luid) : null;
            return capacity;
        }

        private static long PrefetchCopyBytes(DecodedStorageDescriptor storage)
        {
            var format = storage.Storage switch
            {
                DecodedPixelStorage.Nv12 => Format.NV12,
                DecodedPixelStorage.P010 => Format.P010,
                DecodedPixelStorage.P012 => Format.P016,
                DecodedPixelStorage.Yuy2 => Format.YUY2,
                DecodedPixelStorage.Y210 => Format.Y210,
                DecodedPixelStorage.Y212 => Format.Y216,
                DecodedPixelStorage.Ayuv => Format.AYUV,
                DecodedPixelStorage.Y410 => Format.Y410,
                DecodedPixelStorage.Y412 => Format.Y416,
                DecodedPixelStorage.Bgra => Format.B8G8R8A8_UNorm,
                DecodedPixelStorage.Rgba => Format.R8G8B8A8_UNorm,
                DecodedPixelStorage.X2Bgr10Le => Format.R10G10B10A2_UNorm,
                _ => throw new NotSupportedException("No copied GPU storage for speculative frame.")
            };
            return FfmpegD3D11VaPendingCopy.CopyByteCount(format, storage.Width, storage.Height);
        }

        private DecodedFrameSelection? TakePrefetchedFrame(DecodeRequest request)
        {
            request.CancellationToken.ThrowIfCancellationRequested();
            creationCancellation.ThrowIfCancellationRequested();
            if (!CanUseFramePrefetch(request, framePrefetch.CursorKey)
                || sequentialCursorUsesPreview
                || request.Generation != Volatile.Read(ref latestDecodeGeneration))
            {
                framePrefetch.Dispose();
                return null;
            }
            using var entry = framePrefetch.Take(request.RequestedTicks, request.CursorKey);
            if (entry is null)
            {
                return null;
            }

            var selected = entry.Selection;
            if (request.GpuEligible?.Invoke(selected.Storage, selected.ColorEvidence) != true)
            {
                framePrefetch.Dispose();
                return null;
            }
            request.CancellationToken.ThrowIfCancellationRequested();
            // カーソルは最後に復号した位置のまま維持する。
            // 準備済みバッファーの手前のフレームを採用しても、時刻とインデックスを戻さない。
            var result = entry.Transfer(request.CancellationToken, creationCancellation, resources.Shutdown.Token);
            Interlocked.Increment(ref framePrefetchAdoptions);
            return result;
        }

        private static bool CanUseFramePrefetch(DecodeRequest request, string? key) =>
            key is not null && request.PreferGpu && request.AllowSequential
            && request.DeferCopyCompletion && request.PrefetchNextFrame && !request.RequireSoftware
            && string.Equals(request.CursorKey, key, StringComparison.Ordinal);

        private void PrefetchOnePacket(DecodeRequest request)
        {
            if (!request.PrefetchNextPacket || !request.PreferGpu || !request.AllowSequential
                || request.RequireSoftware || request.CursorKey is null || !sequentialCursorValid
                || !resources.HasObservedHardwareFrame || packetPrefetchDisabled
                || hasPrefetchedPacket || prefetchedDecoderOutput)
            {
                return;
            }

            CancellationTokenSource cancellation;
            lock (packetPrefetchGate)
            {
                if (requests.Count != 0 || Volatile.Read(ref disposeStarted) != 0
                    || Volatile.Read(ref terminalFault) is not null
                    || request.Generation != latestDecodeGeneration
                    || request.CancellationToken.IsCancellationRequested || creationCancellation.IsCancellationRequested)
                {
                    return;
                }

                cancellation = CancellationTokenSource.CreateLinkedTokenSource(resources.Shutdown.Token, creationCancellation);
                packetPrefetchCancellation = cancellation;
                if (usePreviewTimeline)
                {
                    activeFramePrefetchKey = request.CursorKey;
                    activeFramePrefetchDemandTicks = request.RequestedTicks;
                }
            }
            var active = resources;
            var keepPacket = false;
            try
            {
                active.Interrupt.BeginRequest(cancellation.Token, NativeOperationTimeout);
                BeforePacketPrefetchForTests?.Invoke(cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                // 動画以外のパケットも含め、デマルチプレクサーからは一回だけ読む。
                // 先読みではフラッシュ、フレームの実体化、適格性を判定するデリゲートの呼び出しを行わない。
                var read = ffmpeg.av_read_frame(active.Format, active.Packet);
                if (read == ffmpeg.AVERROR_EOF)
                {
                    return;
                }

                if (read < 0)
                {
                    ThrowNativeFailure(cancellation.Token, $"FFmpeg packet prefetch failed ({read}).");
                }

                hasPrefetchedPacket = true;
                cancellation.Token.ThrowIfCancellationRequested();
                if (active.Packet->stream_index != active.StreamIndex)
                {
                    return;
                }

                var sent = FfmpegDecodeTestHooks.SendOverride?.Invoke(false)
                    ?? ffmpeg.avcodec_send_packet(active.Decoder, active.Packet);
                active.ThrowMemoryFailure();
                if (sent >= 0)
                {
                    active.TrackSubmittedPacket(active.Packet);
                    prefetchedDecoderOutput = true;
                    Interlocked.Increment(ref packetPrefetches);
                    Interlocked.Increment(ref packetPrefetchSuccessCount);
                }
                else if (sent == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    // 既に受理された入力の出力がバッファーに残っている。
                    // 次の取り出しでフレームが見つかっても、未受理のパケットは保持する。
                    prefetchedDecoderOutput = true;
                    keepPacket = true;
                }
                else
                {
                    ThrowNativeFailure(cancellation.Token, $"FFmpeg prefetched packet submission failed ({sent}).");
                }

                cancellation.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref packetPrefetchCancelCount);
                ClearSequentialCursor();
            }
            catch (Exception exception)
            {
                ClearSequentialCursor();
                packetPrefetchDisabled = true;
                Interlocked.Increment(ref packetPrefetchFailureCount);
                VideoInputRuntimeDiagnostics.Write(new
                {
                    kind = "decoder-packet-prefetch-failed",
                    processId = Environment.ProcessId,
                    error = exception.ToString()
                });
            }
            finally
            {
                if (!keepPacket || !prefetchedDecoderOutput)
                {
                    ffmpeg.av_packet_unref(active.Packet);
                    hasPrefetchedPacket = false;
                }
                active.Interrupt.EndRequest();
                lock (packetPrefetchGate)
                {
                    packetPrefetchCancellation = null;
                    activeFramePrefetchKey = null;
                }
                cancellation.Dispose();
                AfterPacketPrefetchForTests?.Invoke();
            }
        }
    }
}
