using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.ColorManagement.Adapter.FileRgb;
using System.IO;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using ColorMatrix = YMM4ColorManagementPlugin.PluginApi.Frames.ColorMatrix;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.ColorManagement.Adapter.VideoInput
{
    // 復号をホストの更新と結び、更新内で選ばれた画素と色を同じ借用に載せます。
    internal sealed class FfmpegManagedVideoSource : IVideoFileSource, IColorManagedVideoFileSource, IVideoSourcePrefetch
    {
        // フレームの同一性は更新スコープと受理済みの GPU 資源で照合する。
        private const string FrameProvenance = "bundled-ffmpeg-source-rgb";

        private readonly object gate = new();
        private readonly FfmpegVideoSource source;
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
        private FfmpegManagedVideoSource(FfmpegVideoSource source, IGraphicsDevicesAndContext graphics, VideoFileSourceCreationContext creation)
        {
            this.source = source;
            cancellation = creation.CancellationToken;
            sourceCompletion = source.Completion;
            SourceSignal = new Facts(source.SourceFacts).Signal();
            frames = new DirectXVideoFrameFactory(graphics.DeviceContext, creation.ResourceMemory);
        }
        internal static IVideoFileSource? Open(IGraphicsDevicesAndContext graphics, string path, VideoFileSourceCreationContext creation)
        {
            var source = OpenInput(graphics, path, creation, standardOutput: false);
            if (source is null)
            {
                return null;
            }

            FfmpegManagedVideoSource? wrapper = null;
            try
            {
                wrapper = new FfmpegManagedVideoSource(source, graphics, creation);
                creation.TrackCleanup(wrapper.Completion);
                return wrapper;
            }
            catch (Exception primary)
            {
                try
                {
                    if (wrapper is null)
                    {
                        source.Dispose();
                    }
                    else
                    {
                        wrapper.Dispose();
                    }
                }
                catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                throw;
            }
        }

        internal static FfmpegVideoSource? OpenInput(IGraphicsDevicesAndContext graphics, string path,
            VideoFileSourceCreationContext creation, bool standardOutput)
        {
            creation.CancellationToken.ThrowIfCancellationRequested();
            var memory = new InputMemoryEndpoint(creation.ResourceMemory, graphics.DeviceContext);
            return (FfmpegVideoSource?)Opening.FfmpegVideoInputFactory.OpenInput(
                graphics, path, memory, creation.CancellationToken, creation.TrackCleanup, standardOutput);
        }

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
        private sealed class Scope(FfmpegManagedVideoSource owner, VideoFileSourceUpdateContext borrowed) : IDisposable
        {
            private int closed; public void Dispose()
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
        int IVideoSourcePrefetch.PrefetchFrameIndex(TimeSpan time, CancellationToken token) => source.PrefetchFrameIndex(time, token);
        int IVideoSourcePrefetch.PrefetchFrameIndex(TimeSpan time, CancellationToken token, bool preview) =>
            preview ? source.PrefetchPreviewFrame(time, token) : source.PrefetchFrameIndex(time, token);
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
                var assignment = (request.AssignmentMode == InputColorAssignmentMode.Auto ? 0 : request.AssignmentMode == InputColorAssignmentMode.Override ? 1 : -1,
                    request.AssignmentGeneration, Primaries(request.OverridePrimaries), Transfer(request.OverrideTransfer), Matrix(request.OverrideMatrix), Range(request.OverrideRange),
                    request.AllowReliableEmbeddedMetadata, request.AllowCodecContainerInference, request.AllowAssumedColorFallback);
                RawVideoFrame? raw;
                try
                {
                    raw = source.PrepareFrame(time, snapshot.SnapshotId, assignment, (int)request.ExecutionDomain, cancellation, () => Require(current));
                }
                catch (OperationCanceledException error) when (
                    error.CancellationToken == cancellation && cancellation.IsCancellationRequested)
                {
                    throw new VideoSourceOwnerRetiredException("The video input owner canceled the pending frame.", error);
                }
                try
                {
                    Require(current);
                    var facts = new Facts(raw.Facts);
                    var color = facts.Color();
                    var description = SourceRgbDescriptionResolver.CreateVideo(color.Primaries.Effective, color.Transfer.Effective);
                    var bitmap = raw.Pixels as ID2D1Bitmap1 ?? throw new InvalidDataException("Bundled raw pixels must be a native bitmap.");
                    var timing = new VideoFrameTiming(raw.Timestamp, raw.Position, raw.Duration);
                    var geometry = new VideoFrameGeometry(raw.Width, raw.Height, raw.Transform);
                    var accepted = raw.GetAcceptedPixels();
                    if (accepted.Bitmap != bitmap.NativePointer.ToInt64() || accepted.ResourceGeneration <= 0 || accepted.FrameSequence <= 0)
                    {
                        throw new InvalidDataException("Bundled raw acceptance does not match its actual pixels.");
                    }

                    var owned = raw;
                    var boundedOpaque = color.StorageId == "nv12" && color.BitDepth == 8 && color.Matrix.Effective == ColorMatrix.Bt709Ncl
                        && color.Range.Effective is ColorRange.Full or ColorRange.Limited;
                    var completion = boundedOpaque ? owned.GetCompletedPixels() : default;
                    var useCompletion = completion.Bitmap == accepted.Bitmap && completion.Device == current.Context.DeviceId
                        && completion.Queue == current.Context.QueueId && completion.DeviceGeneration == accepted.DeviceGeneration
                        && completion.ResourceGeneration == accepted.ResourceGeneration && completion.FrameSequence == accepted.FrameSequence;
                    raw = null;
                    var pixels = boundedOpaque ? frames.CreateAcceptedSourceFrame(current, bitmap, description, FrameProvenance, owned,
                        () => owned.GetAcceptedPixels() == accepted,
                        useCompletion ? () => owned.GetCompletedPixels() == completion : null)
                        : frames.CreateFrame(current, bitmap, description, FrameProvenance, owned);
                    pending = DecodedVideoFrame.Create(current, pixels, timing, geometry, color);
                    Require(current);
                }
                finally { raw?.Dispose(); }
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
                    throw new AggregateException("Bundled video cleanup failed.", errors);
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
        private sealed class Facts(RawVideoFacts value)
        {
            internal VideoInputSourceSignal Signal()
            {
                static int First((int Frame, int Codec, int Container, int, int) v) => v.Frame > 0 ? v.Frame : v.Codec > 0 ? v.Codec : v.Container > 0 ? v.Container : 0;
                var transfer = FfmpegFileRgbColor.ReadTransfer(First(value.GetTransfer()));
                return new()
                {
                    StorageId = value.StorageId,
                    BitDepth = value.BitDepth,
                    Primaries = FfmpegFileRgbColor.ReadPrimaries(First(value.GetPrimaries())),
                    Transfer = transfer,
                    Matrix = ReadMatrix(First(value.GetMatrix())),
                    Range = ReadRange(First(value.GetRange())),
                    ReferenceWhiteNits = 100,
                    NominalPeakNits = transfer == ColorTransfer.Pq ? 10000 : transfer == ColorTransfer.Hlg ? 1000 : 100
                };
            }
            private static VideoColorAxis<T> Map<T>((int Frame, int Codec, int Container, int Effective, int Provenance) axis, Func<int, T> map) where T : struct, Enum
                => new(map(axis.Frame), map(axis.Codec != 0 ? axis.Codec : axis.Container), map(axis.Effective), axis.Provenance switch
                {
                    1 => SourceColorAxisProvenance.ReliableEmbeddedMetadata,
                    2 => SourceColorAxisProvenance.CodecContainerInference,
                    3 => SourceColorAxisProvenance.UserOverride,
                    4 => SourceColorAxisProvenance.AssumedFallback,
                    _ => SourceColorAxisProvenance.Unknown
                });
            internal VideoSourceColorInfo Color() => new(value.StorageId, value.BitDepth, Map(value.GetPrimaries(), FfmpegFileRgbColor.ReadPrimaries), Map(value.GetTransfer(), FfmpegFileRgbColor.ReadTransfer), Map(value.GetMatrix(), ReadMatrix), Map(value.GetRange(), ReadRange), value.MaxCll);
        }
        private static ColorMatrix ReadMatrix(int v) => v switch { 1 => ColorMatrix.Bt709Ncl, 2 => ColorMatrix.Bt2020Ncl, 3 => ColorMatrix.IdentityRgb, 4 => ColorMatrix.Bt601, _ => ColorMatrix.Unknown };
        private static ColorRange ReadRange(int v) => v switch { 1 => ColorRange.Limited, 2 => ColorRange.Full, _ => ColorRange.Unknown };
        private static int Primaries(ColorPrimaries v) => v switch { ColorPrimaries.Bt709 => 1, ColorPrimaries.Bt2020 => 2, ColorPrimaries.Smpte170M => 3, ColorPrimaries.Bt470Bg => 4, ColorPrimaries.Unknown => 0, _ => -1 };
        private static int Transfer(ColorTransfer v) => v switch { ColorTransfer.Bt709 => 1, ColorTransfer.Pq => 2, ColorTransfer.Hlg => 3, ColorTransfer.Smpte170M => 4, ColorTransfer.Srgb => 5, ColorTransfer.Unknown => 0, _ => -1 };
        private static int Matrix(ColorMatrix v) => v switch { ColorMatrix.Bt709Ncl => 1, ColorMatrix.Bt2020Ncl => 2, ColorMatrix.IdentityRgb => 3, ColorMatrix.Bt601 => 4, ColorMatrix.Unknown => 0, _ => -1 };
        private static int Range(ColorRange v) => v switch { ColorRange.Limited => 1, ColorRange.Full => 2, ColorRange.Unknown => 0, _ => -1 };
    }
}
