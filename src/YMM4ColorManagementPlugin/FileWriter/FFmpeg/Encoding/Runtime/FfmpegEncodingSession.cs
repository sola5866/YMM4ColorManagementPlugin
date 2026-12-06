using System.Globalization;
using System.Runtime.InteropServices;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Runtime
{
    /// <summary>映像はパイプ、ステレオ音声はディスクに書き込み、Writer の破棄時に多重化して出力先を置き換えます。</summary>
    internal sealed class FfmpegEncodingSession : IDisposable
    {
        private readonly WriterConfiguration configuration;
        private readonly WriterMedia media;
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
        private readonly object cancellationGate = new();
        private bool cancellationDisposed;
        internal long InputFrames
        {
            get; private set;
        }
        private readonly string finalPath, videoPath, audioPath, muxPath;
        private readonly List<string> owned = new();
        private FfmpegProcess? video;
        private readonly object processGate = new();
        private readonly object executionGate = new();
        private FfmpegProcess? activeProcess;
        private bool aborted;
        private FileStream? audio;
        private readonly object audioGate = new();
        private bool closed, finalized, committed, disposed;
        internal long Frames
        {
            get; private set;
        }
        internal long AudioSamples
        {
            get; private set;
        }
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
            ResolvedEncodingPlan? resolvedPlan, ResolvedOutputTarget resolvedOutputTarget, CancellationToken cancellationToken = default, ResolvedAudioEncodingPlan? resolvedAudio = null)
        {
            media.Validate();
            configuration = config;
            this.media = media;
            finalPath = Path.GetFullPath(path);
            // 出力先の選択と上書き確認は YMM4 が担当する。
            // エンコード中は既存の出力先を保持し、新しいファイルの
            // 確定と検証が終わってから置き換える。
            if (Directory.Exists(finalPath))
            {
                throw new IOException("The output path is an existing directory.");
            }

            if (!Path.IsPathFullyQualified(config.FfmpegPath) || !File.Exists(config.FfmpegPath))
            {
                throw new FileNotFoundException("Select an existing absolute FFmpeg executable path.");
            }

            videoPlan = config.VideoEnabled ? resolvedPlan : null;
            audioPlan = config.AudioEnabled ? resolvedAudio ?? AudioEncodingPlanResolver.Resolve(config, media) : null;
            outputTarget = resolvedOutputTarget ?? throw new ArgumentNullException(nameof(resolvedOutputTarget));
            if (config.VideoEnabled)
            {
                if (Plan.Configuration != config || Plan.Media != media || Plan.ColorSpace != profile)
                {
                    throw new InvalidDataException("Resolved encoder plan does not match the frozen job.");
                }
            }
            var prefix = finalPath + ".partial." + Guid.NewGuid().ToString("N");
            videoPath = prefix + ".video.mp4";
            audioPath = prefix + ".f32";
            muxPath = prefix + "." + config.Container;
            VideoArguments = config.VideoEnabled ? FfmpegArgumentBuilder.Video(Plan, videoPath) : Array.Empty<string>();
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            ownedCancellationToken = cancellation.Token;
            try
            {
                audio = new FileStream(audioPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                owned.Add(audioPath);
                owned.Add(videoPath);
                owned.Add(muxPath);
                // 映像より先に届いた音声は、このセッションが映像プロセスを起動せずに一時ファイルへ書き込む。
            }
            catch { Dispose(); throw; }
        }
        internal void WriteVideo(byte[] packed)
        {
            if (!configuration.VideoEnabled)
            {
                throw new InvalidOperationException("Video output is disabled.");
            }

            if (closed || disposed)
            {
                throw new InvalidOperationException("Encoder input is closed.");
            }

            if (packed.Length != Plan.Layout.ByteCount)
            {
                throw new InvalidDataException("Packed frame size mismatch.");
            }

            cancellation.Token.ThrowIfCancellationRequested();
            if (video is null)
            {
                lock (processGate)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    video = new FfmpegProcess(configuration.FfmpegPath, VideoArguments, cancellation.Token);
                    activeProcess = video;
                }
            }
            long target = Plan.InputRate.OutputCount(checked(InputFrames + 1), Plan.OutputRate);
            while (Frames < target)
            {
                video.Write(packed);
                Frames++;
            }
            lock (audioGate)
            {
                InputFrames++;
            }
        }
        internal bool OwnsRequestedCancellation(CancellationToken token) => token == ownedCancellationToken && ownedCancellationToken.IsCancellationRequested;
        internal void WriteAudio(float[] samples)
        {
            if (closed || disposed)
            {
                throw new InvalidOperationException("Encoder input is closed.");
            }

            if (!configuration.AudioEnabled)
            {
                return;
            }

            cancellation.Token.ThrowIfCancellationRequested();
            if (samples.Length % 2 != 0 || samples.Any(x => !float.IsFinite(x)))
            {
                throw new InvalidDataException("Audio must be finite interleaved stereo floats.");
            }

            lock (audioGate)
            {
                if (closed || disposed)
                {
                    throw new InvalidOperationException("Encoder input is closed.");
                }

                audio!.Write(MemoryMarshal.AsBytes(samples.AsSpan()));
                AudioSamples = checked(AudioSamples + samples.Length / 2);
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
                try
                {
                    if (cancellation.IsCancellationRequested || (configuration.VideoEnabled ? InputFrames == 0 : AudioSamples == 0))
                    {
                        return;
                    }

                    if (audioPlan is not null)
                    {
                        AudioSpan = ResolvedAudioSpan.Create(audioPlan, media, InputFrames, AudioSamples, configuration.VideoEnabled);
                        TargetAudioSamples = AudioSpan.OutputSamples;
                    }
                    audio?.Flush(true);
                }
                finally { audio?.Dispose(); audio = null; }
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

                video!.Complete();
                lock (processGate)
                {
                    video.Dispose();
                    video = null;
                    activeProcess = null;
                    if (aborted)
                    {
                        throw new OperationCanceledException();
                    }
                }
            }
            else if (AudioSamples == 0)
            {
                throw new InvalidDataException("Cannot finalize empty audio.");
            }

            if (configuration.VideoEnabled)
            {
                ModernCodecHdrMetadataPatcher.Apply(videoPath, Plan, cancellation.Token);
            }
            // 受け取ったフレームとサンプルの最終区間をここで確定する。一つのプロセスで
            // 長さの調整、モノラル化、リサンプリング、エンコード、多重化を行う。
            var args = MuxArgumentBuilder.Prepared(configuration, outputTarget, videoPlan?.OutputRate, audioPlan, AudioSpan, configuration.VideoEnabled ? videoPath : null, audioPath, muxPath);
            MuxArguments = args;
            RunOwned(args);
            lock (processGate)
            {
                if (aborted)
                {
                    throw new OperationCanceledException();
                }
            }

            if (!File.Exists(muxPath) || new FileInfo(muxPath).Length == 0)
            {
                throw new IOException("FFmpeg produced no completed output.");
            }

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

                File.Move(muxPath, finalPath, overwrite: true);
                owned.Remove(muxPath);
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
                if (!ReferenceEquals(video, current))
                {
                    Attempt(() => video?.Dispose());
                }

                video = null;
                Attempt(() => audio?.Dispose());
                audio = null;
                foreach (var path in owned)
                {
                    Attempt(() => { if (File.Exists(path)) { File.Delete(path); } });
                }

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
