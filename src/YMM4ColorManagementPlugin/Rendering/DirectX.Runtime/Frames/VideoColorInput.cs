using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames
{
    /// <summary>選択された公開動画ソースの更新と、ホストが所有する接続・画素の返却を結びます。</summary>
    internal sealed class VideoColorInput : IVideoFileSource, IColorManagedVideoFileSource, IVideoSourcePrefetch
    {
        private readonly object gate = new();
        private readonly IVideoColorSource source;
        private readonly DirectXVideoFrameFactory frames;
        private readonly Task sourceCompletion;
        private readonly CancellationToken cancellation;
        private VideoFileSourceBinding? attachment;
        private VideoFileSourceUpdateContext? update;
        private DecodedVideoFrame? pending;
        private int disposed;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Completion => completion.Task;
        public VideoInputSourceSignal SourceSignal
        {
            get;
        }
        public ExecutionContextStamp SourceContext => frames.Context;
        public TimeSpan Duration => source.Duration;
        public ID2D1Image Output => source.Output;
        internal VideoColorInput(IVideoColorSource source, IGraphicsDevicesAndContext graphics,
            VideoFileSourceCreationContext creation, Task sourceCompletion)
        {
            this.source = source;
            cancellation = creation.CancellationToken;
            this.sourceCompletion = sourceCompletion;
            SourceSignal = source.SourceSignal ?? throw new InvalidDataException("Video source facts are unavailable.");
            frames = new DirectXVideoFrameFactory(graphics.DeviceContext, creation.ResourceMemory);
        }
        internal static IColorManagedVideoFileRgbPublisher AttachPublisher(IVideoColorSource source, IGraphicsDevicesAndContext graphics)
            => new VideoRgbPublisher(graphics.DeviceContext, source);

        public void Attach(VideoFileSourceBinding borrowed)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed != 0, this);
                borrowed.RequireCurrent();
                if (attachment is not null)
                {
                    throw new InvalidOperationException("Video source is already attached.");
                }

                attachment = borrowed;
            }
        }
        public void Detach(VideoFileSourceBinding borrowed)
        {
            lock (gate)
            {
                if (!ReferenceEquals(attachment, borrowed) || update is not null)
                {
                    throw new InvalidOperationException("Video detach requires its idle binding.");
                }

                attachment = null;
                source.Reset();
            }
        }
        private void Require(VideoFileSourceUpdateContext borrowed)
        {
            borrowed.RequireCurrent();
            if (disposed != 0 || !ReferenceEquals(update, borrowed) || attachment?.IsCurrent != true || borrowed.Binding != attachment.Stamp || borrowed.Context != frames.Context)
            {
                throw new VideoInputResolutionSnapshotStaleException();
            }
        }
        public IDisposable BeginUpdate(VideoFileSourceUpdateContext borrowed)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed != 0, this);
                borrowed.RequireCurrent();
                if (update is not null || attachment?.IsCurrent != true || borrowed.Binding != attachment.Stamp || borrowed.Context != frames.Context)
                {
                    throw new VideoInputResolutionSnapshotStaleException();
                }

                update = borrowed;
                return new Scope(this, borrowed);
            }
        }
        private sealed class Scope(VideoColorInput owner, VideoFileSourceUpdateContext borrowed) : IDisposable
        {
            private int closed;
            public void Dispose()
            {
                lock (owner.gate)
                {
                    if (Interlocked.Exchange(ref closed, 1) != 0)
                    {
                        return;
                    }

                    if (!ReferenceEquals(owner.update, borrowed))
                    {
                        throw new InvalidOperationException("Video Update stack changed.");
                    }

                    owner.update = null;
                    var ready = owner.pending;
                    owner.pending = null;
                    ready?.Dispose();
                }
            }
        }
        public bool TryAcquireFrame(VideoFileSourceUpdateContext borrowed, out DecodedVideoFrame? frame)
        {
            lock (gate)
            {
                Require(borrowed);
                frame = pending;
                pending = null;
                return frame is not null;
            }
        }
        public int GetFrameIndex(TimeSpan time) => source.GetFrameIndex(time);
        int IVideoSourcePrefetch.PrefetchFrameIndex(TimeSpan time, CancellationToken token) => source.PrefetchFrameIndex(time, token, false);
        int IVideoSourcePrefetch.PrefetchFrameIndex(TimeSpan time, CancellationToken token, bool preview) =>
            source.PrefetchFrameIndex(time, token, preview);
        public void Update(TimeSpan time)
        {
            lock (gate)
            {
                var current = update ?? throw new InvalidOperationException("Video Update requires its Host scope.");
                Require(current);
                if (pending is not null)
                {
                    throw new InvalidOperationException("Video Update already prepared a frame.");
                }

                var snapshot = current.Resolution;
                var request = snapshot.Request;
                var input = new VideoFrameRequest(time, snapshot.SnapshotId, request.AssignmentGeneration,
                    request.OverridePrimaries, request.OverrideTransfer, request.OverrideMatrix, request.OverrideRange,
                    request.AllowReliableEmbeddedMetadata, request.AllowCodecContainerInference, request.AllowAssumedColorFallback,
                    request.ExecutionDomain == SourceExecutionDomain.Export, current.AllowConsumerOrderedGpuInput, cancellation,
                    () => Require(current));
                VideoRgbFrame frame;
                try
                {
                    frame = source.ReadFrame(input) ?? throw new InvalidDataException("Video source did not publish this update.");
                }
                catch (OperationCanceledException error) when (
                    error.CancellationToken == cancellation && cancellation.IsCancellationRequested)
                {
                    throw new VideoSourceOwnerRetiredException("The video input owner canceled the pending frame.", error);
                }

                var lease = frame.Pixels ?? throw new InvalidDataException("Video source did not supply pixels.");
                try
                {
                    Require(current);
                    var color = frame.SourceColor;
                    if (!ReferenceEquals(frame.Request, input)
                        || !VideoSourceColorValidation.TryValidate(color, request, out _)
                        || color.Primaries.Effective != lease.Primaries || color.Transfer.Effective != lease.Transfer)
                    {
                        throw new InvalidDataException("Video pixels do not match this update and its source color.");
                    }

                    var description = SourceRgbDescriptionResolver.CreateVideo(lease.Primaries, lease.Transfer);
                    var owned = lease;
                    lease = null;
                    var pixels = frames.CreateSourceFrame(current, description, owned);
                    pending = DecodedVideoFrame.Create(current, pixels, frame.Timing, frame.Geometry, color);
                    Require(current);
                }
                finally { lease?.Dispose(); }
            }
        }
        public void Dispose()
        {
            lock (gate)
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                {
                    return;
                }

                attachment = null;
                List<Exception> errors = [];
                void Free(Action action)
                {
                    try
                    {
                        action();
                    }
                    catch (Exception error) { errors.Add(error); }
                }
                Free(() => pending?.Dispose());
                pending = null;
                Free(source.Dispose);
                Free(frames.Dispose);
                _ = Finish(errors);
                if (errors.Count != 0)
                {
                    throw new AggregateException("Video cleanup failed.", errors);
                }
            }
        }
        private async Task Finish(List<Exception> errors)
        {
            foreach (var task in new[] { sourceCompletion, frames.Completion })
            {
                try
                {
                    await task.ConfigureAwait(false);
                }
                catch (Exception error) { errors.Add(error); }
            }

            if (errors.Count == 0)
            {
                completion.TrySetResult();
            }
            else
            {
                completion.TrySetException(new AggregateException(errors));
            }
        }
    }
}
