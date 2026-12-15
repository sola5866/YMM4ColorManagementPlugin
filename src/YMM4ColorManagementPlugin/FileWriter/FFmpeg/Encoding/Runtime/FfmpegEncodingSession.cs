using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Audio;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Runtime
{
    /// <summary>映像と音声の入力を受け、必要な HDR 追記・多重化を終えてから出力先を置き換えます。</summary>
    internal sealed class FfmpegEncodingSession : IDisposable
    {
        private readonly WriterConfiguration configuration;
        private readonly WriterMedia media;
        private readonly WriterPipelineMetrics? metrics;
        private readonly ResolvedEncodingPlan? videoPlan;
        private readonly ResolvedAudioEncodingPlan? audioPlan;
        internal ResolvedAudioSpan? AudioSpan
        {
            get; private set;
        }
        private readonly ResolvedOutputTarget outputTarget;
        internal ResolvedEncodingPlan Plan => videoPlan ?? throw new InvalidOperationException("Audio-only output has no video plan.");
        private readonly CancellationTokenSource cancellation;
        private readonly CancellationToken ownedCancellationToken;
        private readonly Lock cancellationGate = new();
        private bool cancellationDisposed;
        internal long InputFrames
        {
            get; private set;
        }
        private readonly OutputFinalizationPlan finalization;
        private readonly OutputFileTransaction files;
        private FfmpegProcess? video;
        private NativeVideoOutput? native;
        private long stdinFrames;
        private readonly Lock processGate = new();
        private readonly Lock executionGate = new();
        private FfmpegProcess? activeProcess;
        private bool aborted;
        private readonly AudioSampleSpool? audio;
        private readonly Lock audioGate = new();
        private bool closed, finalized, committed, disposed;
        internal bool NativeQuarantined => native is { IsQuarantined: true };
        internal long? NativeAcceptedFrames => native?.AcceptedFrames;
        internal long Frames => native?.Frames ?? stdinFrames;
        internal long AudioSamples => audio?.Samples ?? 0;
        internal IReadOnlyList<string> VideoArguments
        {
            get;
        }
        internal IReadOnlyList<string>? MuxArguments
        {
            get; private set;
        }
        internal long TargetAudioSamples
        {
            get; private set;
        }
        internal FfmpegEncodingSession(WriterConfiguration config, WriterMedia media, string profile, string path,
            ResolvedEncodingPlan? resolvedPlan, ResolvedOutputTarget resolvedOutputTarget, CancellationToken cancellationToken = default, ResolvedAudioEncodingPlan? resolvedAudio = null,
            WriterPipelineMetrics? metrics = null)
        {
            media.Validate();
            configuration = config;
            this.media = media;
            this.metrics = metrics;
            if (!Path.IsPathFullyQualified(config.FfmpegPath) || !File.Exists(config.FfmpegPath))
            {
                throw new FileNotFoundException("Select an existing absolute FFmpeg executable path.");
            }

            videoPlan = config.VideoEnabled ? resolvedPlan : null;
            audioPlan = config.AudioEnabled ? resolvedAudio ?? AudioEncodingPlanResolver.Resolve(config, media) : null;
            outputTarget = resolvedOutputTarget ?? throw new ArgumentNullException(nameof(resolvedOutputTarget));
            if (config.VideoEnabled)
            {
                if (Plan.Configuration != config || Plan.Media != media || Plan.ColorSpace != profile || Plan.OutputTarget != outputTarget)
                {
                    throw new InvalidDataException("Resolved encoder plan does not match the frozen job.");
                }
            }
            finalization = videoPlan?.Finalization ?? OutputFinalizationPlan.ForAudioOnly(outputTarget);
            files = new(path, outputTarget.Container.Token, finalization);
            VideoArguments = config.VideoEnabled ? FfmpegArgumentBuilder.Video(Plan, files.VideoPath) : [];
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            ownedCancellationToken = cancellation.Token;
            try
            {
                // 映像より先に届く音声も受けられるよう、音声が有効なときだけ先に開く。
                if (audioPlan is not null)
                {
                    audio = files.OpenAudio();
                }
            }
            catch { Dispose(); throw; }
        }
        internal void AcceptInput(long sequence)
        {
            lock (audioGate)
            {
                ownedCancellationToken.ThrowIfCancellationRequested();
                if (closed || disposed || !configuration.VideoEnabled || InputFrames != sequence)
                {
                    throw new InvalidOperationException("Encoder input is closed or out of order.");
                }

                // 出力のない区間も音声長に含める。送信側は実際に書いた Frames だけを更新する。
                InputFrames = checked(InputFrames + 1);
            }
        }

        internal NativeVideoOutput? TryOpenNative(NativeVideoFactory factory, NativeVideoDevice device,
            VideoEncodingRoutePlan route)
        {
            if (InputFrames != 0 || video is not null || native is not null || closed || disposed)
            {
                throw new InvalidOperationException("The video route has already been selected.");
            }

            native = NativeVideoOutput.TryCreate(factory, device, route, Plan, files.VideoPath, ownedCancellationToken, metrics);
            return native;
        }

        internal void WriteVideo(PackedFrame frame, int pending)
        {
            if (!configuration.VideoEnabled || native is not null)
            {
                throw new InvalidOperationException("Video output is disabled.");
            }

            if (closed || disposed)
            {
                throw new InvalidOperationException("Encoder input is closed.");
            }

            if (frame.ValidByteCount != Plan.Layout.ByteCount || frame.OwnedBuffer.Length != frame.ValidByteCount)
            {
                throw new InvalidDataException("Packed frame size mismatch.");
            }

            var observer = metrics?.Frame(frame.Sequence);
            cancellation.Token.ThrowIfCancellationRequested();
            if (video is null)
            {
                lock (processGate)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    using var startup = observer?.Measure(WriterStage.EncoderStart);
                    video = new FfmpegProcess(configuration.FfmpegPath, VideoArguments, cancellation.Token, hardwareEncoder: Plan.IsHardware ? Plan.Encoder : null);
                    activeProcess = video;
                }
            }
            for (long i = 0; i < frame.RepeatCount; i++)
            {
                using (observer?.Measure(WriterStage.PipeWrite, frame.ValidByteCount, pending))
                {
                    video.Write(frame.OwnedBuffer);
                }

                stdinFrames++;
            }
        }

        internal void CompleteStdin()
        {
            using var finalize = metrics?.Measure(WriterStage.FinalizeVideo);
            video?.Complete();
            lock (processGate)
            {
                video?.Dispose();
                video = null;
                activeProcess = null;
                ownedCancellationToken.ThrowIfCancellationRequested();
            }
        }

        internal bool OwnsRequestedCancellation(CancellationToken token) => token == ownedCancellationToken && ownedCancellationToken.IsCancellationRequested;
        internal void WriteAudio(float[] samples)
        {
            if (closed || disposed)
            {
                throw new InvalidOperationException("Encoder input is closed.");
            }

            if (audio is null)
            {
                return;
            }

            cancellation.Token.ThrowIfCancellationRequested();
            using var write = metrics?.Measure(WriterStage.AudioWrite, bytes: samples.Length * sizeof(float));
            lock (audioGate)
            {
                if (closed || disposed)
                {
                    throw new InvalidOperationException("Encoder input is closed.");
                }

                audio.Write(samples);
            }
        }
        internal void CloseInput()
        {
            lock (audioGate)
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                if (audio is null || audioPlan is null)
                {
                    return;
                }

                using var flush = metrics?.Measure(WriterStage.AudioFlush);
                try
                {
                    if (cancellation.IsCancellationRequested || (configuration.VideoEnabled ? InputFrames == 0 : AudioSamples == 0))
                    {
                        return;
                    }

                    AudioSpan = ResolvedAudioSpan.Create(audioPlan, media, InputFrames, AudioSamples, configuration.VideoEnabled);
                    TargetAudioSamples = AudioSpan.OutputSamples;
                    audio.Flush();
                }
                finally
                {
                    audio.Dispose();
                }
            }
        }
        internal void FinalizeOutput()
        {
            lock (executionGate)
            {
                FinalizeCore();
            }
        }
        private void FinalizeCore()
        {
            if (finalized)
            {
                return;
            }

            CloseInput();
            ownedCancellationToken.ThrowIfCancellationRequested();
            if (configuration.VideoEnabled)
            {
                if (Frames == 0)
                {
                    throw new InvalidDataException("Cannot finalize an empty video.");
                }

                if (native is { IsComplete: false } || video is not null)
                {
                    throw new InvalidOperationException("Video input has not drained.");
                }
            }
            else if (AudioSamples == 0)
            {
                throw new InvalidDataException("Cannot finalize empty audio.");
            }

            if (finalization.RequiresHdrPatch)
            {
                using var hdr = metrics?.Measure(WriterStage.Hdr);
                ModernCodecHdrMetadataPatcher.Apply(files.VideoPath, Plan, ownedCancellationToken);
            }

            if (finalization.RequiresMux)
            {
                // 音声長は入力を閉じた時点のフレーム数とサンプル数で確定している。
                var args = MuxArgumentBuilder.Prepared(configuration, outputTarget, finalization, videoPlan?.OutputRate, audioPlan, AudioSpan,
                    configuration.VideoEnabled ? files.VideoPath : null, files.AudioPath, files.CompletedPath);
                MuxArguments = args;
                using var mux = metrics?.Measure(WriterStage.Mux);
                RunOwned(args);
            }

            lock (processGate)
            {
                if (aborted)
                {
                    throw new OperationCanceledException();
                }
            }

            ownedCancellationToken.ThrowIfCancellationRequested();
            files.CheckCompletedOutput();
            finalized = true;
        }
        private void RunOwned(IEnumerable<string> args)
        {
            FfmpegProcess process;
            lock (processGate)
            {
                if (aborted)
                {
                    throw new OperationCanceledException();
                }

                process = new FfmpegProcess(configuration.FfmpegPath, args, cancellation.Token);
                activeProcess = process;
            }
            try
            {
                process.Complete();
            }
            finally { lock (processGate) { try { process.Dispose(); } finally { activeProcess = null; } } }
        }
        internal void Commit()
        {
            lock (processGate)
            {
                if (committed)
                {
                    return;
                }

                if (!finalized || disposed || aborted)
                {
                    throw new InvalidOperationException("Output has not finalized.");
                }

                using var commit = metrics?.Measure(WriterStage.Commit);
                files.CommitOutput(ownedCancellationToken);
                committed = true;
            }
        }
        internal void Abort()
        {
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
                lock (processGate)
                {
                    aborted = true;
                    activeProcess?.Stop();
                }
            }
            catch (Exception ex) { failure ??= ex; }
            if (failure is not null)
            {
                throw new IOException("Encoder cancellation or termination failed.", failure);
            }
        }
        public void Dispose()
        {
            Exception? failure = null;
            try
            {
                Abort();
            }
            catch (Exception ex) { failure = ex; }
            lock (executionGate)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                FfmpegProcess? current;
                lock (processGate)
                {
                    current = activeProcess;
                    activeProcess = null;
                }
                void Attempt(Action action)
                {
                    try
                    {
                        action();
                    }
                    catch (Exception ex) { failure ??= ex; }
                }
                Attempt(() => current?.Dispose());
                Attempt(() => native?.Dispose());
                if (!ReferenceEquals(video, current))
                {
                    Attempt(() => video?.Dispose());
                }

                video = null;
                lock (audioGate)
                {
                    Attempt(() => audio?.Dispose());
                }
                Attempt(files.Dispose);

                lock (cancellationGate)
                {
                    cancellationDisposed = true;
                    cancellation.Dispose();
                }
            }
            if (failure is not null)
            {
                throw new IOException("Encoder cleanup failed.", failure);
            }
        }
    }
}
