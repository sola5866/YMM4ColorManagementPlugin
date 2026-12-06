using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding;
// フレーム要求、シーク、取消を含む復号ワーカーの実行を管理する。
using FFmpeg.AutoGen;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.Vulkan;
using System.Collections.Concurrent;
using System.IO;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Cpu;

using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;
using Vortice.DXGI;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Session
{
    internal sealed unsafe partial class FfmpegDecodeSession : IDisposable
    {
        private static readonly TimeSpan NativeOperationTimeout = TimeSpan.FromSeconds(10);
        private FfmpegDecodeResources resources;
        private readonly FfmpegD3D11VaCopyDeviceResourcePool copyDeviceResources;
        private readonly string? sourcePath;
        private readonly string? runtimeRoot;
        private readonly CancellationToken creationCancellation;
        private long? hardwareAdapterLuid;
        private readonly BlockingCollection<DecodeRequest> requests = new();
        private readonly Task worker;
        private readonly object cleanupGate = new();
        private Task? cleanupTask;
        private Exception? terminalFault;
        // このカーソルを読み書きするのは復号ワーカーだけ。要求が取り消されたか失敗した場合は無効にし、
        // 次の要求はシークから始める。
        private bool sequentialCursorValid;
        private DecodedFrameTiming sequentialCursorTiming;
        private long sequentialLastRequestedTicks;
        private int sequentialNextPresentationIndex;
        private string? sequentialCursorKey;
        private bool sequentialCursorPreferGpu;
        private object? rawCursorTicket;
        private FfmpegDecodeResources? rawCursorResources;
        private long rawCursorGeneration;
        private static long rawCursorTransfers;
        internal static long RawCursorTransfers => Interlocked.Read(ref rawCursorTransfers);
        private DecodedFrame? sequentialLastCpuFrame;
        private DecodedFrameSelection? sequentialPendingFrame;
        // resources.Packet はワーカーが所有する。スレッド間で共有するのはこのロックと CTS だけ。
        private readonly object packetPrefetchGate = new();
        private CancellationTokenSource? packetPrefetchCancellation;
        private DecodeRequest? packetPrefetchCandidate;
        private long latestDecodeGeneration;
        private bool hasPrefetchedPacket;
        private bool prefetchedDecoderOutput;
        private bool packetPrefetchDisabled;
        private readonly DecodedFramePrefetchBuffer framePrefetch = new();
        private readonly VideoFramePrefetchBudget.Account prefetchMemory = new();
        private string? activeFramePrefetchKey;
        private long activeFramePrefetchDemandTicks;
        private VideoFramePrefetchBudget.Reservation? activePrefetchMemory, activePrefetchAdmission;
        private bool selectingPrefetchFrame;
        private bool framePrefetchDisabled;
        private long framePrefetchAdoptions;
        private long packetPrefetches;
        private static long packetPrefetchSuccessCount, packetPrefetchCancelCount, packetPrefetchFailureCount, nativeSeekCount;
        internal static long PacketPrefetchSuccessCount => Interlocked.Read(ref packetPrefetchSuccessCount);
        internal static long PacketPrefetchCancelCount => Interlocked.Read(ref packetPrefetchCancelCount);
        internal static long PacketPrefetchFailureCount => Interlocked.Read(ref packetPrefetchFailureCount);
        internal static long NativeSeekCount => Interlocked.Read(ref nativeSeekCount);
        internal static bool PreviewCountersEnabled = Environment.GetEnvironmentVariable("YMM4_VIDEO_PREVIEW_COUNTERS") == "1";
        internal static long PreviewForwardAttempts, PreviewForwardResults, PreviewForwardBudgetFallbacks,
            PreviewForwardPackets, PreviewForwardReceives, PreviewForwardFrames, PreviewSpeculativeStartsSuppressed;
        internal Func<PreviewForwardDecodeBudget>? PreviewBudgetForTests
        {
            get; set;
        }
        internal long PacketPrefetches => Interlocked.Read(ref packetPrefetches);
        internal Action<CancellationToken>? BeforePacketPrefetchForTests
        {
            get; set;
        }
        internal Action? AfterPacketPrefetchForTests
        {
            get; set;
        }
        internal Action<CancellationToken>? BeforeFramePrefetchForTests
        {
            get; set;
        }
        internal Action? AfterFramePrefetchForTests
        {
            get; set;
        }
        internal Func<DecodedStorageDescriptor, long>? PrefetchReservationBytesForTests
        {
            get; set;
        }
        internal long FramePrefetchAdoptions => Interlocked.Read(ref framePrefetchAdoptions);
        internal long PrefetchBytes => prefetchMemory.Bytes;
        private int disposeStarted;
        private int disposed;

        internal FfmpegDecodeSession(FfmpegDecodeResources resources,
            DecodedStorageDescriptor storage,
            long durationTicks,
            DecodedVideoGeometry? geometry = null,
            string? sourcePath = null,
            string? runtimeRoot = null,
            long? hardwareAdapterLuid = null, CancellationToken creationCancellation = default)
        {
            this.resources = resources;
            copyDeviceResources = new(resources.MemoryHost);
            this.sourcePath = sourcePath;
            this.runtimeRoot = runtimeRoot;
            this.creationCancellation = creationCancellation;
            this.hardwareAdapterLuid = hardwareAdapterLuid;
            Storage = storage;
            Geometry = geometry ?? DecodedVideoGeometry.Create(storage.Width, storage.Height, 1, 1, 0);
            if (Geometry.CodedWidth != storage.Width || Geometry.CodedHeight != storage.Height)
            {
                throw new InvalidDataException("The source geometry and decoded storage disagree.");
            }

            DurationTicks = durationTicks;
            var stream = resources.Stream;
            previewTimeline = new(stream->r_frame_rate, stream->avg_frame_rate, stream->time_base);
            FfmpegDecodeTestHooks.BeforeWorkerStart?.Invoke();
            worker = Task.Factory.StartNew(WorkerLoop, CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Interlocked.Increment(ref liveSessions);
        }

        internal static FfmpegDecodeSession CreateTakingCandidate(
            FfmpegOpenCandidate candidate,
            DecodedSourceObservation observation,
            string? sourcePath = null,
            string? runtimeRoot = null, CancellationToken creationCancellation = default, Action<Task>? trackCleanup = null)
        {
            ArgumentNullException.ThrowIfNull(candidate);
            ArgumentNullException.ThrowIfNull(observation);
            var resources = candidate.TakeDecodeResources();
            try
            {
                return new FfmpegDecodeSession(
                    resources, observation.Storage, observation.DurationTicks, observation.Geometry,
                    sourcePath, runtimeRoot, observation.HardwareAdapterLuid, creationCancellation);
            }
            catch (Exception primary)
            {
                try
                {
                    resources.Dispose();
                }
                catch (Exception cleanup)
                {
                    var error = new AggregateException("FFmpeg decoder construction cleanup failed.", primary, cleanup);
                    trackCleanup?.Invoke(Task.FromException(error));
                    throw error;
                }
                throw;
            }
        }

        private static int liveSessions;
        internal static int LiveSessions => Volatile.Read(ref liveSessions);
        internal DecodedStorageDescriptor Storage
        {
            get; private set;
        }
        internal DecodedVideoGeometry Geometry
        {
            get; private set;
        }
        internal bool IsVulkanProResDecoder => Volatile.Read(ref resources).IsVulkanProResConfigured;

        internal bool IsHardwareDecoder => Volatile.Read(ref resources).HasObservedHardwareFrame;
        internal long? HardwareAdapterLuid => hardwareAdapterLuid;
        internal long DurationTicks
        {
            get;
        }
        internal DecodedFrame DecodeFrame(long requestedTicks, CancellationToken cancellationToken = default)
        {
            using var selection = DecodeSelectedFrame(requestedTicks, preferGpu: false,
                cancellationToken, null, allowSequential: false, requireSoftware: true);
            return selection.CpuFrame ?? throw new InvalidOperationException("The CPU decode returned no CPU frame.");
        }

        internal DecodedFrame DecodeFrameForSequentialExport(long requestedTicks,
            CancellationToken cancellationToken = default, string? cursorKey = null)
        {
            using var selection = DecodeSelectedFrame(requestedTicks, preferGpu: false,
                cancellationToken, null, allowSequential: true, cursorKey, requireSoftware: true);
            return selection.CpuFrame ?? throw new InvalidOperationException("The CPU decode returned no CPU frame.");
        }

        internal DecodedFrame DecodeFrameOnSoftwareForSequential(long requestedTicks,
            CancellationToken cancellationToken = default, string? cursorKey = null,
            bool boundedPreview = false, object? adoptRawCursorTicket = null)
        {
            using var selection = DecodeSelectedFrame(requestedTicks, preferGpu: false,
                cancellationToken, null, allowSequential: true, cursorKey, requireSoftware: true,
                boundedPreview: boundedPreview, adoptRawCursorTicket: adoptRawCursorTicket);
            return selection.CpuFrame ?? throw new InvalidOperationException(
                "The software decoder returned no CPU frame.");
        }

        internal DecodedFrameSelection DecodeFramePreferVulkanForSequential(long requestedTicks,
            CancellationToken cancellationToken, string? cursorKey, bool boundedPreview, object? adoptRawCursorTicket) =>
            DecodeSelectedFrame(requestedTicks, preferGpu: true, cancellationToken, null,
                allowSequential: true, cursorKey, boundedPreview: boundedPreview, adoptRawCursorTicket: adoptRawCursorTicket);

        // 返されたコピー済みテクスチャは呼び出し側が所有する。デコーダーの AVFrame はワーカーの外へ渡さない。
        internal DecodedFrameSelection DecodeFramePreferGpu(
            long requestedTicks, CancellationToken cancellationToken = default,
            Func<DecodedStorageDescriptor, DecodedSourceColorEvidence, bool>? gpuEligible = null) =>
            DecodeSelectedFrame(requestedTicks, preferGpu: true, cancellationToken, gpuEligible,
                allowSequential: false);

        internal DecodedFrameSelection DecodeFrameForRawPreparation(long requestedTicks, object? ticket,
            CancellationToken cancellationToken, Func<DecodedStorageDescriptor, DecodedSourceColorEvidence, bool> gpuEligible,
            bool boundedPreview = false, bool preferGpu = true) =>
            DecodeSelectedFrame(requestedTicks, preferGpu, cancellationToken, gpuEligible, allowSequential: true,
                requireSoftware: !preferGpu, boundedPreview: boundedPreview, prepareRawCursorTicket: ticket);

        internal DecodedFrameSelection DecodeFramePreferGpuForSequentialExport(
            long requestedTicks, CancellationToken cancellationToken,
            Func<DecodedStorageDescriptor, DecodedSourceColorEvidence, bool> gpuEligible,
            string? cursorKey, bool prefetchNextPacket = false, bool deferCopyCompletion = false,
            bool prefetchNextFrame = false, bool boundedPreview = false, bool allowSpeculativeStart = true, object? adoptRawCursorTicket = null) =>
            DecodeSelectedFrame(requestedTicks, preferGpu: true, cancellationToken, gpuEligible,
                allowSequential: true, cursorKey, requireGpuRoute: true,
                prefetchNextPacket: prefetchNextPacket, deferCopyCompletion: deferCopyCompletion,
                prefetchNextFrame: prefetchNextFrame, boundedPreview: boundedPreview, allowSpeculativeStart: allowSpeculativeStart,
                adoptRawCursorTicket: adoptRawCursorTicket);

        private DecodedFrameSelection DecodeSelectedFrame(
            long requestedTicks, bool preferGpu, CancellationToken cancellationToken,
            Func<DecodedStorageDescriptor, DecodedSourceColorEvidence, bool>? gpuEligible,
            bool allowSequential, string? cursorKey = null, bool requireSoftware = false,
            bool requireGpuRoute = false, bool prefetchNextPacket = false, bool deferCopyCompletion = false,
            bool prefetchNextFrame = false, bool boundedPreview = false, bool allowSpeculativeStart = true,
            object? prepareRawCursorTicket = null, object? adoptRawCursorTicket = null)
        {
            using var required = VideoFramePrefetchBudget.EnterRequired();
            if (Volatile.Read(ref terminalFault) is { } fault)
            {
                throw new InvalidOperationException(
                    "The D3D11VA decode session was retired after a hardware copy failure.", fault);
            }

            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposeStarted) != 0, this);
            cancellationToken.ThrowIfCancellationRequested();
            creationCancellation.ThrowIfCancellationRequested();
            var request = new DecodeRequest(requestedTicks, preferGpu, allowSequential,
                requireSoftware, requireGpuRoute, cursorKey,
                cancellationToken, gpuEligible,
                H1WaitProbe.CurrentFrameId, prefetchNextPacket, deferCopyCompletion, prefetchNextFrame, boundedPreview, allowSpeculativeStart)
            {
                PrepareRawCursorTicket = prepareRawCursorTicket,
                AdoptRawCursorTicket = adoptRawCursorTicket
            };
            if (boundedPreview && !allowSpeculativeStart && PreviewCountersEnabled)
            {
                Interlocked.Increment(ref PreviewSpeculativeStartsSuppressed);
            }

            try
            {
                lock (packetPrefetchGate)
                {
                    ClearPacketPrefetchCandidateLocked();
                    request.Generation = ++latestDecodeGeneration;
                    // 順方向の要求は、発行済みの一回のコピーを待てる。
                    // 要求 ID が変わっただけで有効なカーソルを取り消さない。
                    if (!CanUseFramePrefetch(request, activeFramePrefetchKey)
                        || request.RequestedTicks < activeFramePrefetchDemandTicks)
                    {
                        packetPrefetchCancellation?.Cancel();
                    }

                    requests.Add(request, cancellationToken);
                }
                FfmpegDecodeTestHooks.AfterRequestQueued?.Invoke();
            }
            catch (InvalidOperationException)
            {
                if (Volatile.Read(ref terminalFault) is { } terminal)
                {
                    throw new InvalidOperationException(
                        "The D3D11VA decode session was retired after a hardware copy failure.", terminal);
                }

                throw new ObjectDisposedException(nameof(FfmpegDecodeSession));
            }
            return request.Completion.Task.GetAwaiter().GetResult();
        }

        // このフレームの公開処理は、デコーダーのデバイスを使い終えている。
        // 取り消し可能な許可だけをキューに積み、ネイティブのパケット処理はワーカーに任せる。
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

        // ホストへの接続終了後も、ネイティブキャッシュがバックエンドを保持する場合がある。
        // キャッシュを破棄せず、未使用の準備済みコピーを所有するワーカーで返却する。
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

        // この要求コンテキストは復号ワーカーの同期処理内だけで読み取る。
        private DeferredGpuCopyRequest? deferredCopyRequest;

        private void WorkerLoop()
        {
            FfmpegNativeOwnership.WorkerStarted();
            try
            {
                foreach (var request in requests.GetConsumingEnumerable())
                {
                    using var probeScope = H1WaitProbe.Enter(request.PrefetchQueued ? 0 : request.ProbeFrameId);
                    usePreviewTimeline = request.BoundedPreview && request.AllowSequential;
                    try
                    {
                        if (request.ClearReadyFrames)
                        {
                            ClearSequentialCursor();
                            request.Completion.TrySetCanceled();
                            continue;
                        }
                        if (request.PrefetchQueued)
                        {
                            DecodedFrameTiming? publishedTiming;
                            lock (packetPrefetchGate)
                            {
                                if (!ReferenceEquals(packetPrefetchCandidate, request)
                                    || request.Generation != latestDecodeGeneration)
                                {
                                    continue;
                                }

                                publishedTiming = request.PrefetchSelection?.Timing;
                                ClearPacketPrefetchCandidateLocked();
                            }
                            if (!usePreviewTimeline && request.PrefetchNextFrame && publishedTiming is { } timing)
                            {
                                try
                                {
                                    PrefetchFrame(request, timing);
                                }
                                finally { AfterFramePrefetchForTests?.Invoke(); }
                            }
                            else
                            {
                                PrefetchOnePacket(request);
                            }

                            continue;
                        }
                        if (Volatile.Read(ref terminalFault) is { } beforeDecode)
                        {
                            throw beforeDecode;
                        }

                        request.CancellationToken.ThrowIfCancellationRequested();
                        lock (packetPrefetchGate)
                        {
                            if (request.AdoptRawCursorTicket is { } ticket && ReferenceEquals(ticket, rawCursorTicket)
                                && ReferenceEquals(resources, rawCursorResources) && rawCursorGeneration == request.Generation - 1
                                && request.Generation == latestDecodeGeneration && sequentialCursorValid
                                && sequentialCursorKey is null && sequentialCursorPreferGpu == request.PreferGpu
                                && usePreviewTimeline && sequentialCursorUsesPreview
                                && request.RequestedTicks >= sequentialLastRequestedTicks
                                && request.RequestedTicks - sequentialCursorTiming.EndTicks <= PreviewForwardDecodeBudget.MaximumGapTicks
                                && !string.IsNullOrWhiteSpace(request.CursorKey))
                            {
                                sequentialCursorKey = request.CursorKey;
                                Interlocked.Increment(ref rawCursorTransfers);
                            }
                            ClearRawCursorTicket();
                        }
                        var selection = (usePreviewTimeline ? null : TakePrefetchedFrame(request))
                            ?? DecodeWithSoftwareFallback(request);
                        if (Volatile.Read(ref terminalFault) is { } afterDecode)
                        {
                            selection.Dispose();
                            throw afterDecode;
                        }
                        lock (packetPrefetchGate)
                        {
                            if (request.PrepareRawCursorTicket is { } preparedTicket && usePreviewTimeline
                                && sequentialCursorValid && sequentialCursorUsesPreview && sequentialCursorKey is null
                                && sequentialCursorPreferGpu == request.PreferGpu
                                && (selection.GpuInput is not null || selection.VulkanInput is not null) == request.PreferGpu
                                && request.Generation == latestDecodeGeneration)
                            {
                                rawCursorTicket = preparedTicket;
                                rawCursorResources = resources;
                                rawCursorGeneration = request.Generation;
                            }
                            if (request.AllowSpeculativeStart && (request.PrefetchNextPacket || request.PrefetchNextFrame) && request.Generation == latestDecodeGeneration
                                && requests.Count == 0 && Volatile.Read(ref disposeStarted) == 0
                                && Volatile.Read(ref terminalFault) is null)
                            {
                                // ここで保持するのは判定用に借りた識別情報だけ。
                                // 選択結果の所有権は後続の TaskCompletionSource を通じて呼び出し側へ渡す。
                                request.PrefetchSelection = selection;
                                packetPrefetchCandidate = request;
                            }
                        }
                        if (!request.Completion.TrySetResult(selection))
                        {
                            lock (packetPrefetchGate)
                            {
                                if (ReferenceEquals(packetPrefetchCandidate, request))
                                {
                                    ClearPacketPrefetchCandidateLocked();
                                }
                            }

                            selection.Dispose();
                        }
                    }
                    catch (OperationCanceledException exception)
                    {
                        ClearSequentialCursor();
                        request.Completion.TrySetCanceled(exception.CancellationToken);
                    }
                    catch (FfmpegD3D11VaCopyException exception)
                    {
                        RetireAfterHardwareCopyFailure(exception);
                        request.Completion.TrySetException(exception);
                        break;
                    }
                    catch (Exception exception)
                    {
                        ClearSequentialCursor();
                        request.Completion.TrySetException(exception);
                    }
                }
            }
            finally
            {
                ClearSequentialCursor();
                while (requests.TryTake(out var pending))
                {
                    pending.Completion.TrySetCanceled(resources.Shutdown.Token);
                }

                FfmpegNativeOwnership.WorkerStopped();
            }
        }

        private void PrefetchFrame(DecodeRequest request, DecodedFrameTiming published)
        {
            if (!request.PreferGpu || !request.AllowSequential || !request.DeferCopyCompletion
                || request.RequireSoftware || request.CursorKey is null || !sequentialCursorValid
                || !resources.HasObservedHardwareFrame || framePrefetchDisabled)
            {
                return;
            }

            var publishedEnd = published.EndTicks;
            var start = Math.Max(publishedEnd, framePrefetch.EndTicks);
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
                    try
                    {
                        BeforeFramePrefetchForTests?.Invoke(cancellation.Token);
                        activePrefetchMemory = memory;
                        activePrefetchAdmission = admission;
                        selectingPrefetchFrame = true;
                        selected = DecodeCore(start, preferGpu: true, cancellation.Token, static (_, _) => true,
                            allowSequential: true, request.CursorKey, requireGpuRoute: true);
                        cancellation.Token.ThrowIfCancellationRequested();
                        if (selected.GpuInput is null or IQueuedDecodedGpuInput)
                        {
                            break;
                        }

                        var description = selected.GpuInput.Texture.Description;
                        if (FfmpegD3D11VaPendingCopy.CopyByteCount(description.Format,
                            description.Width, description.Height) > reservedBytes)
                        {
                            break;
                        }

                        var end = selected.Timing.EndTicks;
                        // 同じ時刻区間のフレームでバッファーが埋まらないよう、
                        // 順方向に進まない出力は採用しない。
                        if (end <= start)
                        {
                            break;
                        }

                        framePrefetch.Begin(request.CursorKey);
                        var owned = selected;
                        selected = null;
                        var reservation = memory;
                        memory = null;
                        if (!framePrefetch.Add(owned, reservation))
                        {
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
            catch (OperationCanceledException) { ClearSequentialCursor(); }
            catch (InputMemoryLimitException) { ClearSequentialCursor(); }
            catch (OutOfMemoryException) { ClearSequentialCursor(); }
            catch (Exception)
            {
                // 先読みで入力末尾や未対応フレームに達しても、公開済みフレームは有効。
                // 次に実際の要求が来たときは通常の復号経路を使う。
                ClearSequentialCursor();
                framePrefetchDisabled = true;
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
                if ((!active.HasObservedHardwareFrame && !wasVulkan) || sourcePath is null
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
                NativeOperationTimeout, forceSoftware: true, memoryHost: active.MemoryHost, trackLateCleanup: copyDeviceResources.TrackCleanup);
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

        private void RetireAfterHardwareCopyFailure(Exception exception)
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
            ClearRawCursorTicket();
            lock (packetPrefetchGate)
            {
                ClearPacketPrefetchCandidateLocked();
            }
            framePrefetch.Dispose();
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
            sequentialPendingFrame?.Dispose();
            sequentialPendingFrame = null;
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

        public void Dispose()
        {
            var completion = EnsureCleanupStarted();
            if (!completion.Wait(FfmpegDecodeTestHooks.WorkerStopTimeout))
            {
                throw new TimeoutException("The FFmpeg decode worker did not stop within the cleanup deadline.");
            }

            completion.GetAwaiter().GetResult();
        }

        internal Task CleanupCompletion => EnsureCleanupStarted();

        private Task EnsureCleanupStarted()
        {
            lock (cleanupGate)
            {
                if (cleanupTask is not null)
                {
                    return cleanupTask;
                }

                Volatile.Write(ref disposeStarted, 1);
                requests.CompleteAdding();
                resources.Shutdown.Cancel();
                cleanupTask = worker.ContinueWith(CompleteCleanup, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).Unwrap();
                return cleanupTask;
            }
        }

        private Task CompleteCleanup(Task completedWorker)
        {
            List<Exception> errors = [];
            try
            {
                completedWorker.GetAwaiter().GetResult();
            }
            catch (Exception error) { errors.Add(error); }
            try
            {
                ReleaseNativeResources();
            }
            catch (Exception error) { errors.Add(error); }
            return copyDeviceResources.Completion.ContinueWith(completedNative =>
            {
                try
                {
                    completedNative.GetAwaiter().GetResult();
                }
                catch (Exception error) { errors.Add(error); }
                if (errors.Count != 0)
                {
                    throw new AggregateException("FFmpeg decoder cleanup failed.", errors);
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private void ReleaseNativeResources()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            try
            {
                copyDeviceResources.Dispose();
            }
            finally { resources.Dispose(); }
            requests.Dispose();
            Interlocked.Decrement(ref liveSessions);
        }

        private sealed record DecodeRequest(long RequestedTicks, bool PreferGpu, bool AllowSequential,
            bool RequireSoftware, bool RequireGpuRoute,
            string? CursorKey,
            CancellationToken CancellationToken,
            Func<DecodedStorageDescriptor, DecodedSourceColorEvidence, bool>? GpuEligible,
            long ProbeFrameId, bool PrefetchNextPacket, bool DeferCopyCompletion, bool PrefetchNextFrame,
            bool BoundedPreview = false, bool AllowSpeculativeStart = true)
        {
            internal object? PrepareRawCursorTicket
            {
                get; init;
            }
            internal object? AdoptRawCursorTicket
            {
                get; init;
            }
            internal long Generation
            {
                get; set;
            }
            internal bool ClearReadyFrames
            {
                get; init;
            }
            internal bool PrefetchQueued
            {
                get; set;
            }
            internal DecodedFrameSelection? PrefetchSelection
            {
                get; set;
            }
            internal TaskCompletionSource<DecodedFrameSelection> Completion
            {
                get;
            } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private void ClearRawCursorTicket()
        {
            rawCursorTicket = null;
            rawCursorResources = null;
            rawCursorGeneration = 0;
        }

        private sealed class SelectedFrameOwner : IDisposable
        {
            private readonly FfmpegDecodeSession session;
            private readonly CancellationToken token;
            private readonly Func<DecodedStorageDescriptor, DecodedSourceColorEvidence, bool>? gpuEligible;
            private readonly bool requireGpuRoute;
            private DecodedFrameSelection? frame;
            private FfmpegD3D11VaSelectedFrame? retained;
            private DecodedFrameTiming retainedTiming;
            private int retainedPresentationIndex;

            internal SelectedFrameOwner(FfmpegDecodeSession session, CancellationToken token,
                Func<DecodedStorageDescriptor, DecodedSourceColorEvidence, bool>? gpuEligible,
                bool requireGpuRoute)
            {
                this.session = session;
                this.token = token;
                this.gpuEligible = gpuEligible;
                this.requireGpuRoute = requireGpuRoute;
            }

            internal bool HasFrame => frame is not null || retained is not null;
            internal Func<DecodedStorageDescriptor, DecodedSourceColorEvidence, bool>? GpuEligible => gpuEligible;
            internal bool RequireGpuRoute => requireGpuRoute;
            internal void Replace(DecodedFrameSelection next)
            {
                Clear();
                frame = next;
            }

            internal void ReplaceRetained(AVFrame* source, DecodedFrameTiming timing, int presentationIndex)
            {
                var next = new FfmpegD3D11VaSelectedFrame(source);
                Clear();
                retained = next;
                retainedTiming = timing;
                retainedPresentationIndex = presentationIndex;
            }

            internal DecodedFrameSelection? Take()
            {
                if (retained is not null)
                {
                    try
                    {
                        return session.MaterializeFrame(retained.Frame, retainedTiming,
                            retainedPresentationIndex, preferGpu: true, token, gpuEligible,
                            requireGpuRoute);
                    }
                    finally
                    {
                        retained.Dispose();
                        retained = null;
                    }
                }
                var result = frame;
                frame = null;
                return result;
            }

            internal void Clear()
            {
                frame?.Dispose();
                frame = null;
                retained?.Dispose();
                retained = null;
            }
            public void Dispose() => Clear();
        }

        private readonly record struct DrainResult(bool Decisive, bool EndOfStream, bool NeedsInput,
            bool CanContinue, DecodedFrameSelection? Frame, DecodedFrameSelection? FutureFrame, bool BudgetExhausted = false)
        {
            internal static DrainResult BudgetStop => new(false, false, false, false, null, null, true);
            internal static DrainResult NeedInput => new(false, false, true, false, null, null);
        }
    }
}
