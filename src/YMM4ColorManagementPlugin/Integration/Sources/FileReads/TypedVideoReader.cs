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
    internal sealed class TypedVideoReader(ColorGraphicsSession session, IVideoFileSource selected,
        IVideoFileSource backend, IGraphicsDevicesAndContext graphics, IColorManagedVideoFileRgbPublisher publisher,
        SourceReadRequest request, ulong sourceId, Action<TypedVideoReader> detach) : IColorFrameReader
    {
        private readonly object gate = new();
        private readonly IColorManagedVideoFileRgbPublisher sourcePublisher = publisher;
        private ColorUpdateId? update;
        private ColorResult<FrameLease> latest = ColorResult<FrameLease>.FromStatus(ColorStatus.NotUpdated);
        private bool disposed, updating;

        public ColorResult<FrameLease> TryAcquireUpdated(ColorUpdateId? expected = null)
        {
            var status = session.CheckAccess();
            if (status != ColorStatus.Success)
            {
                return ColorResult<FrameLease>.FromStatus(status);
            }

            lock (gate)
            {
                if (disposed)
                {
                    return ColorResult<FrameLease>.FromStatus(ColorStatus.Stopped);
                }
                if (expected is { } id && id.SourceId != sourceId)
                {
                    return ColorResult<FrameLease>.FromStatus(ColorStatus.WrongSource);
                }
                if (update is null)
                {
                    return latest;
                }
                if (expected is { } match && match != update)
                {
                    return ColorResult<FrameLease>.FromStatus(ColorStatus.StaleUpdate);
                }
                return latest.TryGet(out var frame) ? ColorResult<FrameLease>.Ok(frame.Share()) : latest;
            }
        }

        internal INativeVideoUpdateScope? Begin(TimeSpan position, ulong revision, Action exitRead)
        {
            lock (gate)
            {
                if (disposed || updating)
                {
                    return null;
                }

                Replace(ColorResult<FrameLease>.FromStatus(ColorStatus.Busy));
                update = new ColorUpdateId(sourceId, revision);
                var status = session.CheckAccess();
                if (status != ColorStatus.Success)
                {
                    Replace(ColorResult<FrameLease>.FromStatus(status));
                    return null;
                }
                try
                {
                    RequireSource();
                    var observation = sourcePublisher.BeginColorUpdate(position);
                    if (observation is null)
                    {
                        Replace(ColorResult<FrameLease>.FromStatus(ColorStatus.Unsupported));
                        return null;
                    }

                    updating = true;
                    return new UpdateObservation(this, observation, exitRead);
                }
                catch (Exception error) when (Classify(error) is { } failed)
                {
                    Replace(ColorResult<FrameLease>.FromStatus(failed, error.Message));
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
                    Replace(SourceBitmapFrame.TryRetain(session, read, request, update!.Value));
                }
                catch (Exception error) when (Classify(error) is { } failed)
                {
                    Replace(ColorResult<FrameLease>.FromStatus(failed, error.Message));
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

        private void Replace(ColorResult<FrameLease> next)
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
                    try { Replace(ColorResult<FrameLease>.FromStatus(ColorStatus.Stopped)); }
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

        private sealed class UpdateObservation(TypedVideoReader reader, IColorManagedVideoFileRgbUpdate native,
            Action exitRead) : INativeVideoUpdateScope
        {
            public void Complete() => reader.Capture(native);

            public void Fault(Exception error)
            {
                lock (reader.gate)
                {
                    if (!reader.disposed)
                    {
                        reader.Replace(ColorResult<FrameLease>.FromStatus(Classify(error) ?? ColorStatus.Failed, error.Message));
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
