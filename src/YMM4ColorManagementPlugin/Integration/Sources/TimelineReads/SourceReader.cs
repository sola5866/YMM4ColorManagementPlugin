using SceneRgb = YMM4ColorManagementPlugin.Integration.Composition.Timeline.NativeTimelineCompositionConnection.SceneRgb;
using System.Reflection;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YukkuriMovieMaker.ItemEditor;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Integration.Sources.TimelineReads
{
    internal sealed class SourceReader(NativeTimelineCompositionConnection owner, ITimelineSource source, object native,
        SelectedItemRead? item = null, ISourceReadParent? selectionParent = null)
        : IColorManagedSourceReader
    {
        private readonly int attachingThread = Environment.CurrentManagedThreadId;
        private readonly object stateGate = new();
        private SourceReadLease? held;
        private readonly HostObjectId? selectionRoot = selectionParent?.Root;
        private HostObjectId? sceneParent = selectionParent is { CanReadScene: true }
            ? selectionParent.Source : null;
        private bool updating;
        private bool independentUpdate;
        private bool closed;

        public IGpuRgbRead UpdateAndAcquire(TimeSpan time, TimelineSourceUsage usage)
        {
            var parent = owner.CurrentReadParent;
            lock (stateGate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (updating || held is { IsOpen: true })
                {
                    throw new InvalidOperationException("The selected source already has an active read or native update.");
                }

                if (parent is null)
                {
                    RequireAttachingThread();
                    if (NativeTimelineCompositionConnection.HasIndependentRead)
                    {
                        throw new InvalidOperationException("An independent source read is already active.");
                    }
                }
                else if (item is not null || !parent.CanReadScene
                    || selectionRoot is { } root && root != parent.Root
                    || sceneParent is { } knownParent && knownParent != parent.Source)
                {
                    throw new InvalidOperationException("This reader does not belong to the current Scene parent.");
                }

                updating = true;
                independentUpdate = parent is null;
            }

            try
            {
                owner.RequireSelectedRead(native, item);

                SourceReadLease read;
                if (parent is null)
                {
                    read = new(ReadIndependent(time, usage));
                }
                else
                {
                    var scene = owner.UpdateSelectedScene(parent, source, native, time, usage);
                    read = new(parent, scene);
                }
                lock (stateGate)
                {
                    if (!closed)
                    {
                        if (parent is not null)
                        {
                            sceneParent = parent.Source;
                        }

                        return held = read;
                    }
                }
                read.Dispose();
                throw new ObjectDisposedException(nameof(SourceReader));
            }
            finally
            {
                lock (stateGate)
                {
                    independentUpdate = false;
                    updating = false;
                }
            }
        }

        private DirectXCompositeRgbRead ReadIndependent(TimeSpan time, TimelineSourceUsage usage)
        {
            var request = owner.BeginIndependentRead(native, time, usage, item);
            try
            {
                source.Update(time, usage);
                lock (stateGate)
                {
                    ObjectDisposedException.ThrowIf(closed, this);
                }

                return owner.AcquireIndependentRead(native, item, request);
            }
            finally
            {
                NativeTimelineCompositionConnection.EndIndependentRead(item);
            }
        }

        public void Dispose()
        {
            SourceReadLease? previous;
            lock (stateGate)
            {
                if (closed)
                {
                    return;
                }

                if (updating && (!independentUpdate || attachingThread != Environment.CurrentManagedThreadId))
                {
                    throw new InvalidOperationException("The selected source is still updating.");
                }

                previous = held is { IsOpen: true } active ? active : null;
                previous?.RequireThread();
                closed = true;
                held = null;
            }
            previous?.Dispose();
        }

        private void RequireAttachingThread()
        {
            if (attachingThread != Environment.CurrentManagedThreadId)
            {
                throw new InvalidOperationException("Independent source reads belong to the attaching thread.");
            }
        }
    }
}
