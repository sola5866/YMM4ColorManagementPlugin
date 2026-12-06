using System.IO;
using Microsoft.Win32.SafeHandles;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Plugin.FileWriter;
using Vortice.Direct3D11;
using YukkuriMovieMaker.Commons;
using System.Text.Json;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution
{
    internal sealed class FfmpegWriterSession : IVideoFileWriter3
    {
        private readonly object gate = new();
        private readonly object terminalGate = new();
        private readonly WriterFactoryOptions snapshot;
        private FFmpegWriterExecutionPlan? plan;
        private SafeFileHandle? executable;
        private FfmpegEncodingSession? encoder;
        private WriterFrameQueue? frameQueue;
        private WriterOutputRouteRuntime? outputRoute;
        private ResolvedOutputImagePlan? outputImagePlan;
        private GpuOutputSupportDecision? gpuOutputSupport;
        private readonly bool standardInput;
        private readonly Func<ID3D11Device, int, int, string, object[]>? projectOutputTransform;
        private StandardFrameUpload? standardUpload;
        private Func<ID3D11Device, int, int, object[]>? colorFactory;
        private Func<ID3D11Device, object[]>? memoryFactory;
        private long sequence;
        private int queueDepth;
        private int abortStarted;
        private bool closed, terminal, cleaned, cleanupDeferred;
        private int disposeStarted;
        private Exception? cleanupFailure;
        private Exception? primaryFailure;
        private WriterSessionTerminalException? terminalFailure;
        private int terminalFailureObserved;
        private readonly TaskCompletionSource<bool> cleanupTerminal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TimeSpan deferredCleanupWaitTimeout = TimeSpan.FromSeconds(10);
        private Action? cleanupProbeForTests;
        private string? outputProfile;
        private ResolvedEncodingPlan? encodingPlan;
        private readonly CancellationTokenSource cancellation = new();
        private readonly CancellationToken ownedCancellationToken;
        private readonly object cancellationGate = new();
        private bool cancellationDisposed;
        internal FfmpegWriterSession(WriterFactoryOptions snapshot, bool standardInput = false,
            Func<ID3D11Device, int, int, string, object[]>? projectOutputTransform = null)
        {
            this.standardInput = standardInput;
            this.projectOutputTransform = projectOutputTransform;
            this.snapshot = snapshot;
            ownedCancellationToken = cancellation.Token;
        }
        public (int Width, int Height, int FPS) GetInputInfo() => (snapshot.Input.Width, snapshot.Input.Height, snapshot.Input.FPS);
        public Task Completion => cleanupTerminal.Task;
        public VideoFileWriterSupportedStreams SupportedStreams => (snapshot.Configuration.VideoEnabled ? VideoFileWriterSupportedStreams.Video : VideoFileWriterSupportedStreams.None) | (snapshot.Configuration.AudioEnabled ? VideoFileWriterSupportedStreams.Audio : VideoFileWriterSupportedStreams.None);
        public bool IsGpuFrameSupported => !standardInput;
        private int inputAttached;
        internal Action<CancellationToken>? BeforeAttachPublishForTests
        {
            get; set;
        }
        public void Attach(int width, int height, string projectProfile, double white, double? peak, CancellationToken nativeToken,
            Func<ID3D11Device, int, int, string, object[]>? createColor, Func<ID3D11Device, object[]>? createMemory)
        {

            try
            {
                lock (gate)
                {
                    if (closed || terminal || cleaned || Volatile.Read(ref abortStarted) != 0)
                    {
                        throw new InvalidOperationException("Writer input attachment is closed.");
                    }

                    nativeToken.ThrowIfCancellationRequested();
                    ownedCancellationToken.ThrowIfCancellationRequested();
                    if (Interlocked.Exchange(ref inputAttached, 1) != 0)
                    {
                        throw new InvalidOperationException("Writer input was already attached.");
                    }

                    if (width != snapshot.Input.Width || height != snapshot.Input.Height)
                    {
                        throw new InvalidDataException("Writer input dimensions differ.");
                    }

                    var prepared = FFmpegWriterExecutionPlan.Create(snapshot, projectProfile, white, peak);
                    executable = FfmpegBinaryProbe.OpenExecutable(snapshot.Configuration.FfmpegPath);
                    using var probeCancellation = CancellationTokenSource.CreateLinkedTokenSource(nativeToken, ownedCancellationToken);
                    try
                    {
                        if (prepared.Video is { } video)
                        {
                            FfmpegBinaryProbe.RequireFormat(video, cancellation: probeCancellation.Token);
                        }
                        else
                        {
                            var config = snapshot.Configuration;
                            FfmpegBinaryProbe.RequireSelected(config.FfmpegPath, null, EncodingPlanResolver.ResolveOutputTarget(config),
                                AudioControl.Encoder(config), cancellation: probeCancellation.Token);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        nativeToken.ThrowIfCancellationRequested();
                        ownedCancellationToken.ThrowIfCancellationRequested();
                        throw;
                    }
                    if (prepared.Support is { } support)
                    {
                        WriterOutputPipelineSelection.Resolve(support.IsSupported, support.Stage, support.ReasonCode);
                    }

                    BeforeAttachPublishForTests?.Invoke(ownedCancellationToken);
                    lock (terminalGate)
                    {
                        ownedCancellationToken.ThrowIfCancellationRequested();
                        nativeToken.ThrowIfCancellationRequested();
                        if (Volatile.Read(ref abortStarted) != 0)
                        {
                            throw new InvalidOperationException("Writer input attachment was aborted.");
                        }

                        plan = prepared;
                        outputProfile = prepared.Output?.Display.EffectiveOutputColorSpaceId ?? "sdr-bt709";
                        encodingPlan = prepared.Video;
                        outputImagePlan = prepared.Image;
                        gpuOutputSupport = prepared.Support;
                        memoryFactory = createMemory;
                        var prepareColor = projectOutputTransform ?? createColor;
                        if (prepareColor is not null && prepared.Image is { } image)
                        {
                            var spec = JsonSerializer.Serialize(image.ColorTransform.Description);
                            colorFactory = (device, w, h) => prepareColor(device, w, h, spec);
                        }
                    }
                }
            }
            catch (Exception error) { AbortOutput(error); throw; }
        }
        public void WriteVideo(byte[] frame)
        {
            if (!standardInput)
            {
                RejectStandardVideo();
                return;
            }
            try
            {
                lock (gate)
                {
                    EnsureActive();
                    standardUpload ??= new StandardFrameUpload(snapshot.Input.Width, snapshot.Input.Height);
                    var bitmap = standardUpload.Upload(frame);
                    WriteNativeFrame(bitmap, checked((int)sequence), sequence, 1, standardUpload.Isolate);
                }
            }
            catch (Exception error) { AbortOutput(error); throw; }
        }
        public void WriteVideo(ID2D1Bitmap1 frame)
        {
            if (!standardInput)
            {
                RejectStandardVideo();
                return;
            }
            try
            {
                if (frame.PixelFormat.Format != Vortice.DXGI.Format.B8G8R8A8_UNorm || frame.PixelFormat.AlphaMode != Vortice.DCommon.AlphaMode.Premultiplied || frame.PixelSize.Width != snapshot.Input.Width || frame.PixelSize.Height != snapshot.Input.Height || !frame.Options.HasFlag(BitmapOptions.CpuRead))
                {
                    throw new InvalidDataException("Standard input requires a CPU-readable BGRA8 premultiplied bitmap.");
                }

                WriteVideo(frame.ToBytes());
            }
            catch (Exception error) { AbortOutput(error); throw; }
        }
        private void RejectStandardVideo()
        {
            var error = new NotSupportedException("Managed output requires synchronous FP32 RGB.");
            AbortOutput(error);
            throw error;
        }
        public void WriteNativeFrame(ID2D1Bitmap1 bitmap, int frameIndex, long frameSequence, long deviceGeneration, Action abandon)
        {
            try
            {
                lock (gate)
                {
                    EnsureActive();
                    if (!snapshot.Configuration.VideoEnabled)
                    {
                        throw new InvalidOperationException("Video output is disabled.");
                    }

                    if (frameSequence != sequence)
                    {
                        throw new InvalidDataException("Writer sequence differs.");
                    }

                    if (frameQueue is null)
                    {
                        queueDepth = WriterFrameQueue.DefaultDepth;
                        outputRoute = new(outputImagePlan!, gpuOutputSupport!, queueDepth, cancellation.Token);
                        outputRoute.Initialize(bitmap, deviceGeneration, colorFactory, memoryFactory);
                    }
                    EnsureEncoder();
                    frameQueue ??= CreateFrameQueue();
                    WriterFrameQueue.SlotHandle? slot = frameQueue.Rent();
                    WriterRgbFramePool.Frame? ownedFrame = null;
                    try
                    {
                        ownedFrame = outputRoute!.Acquire(bitmap, frameSequence + 1, deviceGeneration, null, abandon);
                        frameQueue.Submit(slot, frameSequence, new QueuedFrame(frameSequence, ownedFrame));
                        ownedFrame = null;
                        slot = null;
                    }
                    finally { ownedFrame?.Dispose(); slot?.Return(); }
                    sequence++;
                }
            }
            catch (Exception error) { AbortOutput(error); throw; }
        }
        private WriterFrameQueue CreateFrameQueue() => new(queueDepth, 0, (pixels, item) =>
        {
            var queued = (QueuedFrame)item.State;
            if (queued.Sequence != item.Sequence)
            {
                throw new InvalidDataException("Queued Writer frame sequence changed.");
            }

            var packed = outputRoute!.Process(queued.GpuFrame ?? throw new InvalidOperationException("Queued GPU frame is unavailable."), null);
            encoder!.WriteVideo(packed);
        });
        private sealed class QueuedFrame(long sequence, WriterRgbFramePool.Frame? gpuFrame) : IDisposable
        {
            private WriterRgbFramePool.Frame? ownedGpuFrame = gpuFrame;
            internal long Sequence { get; } = sequence;
            internal WriterRgbFramePool.Frame? GpuFrame => Volatile.Read(ref ownedGpuFrame);
            public void Dispose() => Interlocked.Exchange(ref ownedGpuFrame, null)?.Dispose();
        }
        public void WriteAudio(float[] samples)
        {
            try
            {
                lock (gate)
                {
                    EnsureActive();
                    EnsureEncoder();
                    encoder!.WriteAudio(samples);
                }
            }
            catch (Exception error) { AbortOutput(error); throw; }
        }
        private void EnsureActive()
        {
            // 入力側でキャンセルされても、Writer が引き受けた処理は継続する。
            if (closed || terminal || outputProfile is null)
            {
                throw new InvalidOperationException("Writer input is not active.");
            }
        }
        private void EnsureEncoder()
        {
            if (encoder is not null)
            {
                return;
            }

            var outputTarget = encodingPlan?.OutputTarget ?? EncodingPlanResolver.ResolveOutputTarget(snapshot.Configuration);
            encoder = new(snapshot.Configuration, snapshot.Media, outputProfile!, snapshot.OutputPath, encodingPlan, outputTarget, cancellation.Token, plan?.Audio);
        }

        public void InputClosed()
        {
            WriterFrameQueue? queue;
            lock (gate)
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                queue = frameQueue;
            }
            try
            {
                queue?.CompleteAndWait();
                lock (gate)
                {
                    encoder?.CloseInput();
                }
            }
            catch (Exception error) { AbortOutput(error); throw; }
        }
        public void FinalizeOutput()
        {
            InputClosed();
            (encoder ?? throw new InvalidDataException("No frames were delivered.")).FinalizeOutput();
        }
        public void CommitOutput()
        {
            encoder!.Commit();
            lock (gate)
            {
                terminal = true;
            }
        }
        public void AbortOutput(Exception? error)
        {
            if (Interlocked.Exchange(ref abortStarted, 1) != 0)
            {
                return;
            }

            primaryFailure = error ?? new OperationCanceledException("Writer output was aborted.");
            Exception? failure = null;
            try
            {
                lock (cancellationGate)
                {
                    if (!cancellationDisposed)
                    {
                        cancellation.Cancel();
                    }
                }
            }
            catch (Exception ex) { failure = ex; }
            try
            {
                encoder?.Abort();
            }
            catch (Exception ex) { failure ??= ex; }
            try
            {
                frameQueue?.CancelAndWait();
            }
            catch (Exception ex) { failure ??= ex; }
            finally
            {
                lock (gate)
                {
                    terminal = true;
                    closed = true;
                    try
                    {
                        Cleanup();
                    }
                    catch (Exception ex) { failure ??= ex; }
                }
            }
            if (failure is not null)
            {
                RecordTerminalFailure(error, failure);
            }
        }
        internal void DisposeManaged()
        {
            // 管理付きの確定は CommitOutput だけが行う。未確定の出力は片付ける。
            if (!terminal)
            {
                AbortOutput(null);
            }

            Dispose();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposeStarted, 1) != 0)
            {
                return;
            }

            if (!terminal && outputProfile is null)
            {
                AbortOutput(null);
            }

            if (!terminal)
            {
                try
                {
                    FinalizeOutput();
                    CommitOutput();
                }
                catch (Exception error) { AbortOutput(error); throw; }
            }
            Exception? inputFailure = null;
            try
            {
                InputClosed();
            }
            catch (Exception ex) { inputFailure = ex; }
            var waitForDeferredCleanup = false;
            lock (gate)
            {
                if (terminal)
                {
                    try
                    {
                        Cleanup();
                    }
                    catch (Exception ex) { RecordTerminalFailure(primaryFailure ?? inputFailure, ex); }
                    waitForDeferredCleanup = cleanupDeferred;
                }
            }

            if (waitForDeferredCleanup && !cleanupTerminal.Task.Wait(deferredCleanupWaitTimeout))
            {
                RecordTerminalFailure(primaryFailure ?? inputFailure, new WriterDeferredCleanupTimeoutException(deferredCleanupWaitTimeout));
            }

            ThrowTerminalFailureOnce();
            if (inputFailure is not null)
            {
                throw inputFailure;
            }
        }
        private void Cleanup()
        {
            if (cleaned)
            {
                if (cleanupFailure is not null)
                {
                    throw cleanupFailure;
                }

                return;
            }
            if (cleanupDeferred)
            {
                return;
            }

            var failures = new List<Exception>();
            try
            {
                frameQueue?.Dispose();
            }
            catch (TimeoutException ex) when (frameQueue is { } queue)
            {
                cleanupDeferred = true;
                _ = queue.Completion.ContinueWith(_ => CompleteDeferredCleanup(queue),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw new AggregateException("Writer cleanup is waiting for the frame worker to stop.", ex);
            }
            catch (Exception ex) { failures.Add(ex); }
            CompleteOwnedCleanup(failures);
        }
        private void CompleteDeferredCleanup(WriterFrameQueue queue)
        {
            lock (gate)
            {
                if (cleaned || !ReferenceEquals(frameQueue, queue))
                {
                    return;
                }

                cleanupDeferred = false;
                try
                {
                    CompleteOwnedCleanup([]);
                }
                catch { /* 失敗は CompleteOwnedCleanup が保持し、終了の確定後に呼び出し元へ伝える。 */ }
            }
        }
        private void CompleteOwnedCleanup(List<Exception> failures)
        {
            frameQueue = null;
            TryCleanup(() => { outputRoute?.Dispose(); }, failures);
            outputRoute = null;
            TryCleanup(() => standardUpload?.Dispose(), failures);
            standardUpload = null;
            TryCleanup(() => encoder?.Dispose(), failures);
            encoder = null;
            TryCleanup(() => executable?.Dispose(), failures);
            executable = null;
            TryCleanup(() => { lock (cancellationGate) { cancellationDisposed = true; cancellation.Dispose(); } }, failures);
            TryCleanup(() => Interlocked.Exchange(ref cleanupProbeForTests, null)?.Invoke(), failures);
            cleaned = true;
            if (failures.Count != 0)
            {
                cleanupFailure = new AggregateException("Writer cleanup failed.", failures);
                RecordTerminalFailure(primaryFailure, cleanupFailure);
                cleanupTerminal.TrySetException(terminalFailure ?? cleanupFailure);
                throw cleanupFailure;
            }
            if (terminalFailure is not null)
            {
                cleanupTerminal.TrySetException(terminalFailure);
            }
            else
            {
                cleanupTerminal.TrySetResult(true);
            }
        }
        internal void ConfigureCleanupForTests(WriterFrameQueue queue, Action cleanupProbe, TimeSpan? terminalWaitTimeout = null)
        {
            ArgumentNullException.ThrowIfNull(queue);
            ArgumentNullException.ThrowIfNull(cleanupProbe);
            lock (gate)
            {
                if (frameQueue is not null || cleaned || cleanupDeferred)
                {
                    throw new InvalidOperationException("Writer cleanup test owner is already configured.");
                }

                frameQueue = queue;
                cleanupProbeForTests = cleanupProbe;
                if (terminalWaitTimeout is { } timeout)
                {
                    if (timeout <= TimeSpan.Zero)
                    {
                        throw new ArgumentOutOfRangeException(nameof(terminalWaitTimeout));
                    }

                    deferredCleanupWaitTimeout = timeout;
                }
            }
        }
        internal void CleanupForTests()
        {
            lock (gate)
            {
                Cleanup();
            }
        }
        private void RecordTerminalFailure(Exception? primary, Exception cleanup)
        {
            lock (terminalGate)
            {
                if (terminalFailure is null)
                {
                    terminalFailure = new WriterSessionTerminalException(primary, cleanup);
                }
                else if (!ContainsReference(terminalFailure.CleanupFailure, cleanup))
                {
                    terminalFailure = new WriterSessionTerminalException(terminalFailure.PrimaryFailure ?? primary,
                        new AggregateException(terminalFailure.CleanupFailure, cleanup));
                }
            }
        }
        private static bool ContainsReference(Exception existing, Exception candidate)
        {
            if (ReferenceEquals(existing, candidate))
            {
                return true;
            }

            if (existing is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (ContainsReference(inner, candidate))
                    {
                        return true;
                    }
                }
            }

            return existing.InnerException is { } nested && ContainsReference(nested, candidate);
        }
        private void ThrowTerminalFailureOnce()
        {
            lock (terminalGate)
            {
                if (terminalFailure is not null && terminalFailureObserved == 0)
                {
                    terminalFailureObserved = 1;
                    throw terminalFailure;
                }
            }
        }
        private static void TryCleanup(Action cleanup, List<Exception> failures)
        {
            try
            {
                cleanup();
            }
            catch (Exception ex) { failures.Add(ex); }
        }
    }
}
