using System.IO;
using SharpGen.Runtime;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FileSources;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.Integration.Sources.FileReads
{
    internal sealed class ManagedVideoSourceOutput(ColorGraphicsSession session, IVideoFileSource selected,
        IVideoFileSource backend, IGraphicsDevicesAndContext graphics, IColorManagedVideoFileRgbPublisher publisher,
        SourceReadRequest request, ulong sourceId, Action<ManagedVideoSourceOutput> detach) : IColorSourceOutput
    {
        private readonly object gate = new();
        private readonly IColorManagedVideoFileRgbPublisher sourcePublisher = publisher;
        private ColorUpdateId? update;
        private ColorResult<RetainedFileGraph> latest = ColorResult<RetainedFileGraph>.FromStatus(ColorStatus.NotUpdated);
        private bool disposed, updating, evaluating;

        public ColorStatus UseOutput(ColorOutputAction action, ColorUpdateId? expected = null)
        {
            ArgumentNullException.ThrowIfNull(action);
            var status = session.CheckAccess();
            if (status != ColorStatus.Success || session.IsDrawOpen)
            {
                return status == ColorStatus.Success ? ColorStatus.Busy : status;
            }

            lock (gate)
            {
                if (disposed)
                {
                    return ColorStatus.Stopped;
                }
                if (evaluating || updating)
                {
                    return ColorStatus.Busy;
                }
                if (expected is { } id && id.SourceId != sourceId)
                {
                    return ColorStatus.WrongSource;
                }
                if (update is { } current && expected is { } match && match != current)
                {
                    return ColorStatus.StaleUpdate;
                }
                if (!latest.TryGet(out var frame))
                {
                    return latest.Status;
                }

                evaluating = true;
                try { return frame.Use(session, action); }
                finally { evaluating = false; }
            }
        }

        internal INativeVideoUpdateScope? Begin(TimeSpan position, ulong revision, Action exitRead)
        {
            lock (gate)
            {
                if (evaluating)
                {
                    throw new InvalidOperationException("Video Update is unavailable while its graph is borrowed.");
                }

                if (disposed || updating)
                {
                    return null;
                }

                Replace(ColorResult<RetainedFileGraph>.FromStatus(ColorStatus.Busy));
                update = new ColorUpdateId(sourceId, revision);
                var status = session.CheckAccess();
                if (status != ColorStatus.Success)
                {
                    Replace(ColorResult<RetainedFileGraph>.FromStatus(status));
                    return null;
                }
                try
                {
                    RequireSource();
                    var observation = sourcePublisher.BeginColorUpdate(position);
                    if (observation is null)
                    {
                        Replace(ColorResult<RetainedFileGraph>.FromStatus(ColorStatus.Unsupported));
                        return null;
                    }

                    updating = true;
                    return new UpdateObservation(this, observation, exitRead);
                }
                catch (Exception error) when (Classify(error) is { } failed)
                {
                    Replace(ColorResult<RetainedFileGraph>.FromStatus(failed, error.Message));
                    return null;
                }
            }
        }

        private void RequireSource()
        {
            var observed = NativeVideoSourceBoundary.ObserveCached(selected);
            if (!ReferenceEquals(observed.Source, backend) || !ReferenceEquals(observed.Graphics, graphics))
            {
                throw new InvalidOperationException("The selected video resource changed.");
            }
        }

        private void Capture(IColorManagedVideoFileRgbUpdate observation)
        {
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }
                try
                {
                    RequireSource();
                    using var read = observation.Acquire();
                    Replace(read is null
                        ? ColorResult<RetainedFileGraph>.FromStatus(ColorStatus.NoOutput)
                        : RetainedFileGraph.TryRetain(session, read, request, update!.Value));
                }
                catch (Exception error) when (Classify(error) is { } failed)
                {
                    Replace(ColorResult<RetainedFileGraph>.FromStatus(failed, error.Message));
                }
            }
        }

        private static ColorStatus? Classify(Exception error) => error switch
        {
            SharpGenException native => ColorGraphicsSession.FromNativeError(native.HResult),
            NotSupportedException or InvalidDataException => ColorStatus.Unsupported,
            ObjectDisposedException => ColorStatus.Stopped,
            InvalidOperationException => ColorStatus.Failed,
            OperationCanceledException => ColorStatus.Cancelled,
            TimeoutException => ColorStatus.TimedOut,
            _ => null,
        };

        private void Replace(ColorResult<RetainedFileGraph> next)
        {
            var before = latest;
            latest = next;
            if (before.TryGet(out var previous))
            {
                previous.Dispose();
            }
        }

        public void Dispose()
        {
            try
            {
                lock (gate)
                {
                    if (disposed)
                    {
                        return;
                    }
                    disposed = true;
                    try { Replace(ColorResult<RetainedFileGraph>.FromStatus(ColorStatus.Stopped)); }
                    finally
                    {
                        if (!updating)
                        {
                            sourcePublisher.Dispose();
                        }
                    }
                }
            }
            finally { detach(this); }
        }

        private sealed class UpdateObservation(ManagedVideoSourceOutput reader, IColorManagedVideoFileRgbUpdate native,
            Action exitRead) : INativeVideoUpdateScope
        {
            public void Complete() => reader.Capture(native);

            public void Fault(Exception error)
            {
                lock (reader.gate)
                {
                    if (!reader.disposed)
                    {
                        reader.Replace(ColorResult<RetainedFileGraph>.FromStatus(Classify(error) ?? ColorStatus.Failed, error.Message));
                    }
                }
            }

            public void Dispose()
            {
                try { native.Dispose(); }
                finally
                {
                    try
                    {
                        lock (reader.gate)
                        {
                            reader.updating = false;
                            if (reader.disposed)
                            {
                                reader.sourcePublisher.Dispose();
                            }
                        }
                    }
                    finally { exitRead(); }
                }
            }
        }
    }
}
