using System.Reflection;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineReads;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.SourceUpdates;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YukkuriMovieMaker.ItemEditor;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection : IColorManagedSourceReads
    {
        private static readonly Type nativeTimeline = TimelineRootUpdateConnection.ResolveTargets().Update.DeclaringType!;
        private static readonly FieldInfo? wrappedTimeline = typeof(TimelineSourceAndDevices).GetField("source",
            BindingFlags.Instance | BindingFlags.NonPublic);

        [ThreadStatic] private static SourceReadRequest? requestedSource;

        public bool TryAttach(ITimelineSource source, out IColorManagedSourceReader? reader)
        {
            ArgumentNullException.ThrowIfNull(source);
            reader = null;
            if (source.GetType() == typeof(EffectedItemSourceAndDevices) && source is EffectedItemSourceAndDevices item)
            {
                SelectedItemRead selection;
                lock (gate)
                {
                    if (closing || !installed)
                    {
                        return false;
                    }

                    selection = selectedReadSources.GetOrCreateValue(item);
                }
                lock (selection)
                {
                    if (selection.Closed || SelectedItemReadConnection.IsDisposed(item))
                    {
                        return false;
                    }

                    reader = new SourceReader(this, source, item, selection);
                    return true;
                }
            }
            var native = FindReadableNativeTimeline(source);
            if (native is null)
            {
                return false;
            }

            lock (gate)
            {
                if (closing || !installed)
                {
                    return false;
                }

                reader = new SourceReader(this, source, native, selectionParent: current.Value);
                return true;
            }
        }

        internal UpdatedTimelineSourceAccess UpdatedTimelineReads
        {
            get;
        }

        private (CompositeFrameStatus Status, object? Native) FindUpdatedTimelineSource(ITimelineSource source)
        {
            var native = FindNativeTimeline(source);
            lock (gate)
            {
                if (closing || !installed)
                {
                    return (CompositeFrameStatus.ProviderStopped, null);
                }

                if (native is not null && closedSources.TryGetValue(native, out _))
                {
                    return (CompositeFrameStatus.SourceDisposed, null);
                }
            }

            if (current.Value is not null)
            {
                return (CompositeFrameStatus.Busy, null);
            }

            if (native is null || !admission.SupportsReading(native) || !admission.HasParticipated(native))
            {
                return (CompositeFrameStatus.Unavailable, null);
            }

            return (CompositeFrameStatus.Success, native);
        }

        internal static object? FindNativeTimeline(ITimelineSource source)
            => source.GetType() == nativeTimeline ? source :
                source.GetType() == typeof(TimelineSourceAndDevices) &&
                wrappedTimeline is { IsInitOnly: true } wrapped && wrapped.FieldType == nativeTimeline ? wrapped.GetValue(source) : null;

        private object? FindReadableNativeTimeline(ITimelineSource source)
            => FindNativeTimeline(source) is { } native && admission.SupportsReading(native) ? native : null;

        internal bool TryGetStandardImageFrame(TimelineSourceAndDevices source, out CompositeFrameInfo? frame,
            out TimelineFrameBounds canvas)
        {
            frame = null;
            canvas = default;
            var native = FindNativeTimeline(source);
            if (native is null || !admission.HasParticipated(native))
            {
                return false;
            }

            var status = UpdatedTimelineReader.GetCurrent(host, host.Identities.Get(native), out frame, out _);
            if (status != CompositeFrameStatus.Success || frame is null || !TryGetCanvas(native, frame.Info.Frame, out canvas))
            {
                throw new InvalidOperationException("The selected timeline has no completed standard image: " + status);
            }

            return true;
        }

        private SourceReadRequest? GetRequestedSource(object native)
            => requestedSource is { } request && ReferenceEquals(request.Owner, this) && ReferenceEquals(request.Native, native)
                ? request : null;

        internal sealed class SourceReadRequest(NativeTimelineCompositionConnection owner, object native,
            TimeSpan position, TimelineSourceUsage usage)
        {
            internal NativeTimelineCompositionConnection Owner { get; } = owner;
            internal object Native { get; } = native;
            internal TimeSpan Position { get; } = position;
            internal TimelineSourceUsage Usage { get; } = usage;
            internal CompositeFrameInfo? Frame
            {
                get; private set;
            }
            internal ID2D1DeviceContext? Context
            {
                get; private set;
            }

            internal void Complete(CompositeFrameInfo frame, ID2D1DeviceContext context)
            {
                if (Frame is not null)
                {
                    throw new InvalidOperationException("The requested source completed more than one Update.");
                }

                Frame = frame;
                Context = context;
            }
        }

        internal ISourceReadParent? CurrentReadParent => current.Value;
        internal static bool HasIndependentRead => requestedSource is not null;

        internal void RequireSelectedRead(object native, SelectedItemRead? item)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
            }

            if (item is null && !admission.SupportsReading(native))
            {
                throw new InvalidOperationException("The selected source is no longer available.");
            }
        }

        internal SceneRgb UpdateSelectedScene(ISourceReadParent parent, ITimelineSource source, object native,
            TimeSpan time, TimelineSourceUsage usage) => UpdateSceneChild((TimelineUpdateScope)parent, source, native, time, usage, target: null);

        internal SourceReadRequest BeginIndependentRead(object native, TimeSpan time, TimelineSourceUsage usage, SelectedItemRead? item)
        {
            var request = new SourceReadRequest(this, native, time, usage);
            item?.BeginRequest();
            requestedSource = request;
            return request;
        }

        internal static void EndIndependentRead(SelectedItemRead? item)
        {
            requestedSource = null;
            item?.EndRequest();
        }

        internal DirectXCompositeRgbRead AcquireIndependentRead(object native, SelectedItemRead? item, SourceReadRequest request)
        {
            if (request.Frame is not { } frame || request.Context is not { } context)
            {
                throw new InvalidOperationException("The selected standard Update did not publish a managed RGB frame.");
            }

            return item is not null
                ? AcquireSelectedItem((EffectedItemSourceAndDevices)native, item, frame, context)
                : DirectXCompositeRgbRead.Acquire(host.Presenter, frame, context);
        }
    }
}
