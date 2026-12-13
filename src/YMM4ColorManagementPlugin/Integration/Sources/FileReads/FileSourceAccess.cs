using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.Integration.Composition;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Integration.Sources.FileInputs;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FileSources;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.Integration.Sources.FileReads
{
    internal sealed class FileSourceAccess(HostComposition host, StockBitmapProvenance bitmapProvenance,
        Func<bool> tryEnterFileRead, Action exitFileRead) : IColorManagedFileSourceAccess
    {
        private readonly ConditionalWeakTable<object, ManagedVideoSourceOutput> videoReaders = new();
        private readonly ConditionalWeakTable<IVideoFileSource, StandardVideoSourceOutput> standardVideoReaders = new();
        private int standardVideoReaderCount;
        private long nextVideoUpdate;

        internal ColorResult<IColorSourceOutput> AttachVideoOutput(ColorGraphicsSession session, IVideoFileSource source, SourceReadRequest request)
        {
            var retained = AttachManagedVideoOutput(session, source, request);
            if (retained.Status != ColorStatus.Unsupported || source.GetType() != NativeVideoSourceBoundary.Cached)
            {
                return retained;
            }

            if (!tryEnterFileRead())
            {
                return ColorResult<IColorSourceOutput>.FromStatus(ColorStatus.Stopped);
            }

            try
            {
                var observed = NativeVideoSourceBoundary.ObserveCached(source);
                if (!VideoSourceFactoryConnection.TryGetOrigin(observed.Source, out var origin) || origin is null
                    || origin.Managed || origin.HostGeneration != host.Generation || !ReferenceEquals(origin.Graphics, observed.Graphics)
                    || request.Precision == SourcePrecision.Rgba32Float && observed.Source is not IColorImageOutput)
                {
                    return ColorResult<IColorSourceOutput>.FromStatus(ColorStatus.Unsupported);
                }

                lock (standardVideoReaders)
                {
                    if (standardVideoReaders.TryGetValue(observed.Source, out _))
                    {
                        return ColorResult<IColorSourceOutput>.FromStatus(ColorStatus.Busy);
                    }

                    var output = new StandardVideoSourceOutput(session, source, observed.Source, request,
                        (ulong)host.Identities.Get(source).LocalId, tryEnterFileRead, exitFileRead, Detach);
                    standardVideoReaders.Add(observed.Source, output);
                    Interlocked.Increment(ref standardVideoReaderCount);
                    return ColorResult<IColorSourceOutput>.Ok(output);
                }

                void Detach(StandardVideoSourceOutput output)
                {
                    lock (standardVideoReaders)
                    {
                        if (standardVideoReaders.TryGetValue(observed.Source, out var active) && ReferenceEquals(active, output))
                        {
                            standardVideoReaders.Remove(observed.Source);
                            Interlocked.Decrement(ref standardVideoReaderCount);
                        }
                    }
                }
            }
            finally { exitFileRead(); }
        }

        internal ColorResult<IColorSourceOutput> AttachImageOutput(ColorGraphicsSession session, IImageFileSource source, SourceReadRequest request)
        {
            if (!tryEnterFileRead())
            {
                return ColorResult<IColorSourceOutput>.FromStatus(ColorStatus.Stopped);
            }

            try
            {
                var update = new ColorUpdateId((ulong)host.Identities.Get(source).LocalId, 1);
                if (TryAttachCurrentImage(source, session.Devices, out var reader) && reader is not null)
                {
                    var typed = new OriginalImageSourceOutput(session, source, reader, request, update);
                    return ColorResult<IColorSourceOutput>.Ok(typed);
                }

                var image = source.Output;
                ColorOutputInfo? publication;
                if (source is IColorImageOutput output)
                {
                    publication = output.OutputColor;
                }
                else if (!bitmapProvenance.TryGetStandardFileColor(source, session.Devices, out publication))
                {
                    return ColorResult<IColorSourceOutput>.FromStatus(ColorStatus.Unsupported,
                        bitmapProvenance.GetFileRgbFailure(source, session.Devices));
                }

                var result = StandardFileGraph.Describe(session, image, publication, request);
                return result.TryGet(out var imageInfo)
                    ? ColorResult<IColorSourceOutput>.Ok(new StandardImageSourceOutput(session, () => source.Output, image!, new(imageInfo, update)))
                    : ColorResult<IColorSourceOutput>.FromStatus(result.Status, result.Detail);
            }
            finally { exitFileRead(); }
        }

        private ColorResult<IColorSourceOutput> AttachManagedVideoOutput(ColorGraphicsSession session, IVideoFileSource source, SourceReadRequest request)
        {
            if (!tryEnterFileRead())
            {
                return ColorResult<IColorSourceOutput>.FromStatus(ColorStatus.Stopped);
            }

            try
            {
                lock (videoReaders)
                {
                    if (videoReaders.TryGetValue(source, out _))
                    {
                        return ColorResult<IColorSourceOutput>.FromStatus(ColorStatus.Busy);
                    }
                    if (source.GetType() != NativeVideoSourceBoundary.Cached)
                    {
                        return ColorResult<IColorSourceOutput>.FromStatus(ColorStatus.Unsupported);
                    }
                    if ((bool)NativeVideoSourceBoundary.CachedDisposed.GetValue(source)!)
                    {
                        return ColorResult<IColorSourceOutput>.FromStatus(ColorStatus.Stopped);
                    }

                    var observed = NativeVideoSourceBoundary.ObserveCached(source);
                    using var actual = observed.Graphics.DeviceContext.Device;
                    using var requested = session.DeviceContext.Device;
                    if (actual.NativePointer == 0 || actual.NativePointer != requested.NativePointer)
                    {
                        return ColorResult<IColorSourceOutput>.FromStatus(ColorStatus.WrongDevice);
                    }

                    var publisher = AttachPublisher(observed.Source, observed.Graphics);
                    if (publisher is null)
                    {
                        return ColorResult<IColorSourceOutput>.FromStatus(ColorStatus.Unsupported);
                    }

                    try
                    {
                        var id = (ulong)host.Identities.Get(source).LocalId;
                        var reader = new ManagedVideoSourceOutput(session, source, observed.Source, observed.Graphics, publisher, request, id, Detach);
                        videoReaders.Add(source, reader);
                        return ColorResult<IColorSourceOutput>.Ok(reader);
                    }
                    catch
                    {
                        publisher.Dispose();
                        throw;
                    }
                }
            }
            finally { exitFileRead(); }

            void Detach(ManagedVideoSourceOutput reader)
            {
                lock (videoReaders)
                {
                    if (videoReaders.TryGetValue(source, out var active) && ReferenceEquals(active, reader))
                    {
                        videoReaders.Remove(source);
                    }
                }
            }
        }

        internal INativeVideoUpdateScope? BeginVideoRead(object source, TimeSpan position)
        {
            videoReaders.TryGetValue(source, out var reader);
            var standard = reader is null ? GetStandardVideoReader(source) : null;
            if (reader is null && standard is null)
            {
                return null;
            }

            if (!tryEnterFileRead())
            {
                if (standard is not null)
                {
                    throw new ObjectDisposedException(nameof(StandardVideoSourceOutput));
                }

                return null;
            }

            INativeVideoUpdateScope? update = null;
            try
            {
                var revision = (ulong)Interlocked.Increment(ref nextVideoUpdate);
                update = reader is not null ? reader.Begin(position, revision, exitFileRead)
                    : standard!.Begin(source, revision, exitFileRead);
                return update;
            }
            finally
            {
                if (update is null)
                {
                    exitFileRead();
                }
            }
        }

        internal void CloseVideoRead(object source)
        {
            if (videoReaders.TryGetValue(source, out var reader))
            {
                reader.Dispose();
            }

            GetStandardVideoReader(source)?.CloseIfSelected(source);
        }

        private StandardVideoSourceOutput? GetStandardVideoReader(object source)
        {
            if (Volatile.Read(ref standardVideoReaderCount) == 0 || source.GetType() != NativeVideoSourceBoundary.Cached
                || (bool)NativeVideoSourceBoundary.CachedDisposed.GetValue(source)!)
            {
                return null;
            }

            var observed = NativeVideoSourceBoundary.ObserveCached(source);
            return standardVideoReaders.TryGetValue(observed.Source, out var reader) ? reader : null;
        }

        public IVideoFileSource? CreateVideo(IGraphicsDevices devices, string path)
        {
            if (!tryEnterFileRead())
            {
                throw new ObjectDisposedException("NativeTimelineCompositionConnection");
            }

            try
            {
                return VideoSourceFactoryConnection.CreateForFileRead(devices, path);
            }
            finally { exitFileRead(); }
        }

        public bool AttachImageRead(IImageFileSource source, IGraphicsDevicesAndContext devices,
            out IColorManagedImageFileReader? reader)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(devices);
            reader = null;
            if (!tryEnterFileRead())
            {
                return false;
            }

            try
            {
                return TryAttachCurrentImage(source, devices, out reader);
            }
            finally { exitFileRead(); }
        }

        private bool TryAttachCurrentImage(IImageFileSource source, IGraphicsDevicesAndContext devices,
            out IColorManagedImageFileReader? reader)
        {
            reader = null;

            if (bitmapProvenance.GetFileOriginal(source, devices) is not { } original)
            {
                return false;
            }

            var attached = new StockOriginalFileReader(host, bitmapProvenance, source, devices, original.Bitmap, original.Path);
            reader = new AdmittedImageFileReader(tryEnterFileRead, exitFileRead, attached);
            return true;
        }

        public bool AttachVideoRead(IVideoFileSource source, out IColorManagedVideoFileReader? reader)
        {
            ArgumentNullException.ThrowIfNull(source);
            reader = null;
            if (!tryEnterFileRead())
            {
                return false;
            }

            try
            {
                return TryAttachCurrentVideo(source, out reader);
            }
            finally { exitFileRead(); }
        }

        private bool TryAttachCurrentVideo(IVideoFileSource source, out IColorManagedVideoFileReader? reader)
        {
            reader = null;

            if (source.GetType() != NativeVideoSourceBoundary.Cached)
            {
                return false;
            }

            var observed = NativeVideoSourceBoundary.ObserveCached(source);
            var publisher = AttachPublisher(observed.Source, observed.Graphics);
            if (publisher is null)
            {
                return false;
            }

            reader = new FileVideoReader(tryEnterFileRead, exitFileRead, source, observed.Source, observed.Graphics, publisher);
            return true;
        }

        private IColorManagedVideoFileRgbPublisher? AttachPublisher(IVideoFileSource backend, IGraphicsDevicesAndContext graphics)
        {
            if (!VideoSourceFactoryConnection.TryGetOrigin(backend, out var origin)
                || origin is null || origin.Managed || origin.HostGeneration != host.Generation
                || !ReferenceEquals(origin.Graphics, graphics))
            {
                return null;
            }

            if (backend is not IVideoColorSource source)
            {
                return null;
            }

            PluginApiContract.RequireCompatibleAssembly(source.GetType());
            return VideoColorInput.AttachPublisher(source, graphics);
        }
    }
}
