using System.Collections.Concurrent;
using System.IO;
using FFmpeg.AutoGen;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Opening;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Runtime;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Session
{
    /// <summary>
    /// フレーム要求、シーク、取消を含む復号ワーカーの実行を管理する。
    /// </summary>
    internal sealed unsafe partial class FfmpegDecodeSession : IDisposable
    {
        private static readonly TimeSpan NativeOperationTimeout = TimeSpan.FromSeconds(10);
        private FfmpegDecodeResources resources;
        private readonly FfmpegD3D11VaCopyDeviceResourcePool copyDeviceResources;
        private readonly string? sourcePath;
        private readonly string? runtimeRoot;
        private readonly CancellationToken creationCancellation;
        private long? hardwareAdapterLuid;
#pragma warning disable IDE0028 // 既存の復号要求キューを既定のコンストラクターで初期化する。
        private readonly BlockingCollection<DecodeRequest> requests = new();
#pragma warning restore IDE0028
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
#pragma warning disable IDE0330 // パケット先読みの同期に使う既存の Monitor を維持する。
        private readonly object packetPrefetchGate = new();
#pragma warning restore IDE0330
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
        private long previewFramePrefetchPreparations;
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
        internal long PreviewFramePrefetchPreparations => Interlocked.Read(ref previewFramePrefetchPreparations);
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

        /// <summary>
        /// オープン候補からネイティブ資源を引き取り、復号ワーカーを開始する。
        /// セッションの生成に失敗した場合は、引き取った資源を解放する。
        /// </summary>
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

        /// <summary>
        /// 要求時刻のフレームを復号し、可能なら GPU 上でコピーした結果を返す。
        /// コピー済みテクスチャの所有権は呼び出し側へ渡す。デコーダーの AVFrame はワーカー内で保持する。
        /// </summary>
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
                GpuWaitProbe.CurrentFrameId, prefetchNextPacket, deferCopyCompletion, prefetchNextFrame, boundedPreview, allowSpeculativeStart)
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

        // この要求コンテキストは復号ワーカーの同期処理内だけで読み取る。
        private DeferredGpuCopyRequest? deferredCopyRequest;

        private void WorkerLoop()
        {
            FfmpegNativeOwnership.WorkerStarted();
            try
            {
                foreach (var request in requests.GetConsumingEnumerable())
                {
                    using var probeScope = GpuWaitProbe.Enter(request.PrefetchQueued ? 0 : request.ProbeFrameId);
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
                            var following = usePreviewTimeline ? previewFollowing : null;
                            if (request.PrefetchNextFrame && publishedTiming is { } timing
                                && (!usePreviewTimeline || following is not null))
                            {
                                try
                                {
                                    PrefetchFrame(request, timing, following);
                                }
                                finally { AfterFramePrefetchForTests?.Invoke(); }
                            }
                            if (usePreviewTimeline || !request.PrefetchNextFrame || publishedTiming is null)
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
                    catch (FfmpegD3D11VaCopyException exception)
                    {
                        request.Completion.TrySetException(exception);
                        RetireAfterHardwareCopyFailure(exception);
                        break;
                    }
                    catch (Exception exception)
                    {
                        try
                        {
                            ClearSequentialCursor();
                        }
                        catch (Exception cleanupError)
                        {
                            var failure = new AggregateException("Failed to retire the decoder's queued inputs.", exception, cleanupError);
                            request.Completion.TrySetException(failure);
                            RetireAfterHardwareCopyFailure(failure);
                            break;
                        }

                        if (exception is OperationCanceledException canceled)
                        {
                            request.Completion.TrySetCanceled(canceled.CancellationToken);
                        }
                        else
                        {
                            request.Completion.TrySetException(exception);
                        }
                    }
                }
            }
            finally
            {
                try
                {
                    ClearSequentialCursor();
                }
                catch (Exception error)
                {
                    RetireAfterHardwareCopyFailure(error);
                    throw;
                }
                finally
                {
                    while (requests.TryTake(out var pending))
                    {
                        if (Volatile.Read(ref terminalFault) is { } error)
                        {
                            pending.Completion.TrySetException(error);
                        }
                        else
                        {
                            pending.Completion.TrySetCanceled(resources.Shutdown.Token);
                        }
                    }

                    FfmpegNativeOwnership.WorkerStopped();
                }
            }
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
