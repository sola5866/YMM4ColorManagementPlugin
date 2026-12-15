using System.IO;
using Microsoft.Win32.SafeHandles;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Plugin.FileWriter;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Native;
using YMM4ColorManagementPlugin.Rendering.DirectX;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution
{
    internal sealed partial class FfmpegWriterSession : IVideoFileWriter3, IColorVideoFileWriter
    {
        private readonly Lock gate = new();
        private readonly Lock terminalGate = new();
        private readonly WriterFactoryOptions snapshot;
        private readonly WriterPipelineMetrics? metrics = WriterPipelineMetrics.TryCreate();
        private FFmpegWriterExecutionPlan? plan;
        private SafeFileHandle? executable;
        private FfmpegEncodingSession? encoder;
        private WriterOutputRouteRuntime? pipeline;
        private IWriterFramePipeline? cleanupPipelineForTests;
        private IWriterFramePipeline? FrameWorkers => pipeline?.Workers ?? cleanupPipelineForTests;
        private readonly IColorManagementHost? host;
        private Func<ID3D11Device, int, int, IColorTextureTransform>? colorFactory;
        private long sequence;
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
        private readonly CancellationTokenSource cancellation = new();
        private readonly CancellationToken ownedCancellationToken;
        private readonly Lock cancellationGate = new();
        private bool cancellationDisposed;
        internal FfmpegWriterSession(WriterFactoryOptions snapshot, IColorManagementHost? host = null)
        {
            this.host = host;
            this.snapshot = snapshot;
            ownedCancellationToken = cancellation.Token;
        }

        internal static FfmpegWriterSession CreateStandard(WriterFactoryOptions options)
        {
            var session = new FfmpegWriterSession(options);
            session.AttachStandard();
            return session;
        }

        // 管理書き出し以外の標準呼び出しでは PrepareColor が来ない。最初の音声または映像で一度だけ決める。
        private void AttachStandard()
        {
            if (inputAttached == 0)
            {
                Attach("sdr-bt709", WriterConfiguration.DefaultReferenceWhiteNits, WriterConfiguration.DefaultTargetPeakNits, default);
            }
        }

        public Task Completion => cleanupTerminal.Task;
        public VideoFileWriterSupportedStreams SupportedStreams => (snapshot.Configuration.VideoEnabled ? VideoFileWriterSupportedStreams.Video : VideoFileWriterSupportedStreams.None) | (snapshot.Configuration.AudioEnabled ? VideoFileWriterSupportedStreams.Audio : VideoFileWriterSupportedStreams.None);
        public bool IsGpuFrameSupported => inputColor is not null;
        private int inputAttached;
        internal Action<CancellationToken>? BeforeAttachPublishForTests
        {
            get; set;
        }
        private void Attach(string projectProfile, double white, double? peak, CancellationToken nativeToken,
            IColorTextureTransforms? transforms = null)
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

                    using var preflight = metrics?.Measure(WriterStage.Preflight);
                    var prepared = FFmpegWriterExecutionPlan.Create(snapshot, projectProfile, white, peak,
                        managed: transforms is not null);
                    metrics?.Configure(prepared.Video, prepared.Audio?.Encoder);
                    var ffmpeg = prepared.Factory.Configuration.FfmpegPath;
                    executable = FfmpegBinaryProbe.OpenExecutable(ffmpeg);
                    using var probeCancellation = CancellationTokenSource.CreateLinkedTokenSource(nativeToken, ownedCancellationToken);
                    try
                    {
                        FfmpegBinaryProbe.RequireSelected(ffmpeg, prepared.Video?.Encoder,
                            prepared.Target, prepared.Audio?.Encoder, prepared.Video?.InputPixelFormat, cancellation: probeCancellation.Token);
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
                        if (transforms is not null && prepared.Image is { } image)
                        {
                            var output = image.ColorTransform;
                            colorFactory = (device, width, height) => transforms.Prepare(device, width, height, inputColor!,
                                output.Space, output.Mapping, output.White, output.Peak);
                        }
                    }
                }
            }
            catch (Exception error) { AbortOutput(error); throw; }
        }

        public void WriteVideo(byte[] frame) => WriteStandardFrame(new(frame, null));
        public void WriteVideo(ID2D1Bitmap1 frame) => WriteStandardFrame(new(null, frame));

        private void WriteStandardFrame(StandardFrameUpload source)
        {
            try
            {
                lock (gate)
                {
                    if (inputColor is not null)
                    {
                        throw new NotSupportedException("Managed output requires synchronous FP32 RGB.");
                    }

                    AttachStandard();
                    var job = ActivePlan();
                    var input = job.Factory.Input;
                    if (source.Pixels is { } pixels)
                    {
                        if (job.Video is null || pixels.Length != checked(input.Width * input.Height * 4))
                        {
                            throw new InvalidDataException("Standard video input is disabled or has invalid dimensions.");
                        }
                    }
                    else if (source.Bitmap is not { } frame || frame.PixelFormat.Format != Vortice.DXGI.Format.B8G8R8A8_UNorm
                        || frame.PixelFormat.AlphaMode != Vortice.DCommon.AlphaMode.Premultiplied || frame.PixelSize.Width != input.Width
                        || frame.PixelSize.Height != input.Height || !frame.Options.HasFlag(BitmapOptions.CpuRead))
                    {
                        throw new InvalidDataException("Standard input requires a CPU-readable BGRA8 premultiplied bitmap.");
                    }

                    WriteFrame(job, source, null);
                }
            }
            catch (Exception error) { AbortOutput(error); throw; }
        }

        private void WriteFrame(FFmpegWriterExecutionPlan job, StandardFrameUpload source, ID2D1Bitmap1? bitmap,
            FrameMemoryBudget? budget = null)
        {
            if (job.Video is null)
            {
                throw new InvalidOperationException("Video output is disabled.");
            }

            long repeat = job.Schedule.RepeatCount(sequence);
            var observer = repeat == 0 ? null : metrics?.Frame(sequence);
            if (pipeline is null)
            {
                using var initialization = observer?.Measure(WriterStage.Initialize);
                pipeline = WriterOutputRouteRuntime.Open(job, Encoder(job), bitmap, colorFactory, budget,
                    job.Candidate.IsNative ? FfmpegNativeRuntime.Factory : null, metrics, ownedCancellationToken);
            }

            try
            {
                pipeline.Enqueue(source, bitmap, sequence, repeat, observer);
            }
            catch (Exception error) when (pipeline.WorkerFailure is { } primary && !ReferenceEquals(primary, error))
            {
                // 入力面の空き待ち中に隔離が発生しても、送信を停止した一次例外を先に伝える。
                throw new AggregateException("Writer processing and frame handoff failed.", primary, error);
            }

            encoder!.AcceptInput(sequence);
            sequence++;
        }

        public void WriteAudio(float[] samples)
        {
            try
            {
                lock (gate)
                {
                    AttachStandard();
                    Encoder(ActivePlan()).WriteAudio(samples);
                }
            }
            catch (Exception error) { AbortOutput(error); throw; }
        }

        private FFmpegWriterExecutionPlan ActivePlan() => !closed && !terminal && plan is not null
            ? plan : throw new InvalidOperationException("Writer input is not active.");

        private FfmpegEncodingSession Encoder(FFmpegWriterExecutionPlan job) =>
            encoder ??= new(job.Factory.Configuration, job.Factory.Media, job.Video?.ColorSpace ?? "sdr-bt709",
                job.Factory.OutputPath, job.Video, job.Target, ownedCancellationToken, job.Audio, metrics);

        public void FinalizeOutput()
        {
            IWriterFramePipeline? workers;
            FfmpegEncodingSession? sender;
            lock (gate)
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                workers = FrameWorkers;
                sender = encoder;
            }

            try
            {
                using (metrics?.Measure(WriterStage.Drain))
                {
                    workers?.CompleteAndWait();
                }

                if (sender is null)
                {
                    throw new InvalidDataException(snapshot.Configuration.VideoEnabled ? "No frames were delivered." : "No audio was delivered.");
                }

                sender.FinalizeOutput();
            }
            catch (Exception error) { AbortOutput(error); throw; }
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
                FrameWorkers?.CancelAndWait();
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

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposeStarted, 1) != 0)
            {
                return;
            }

            // 管理接続はホストの CommitOutput でのみ確定する。未確定なら破棄する。
            if (!terminal && inputColor is not null)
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

            var waitForDeferredCleanup = false;
            lock (gate)
            {
                if (terminal)
                {
                    try
                    {
                        Cleanup();
                    }
                    catch (Exception ex) { RecordTerminalFailure(primaryFailure, ex); }
                    waitForDeferredCleanup = cleanupDeferred;
                }
            }

            if (waitForDeferredCleanup && !cleanupTerminal.Task.Wait(deferredCleanupWaitTimeout))
            {
                RecordTerminalFailure(primaryFailure, new WriterDeferredCleanupTimeoutException(deferredCleanupWaitTimeout));
            }

            ThrowTerminalFailureOnce();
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
                FrameWorkers?.Dispose();
            }
            catch (TimeoutException ex) when (FrameWorkers is { } queue)
            {
                cleanupDeferred = true;
                _ = queue.Completion.ContinueWith(_ => CompleteDeferredCleanup(queue),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw new AggregateException("Writer cleanup is waiting for the frame worker to stop.", ex);
            }
            catch (Exception ex) { failures.Add(ex); }
            CompleteOwnedCleanup(failures);
        }
        private void CompleteDeferredCleanup(IWriterFramePipeline queue)
        {
            lock (gate)
            {
                if (cleaned || !ReferenceEquals(FrameWorkers, queue))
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
            var cleanup = metrics?.Measure(WriterStage.Cleanup);
            long inputFrames = metrics is null ? 0 : encoder?.InputFrames ?? 0;
            long outputFrames = metrics is null ? 0 : encoder?.Frames ?? 0;
            int quarantined = metrics is null ? 0 : pipeline?.GpuQuarantinedCount ?? 0;
            if (metrics is not null)
            {
                metrics.NativeAcceptedFrames = encoder?.NativeAcceptedFrames;
                quarantined += metrics.NativeInitQuarantined ? 1 : 0;
            }
            TryCleanup(() => pipeline?.Dispose(), failures);
            pipeline = null;
            cleanupPipelineForTests = null;
            TryCleanup(() => encoder?.Dispose(), failures);
            if (encoder is { NativeQuarantined: true })
            {
                // P010 の面群とエンコーダーは一括で隔離する。
                quarantined++;
            }
            encoder = null;
            TryCleanup(() => executable?.Dispose(), failures);
            executable = null;
            TryCleanup(() => { lock (cancellationGate) { cancellationDisposed = true; cancellation.Dispose(); } }, failures);
            TryCleanup(() => Interlocked.Exchange(ref cleanupProbeForTests, null)?.Invoke(), failures);
            cleaned = true;
            cleanup?.Dispose();
            if (metrics is not null)
            {
                string result = failures.Count != 0 || terminalFailure is not null ? "failed"
                    : primaryFailure is OperationCanceledException ? "cancelled"
                    : primaryFailure is not null ? "failed" : "completed";
                metrics.Finish(result, inputFrames, outputFrames, quarantined);
            }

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
        internal void ConfigureCleanupForTests(IWriterFramePipeline queue, Action cleanupProbe, TimeSpan? terminalWaitTimeout = null)
        {
            ArgumentNullException.ThrowIfNull(queue);
            ArgumentNullException.ThrowIfNull(cleanupProbe);
            lock (gate)
            {
                if (FrameWorkers is not null || cleaned || cleanupDeferred)
                {
                    throw new InvalidOperationException("Writer cleanup test owner is already configured.");
                }

                cleanupPipelineForTests = queue;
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
