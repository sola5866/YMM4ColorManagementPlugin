using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using System.Runtime.CompilerServices;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        private readonly Func<object, bool> requestUpdate;
        private readonly ConditionalWeakTable<object, ICompositeFrameRootRegistration> readers = new();
        private sealed record NativeCanvas(FrameStamp Frame, TimelineFrameBounds Bounds, bool QueueOrderedGraph);
        private readonly ConditionalWeakTable<object, NativeCanvas> canvases = new();

        internal Action<object>? AfterReaderRegistrationForTests
        {
            get; set;
        }

        private void RegisterReaderRoot(object native, FrameExecutionToken token, TimelineFrameBounds canvas, bool queueOrderedGraph)
        {
            lock (gate)
            {
                if (closing || closedSources.TryGetValue(native, out _))
                {
                    return;
                }

                canvases.Remove(native);
                canvases.Add(native, new(token.Frame, canvas, queueOrderedGraph));
                if (token.Frame.Domain != ExecutionDomain.Preview)
                {
                    return; // 書き出しでは対象のキャンバスだけが必要。プレビューのリーダーや Pump は登録しない。
                }

                if (readers.TryGetValue(native, out _))
                {
                    return;
                }

                var weak = new WeakReference<object>(native);
                var status = host.CompositeFrames!.TryRegisterRoot(token.Frame.Source, () => weak.TryGetTarget(out var exact) && requestUpdate(exact), out var registration);
                if (status != CompositeFrameStatus.Success)
                {
                    throw new InvalidOperationException("Completed native root reader registration failed: " + status);
                }

                try
                {
                    AfterReaderRegistrationForTests?.Invoke(native);
                    if (closing || closedSources.TryGetValue(native, out _))
                    {
                        registration!.Dispose();
                        return;
                    }
                    readers.Add(native, registration!);
                }
                catch (Exception error) { try { registration!.Dispose(); } catch (Exception cleanup) { throw new AggregateException(error, cleanup); } throw; }
            }
        }
        private ICompositeFrameRootRegistration? FindCpuReadbackRoot(object native, HostObjectId root, out ExecutionContextStamp context)
        {
            context = default;
            lock (gate)
            {
                if (closing)
                {
                    return null;
                }
            }

            if (!readers.TryGetValue(native, out var reader))
            {
                return null;
            }

            var status = host.CompositeFrames!.TryGetCurrentFrame(root, out var info);
            if (status != CompositeFrameStatus.Success)
            {
                return null;
            }

            context = info!.Info.Context;
            return reader;
        }

        internal bool TryGetCanvas(object native, FrameStamp frame, out TimelineFrameBounds bounds)
        {
            lock (gate)
            {
                if (!closing && canvases.TryGetValue(native, out var value) && value.Frame == frame)
                {
                    bounds = value.Bounds;
                    return true;
                }
                bounds = default;
                return false;
            }
        }
        private bool HasQueueOrderedGraph(object native, FrameStamp frame)
        {
            lock (gate)
            {
                return canvases.TryGetValue(native, out var value) && value.Frame == frame && value.QueueOrderedGraph;
            }
        }
    }
}
