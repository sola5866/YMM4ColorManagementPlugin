using System.Reflection;
using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using System.Runtime.ExceptionServices;
using YMM4ColorManagementPlugin.Integration.Composition;
using YMM4ColorManagementPlugin.Integration.Composition.Adapters;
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
        private readonly ConditionalWeakTable<object, TypedVideoReader> videoReaders = new();
        private long nextVideoUpdate;

        internal ColorResult<IColorFrameReader> AttachVideo(ColorGraphicsSession session, IVideoFileSource source, SourceReadRequest request)
        {
            if (!tryEnterFileRead())
            {
                return ColorResult<IColorFrameReader>.FromStatus(ColorStatus.Stopped);
            }

            try
            {
                lock (videoReaders)
                {
                    if (videoReaders.TryGetValue(source, out _))
                    {
                        return ColorResult<IColorFrameReader>.FromStatus(ColorStatus.Busy);
                    }
                    if (source.GetType() != NativeVideoSourceBoundary.Cached)
                    {
                        return ColorResult<IColorFrameReader>.FromStatus(ColorStatus.Unsupported);
                    }
                    if ((bool)NativeVideoSourceBoundary.CachedDisposed.GetValue(source)!)
                    {
                        return ColorResult<IColorFrameReader>.FromStatus(ColorStatus.Stopped);
                    }

                    var observed = NativeVideoSourceBoundary.ObserveCached(source);
                    using var actual = observed.Graphics.DeviceContext.Device;
                    using var requested = session.DeviceContext.Device;
                    if (actual.NativePointer == 0 || actual.NativePointer != requested.NativePointer)
                    {
                        return ColorResult<IColorFrameReader>.FromStatus(ColorStatus.WrongDevice);
                    }

                    var publisher = AttachPublisher(observed.Source, observed.Graphics);
                    if (publisher is null)
                    {
                        return ColorResult<IColorFrameReader>.FromStatus(ColorStatus.Unsupported);
                    }

                    try
                    {
                        var id = (ulong)host.Identities.Get(source).LocalId;
                        var reader = new TypedVideoReader(session, source, observed.Source, observed.Graphics, publisher, request, id, Detach);
                        videoReaders.Add(source, reader);
                        return ColorResult<IColorFrameReader>.Ok(reader);
                    }
                    catch
                    {
                        publisher.Dispose();
                        throw;
                    }
                }
            }
            finally { exitFileRead(); }

            void Detach(TypedVideoReader reader)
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
            if (!videoReaders.TryGetValue(source, out var reader) || !tryEnterFileRead())
            {
                return null;
            }

            INativeVideoUpdateScope? update = null;
            try
            {
                update = reader.Begin(position, (ulong)Interlocked.Increment(ref nextVideoUpdate), exitFileRead);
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
        }

        internal string? GetImageReadFailure(IImageFileSource source, IGraphicsDevicesAndContext devices)
            => bitmapProvenance.GetFileRgbFailure(source, devices);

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

        public bool TryAttachImage(IImageFileSource source, IGraphicsDevicesAndContext devices,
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

            if (!bitmapProvenance.TryGetFileRgbSource(source, devices, out var bitmap, out var path, out var provider))
            {
                return false;
            }

            IColorManagedImageFileReader? attached = null;
            if (provider is not null)
            {
                PluginApiContract.RequireCompatibleAssembly(provider.GetType());
                attached = provider.AttachRgbRead(bitmap!, devices);
            }
            else if (path is not null)
            {
                attached = new StockOriginalFileReader(host, bitmapProvenance, source, devices, bitmap!, path);
            }

            if (attached is null)
            {
                return false;
            }

            reader = new AdmittedImageFileReader(tryEnterFileRead, exitFileRead, attached);
            return true;
        }

        public bool TryAttachVideo(IVideoFileSource source, out IColorManagedVideoFileReader? reader)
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

            if (backend is IColorManagedVideoFileRgbSource supported)
            {
                PluginApiContract.RequireCompatibleAssembly(supported.GetType());
                return supported.AttachRgbRead();
            }

            var pluginType = origin.Plugin.GetType();
            var adapter = ColorManagedAdapterDispatcher.Find(typeof(IColorManagedVideoFileRgbAdapter<>), pluginType);
            if (adapter is null)
            {
                return null;
            }

            var contract = typeof(IColorManagedVideoFileRgbAdapter<>).MakeGenericType(pluginType);
            var attach = contract.GetMethod(nameof(IColorManagedVideoFileRgbAdapter<IVideoFileSourcePlugin>.AttachRgbRead))!;
            try
            {
                return (IColorManagedVideoFileRgbPublisher?)attach.Invoke(adapter, [origin.Plugin, backend, graphics]);
            }
            catch (TargetInvocationException failure) when (failure.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(failure.InnerException).Throw();
                throw;
            }
        }
    }
}
