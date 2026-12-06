using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FileSources;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline;
using YMM4ColorManagementPlugin.Integration.Sources;
using YMM4ColorManagementPlugin.Integration.Sources.FileInputs;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Acquisition;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.Integration.Sources.FileReads
{
    internal sealed class FileVideoReader(Func<bool> tryEnter, Action exit, IVideoFileSource selected,
        IVideoFileSource source, IGraphicsDevicesAndContext devices, IColorManagedVideoFileRgbPublisher publisher)
        : IColorManagedVideoFileReader
    {
        private readonly object readGate = new();
        private bool closed, updating;

        public IGpuRgbRead? UpdateAndAcquire(TimeSpan sourceTime)
        {
            if (!tryEnter())
            {
                throw new ObjectDisposedException(nameof(NativeTimelineCompositionConnection));
            }

            try
            {
                lock (readGate)
                {
                    return UpdateCurrent(sourceTime);
                }
            }
            finally { exit(); }
        }

        private IGpuRgbRead? UpdateCurrent(TimeSpan sourceTime)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (updating)
            {
                throw new InvalidOperationException("A file video read is already updating.");
            }

            RequireCurrent();
            updating = true;
            IGpuRgbRead? result = null;
            try
            {
                using (var request = publisher.BeginUpdate(sourceTime))
                {
                    selected.Update(sourceTime);
                    RequireCurrent();
                    result = request.Acquire();
                }
                var acquired = result;
                result = null;
                return acquired;
            }
            finally
            {
                updating = false;
                result?.Dispose();
            }
        }

        private void RequireCurrent()
        {
            var observed = NativeVideoSourceBoundary.ObserveCached(selected);
            if (!ReferenceEquals(observed.Source, source) || !ReferenceEquals(observed.Graphics, devices))
            {
                throw new InvalidOperationException("The cached video source changed after the reader was attached.");
            }
        }

        public void Dispose()
        {
            lock (readGate)
            {
                if (closed)
                {
                    return;
                }

                if (updating)
                {
                    throw new InvalidOperationException("The file video reader is still updating.");
                }

                closed = true;
                publisher.Dispose();
            }
        }
    }
}
