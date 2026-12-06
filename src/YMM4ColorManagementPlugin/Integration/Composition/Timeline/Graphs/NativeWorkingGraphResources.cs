using YMM4ColorManagementPlugin.Integration.Composition.Timeline.Brushes;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Acquisition;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline.Graphs
{
    // ルートの評価に必要なネイティブグラフと確定済みの入力を、各ハンドルが独立して保持する。
    // このハンドルを借りても、公開 API でフレームを扱う権限は得られない。
    internal sealed class NativeWorkingGraphResources : IDirectXFrameNativeStorage
    {
        private readonly object gate = new();
        private readonly List<ID2D1Effect> effects = [];
        private readonly List<DirectXWorkingGraphNode> nodes = [];
        private readonly List<NativeWorkingGraphResources> children = [];
        private readonly List<ID2D1Image> images = [];
        private readonly List<DirectXTransformOutputLease> inputs = [];
        private List<DirectXCompletedOriginalImage>? originals;
        private List<NativeBitmapBrushVideoFrame>? brushVideos;
        private List<FrameImageHold>? publicFrames;
        private bool closed;
        private static readonly object failureGate = new();
        private static readonly HashSet<IDisposable> failedReturns = [];
        internal static Action<ID2D1Effect>? BeforeReturnForTests;
        internal static Action<IDisposable>? BeforeIsolateForTests;
        internal NativeWorkingGraphResources Retain()
        {
            var result = new NativeWorkingGraphResources();
            try
            {
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closed, this);
                    foreach (var effect in effects)
                    {
                        result.effects.Add(effect.QueryInterface<ID2D1Effect>());
                    }

                    foreach (var node in nodes)
                    {
                        result.nodes.Add(node.Retain());
                    }

                    foreach (var child in children)
                    {
                        result.children.Add(child.Retain());
                    }

                    foreach (var image in images)
                    {
                        result.images.Add(image.QueryInterface<ID2D1Image>());
                    }

                    foreach (var input in inputs)
                    {
                        result.inputs.Add((DirectXTransformOutputLease)input.Retain());
                    }

                    if (originals is { } retained)
                    {
                        result.originals = new(retained.Count);
                        foreach (var original in retained)
                        {
                            result.originals.Add(original.Retain());
                        }
                    }
                    if (publicFrames is { } borrowed)
                    {
                        result.publicFrames = new(borrowed.Count);
                        foreach (var frame in borrowed)
                        {
                            result.publicFrames.Add(frame.Retain());
                        }
                    }
                    if (brushVideos is { } videos)
                    {
                        result.brushVideos = new(videos.Count);
                        foreach (var video in videos)
                        {
                            result.brushVideos.Add(video.Retain());
                        }
                    }
                }
                return result;
            }
            catch (Exception failure) { try { result.Dispose(); } catch (Exception cleanup) { throw new AggregateException(failure, cleanup); } throw; }
        }
        internal void Add(ID2D1Effect owned)
        {
            ArgumentNullException.ThrowIfNull(owned);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                effects.Add(owned);
            }
        }
        internal void Add(DirectXWorkingGraphNode owned)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                nodes.Add(owned);
            }
        }
        internal void Add(NativeWorkingGraphResources owned)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                children.Add(owned);
            }
        }
        internal void AddImage(ID2D1Image owned)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                images.Add(owned);
            }
        }
        internal void AddInput(DirectXTransformOutputLease owned)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                inputs.Add(owned);
            }
        }
        internal void AddOriginalImage(DirectXCompletedOriginalImage owned)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                (originals ??= []).Add(owned);
            }
        }
        internal void AddBrushVideo(NativeBitmapBrushVideoFrame owned)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                (brushVideos ??= []).Add(owned);
            }
        }
        internal void AddPublicFrame(FrameImageHold owned)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                (publicFrames ??= []).Add(owned);
            }
        }

        public void Dispose()
        {
            ID2D1Effect[] returned;
            DirectXWorkingGraphNode[] returnedNodes;
            NativeWorkingGraphResources[] returnedChildren;
            ID2D1Image[] returnedImages;
            DirectXTransformOutputLease[] returnedInputs;
            List<DirectXCompletedOriginalImage>? returnedOriginals;
            List<NativeBitmapBrushVideoFrame>? returnedBrushVideos;
            List<FrameImageHold>? returnedPublicFrames;
            lock (gate)
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                returned = effects.ToArray();
                effects.Clear();
                returnedNodes = nodes.ToArray();
                nodes.Clear();
                returnedChildren = children.ToArray();
                children.Clear();
                returnedImages = images.ToArray();
                images.Clear();
                returnedInputs = inputs.ToArray();
                inputs.Clear();
                returnedOriginals = originals;
                originals = null;
                returnedBrushVideos = brushVideos;
                brushVideos = null;
                returnedPublicFrames = publicFrames;
                publicFrames = null;
            }
            var errors = new List<Exception>();
            foreach (var effect in returned.Reverse())
            {
                try
                {
                    BeforeReturnForTests?.Invoke(effect);
                    effect.Dispose();
                }
                catch (Exception error) { lock (failureGate) { failedReturns.Add(effect); } errors.Add(error); }
            }

            foreach (var node in returnedNodes.Reverse())
            {
                try
                {
                    node.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
            }

            foreach (var child in returnedChildren.Reverse())
            {
                try
                {
                    child.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
            }

            foreach (var image in returnedImages.Reverse())
            {
                try
                {
                    image.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
            }

            foreach (var input in returnedInputs.Reverse())
            {
                try
                {
                    input.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
            }

            if (returnedOriginals is not null)
            {
                for (var index = returnedOriginals.Count - 1; index >= 0; index--)
                {
                    try
                    {
                        returnedOriginals[index].Dispose();
                    }
                    catch (Exception error) { errors.Add(error); }
                }
            }

            if (returnedBrushVideos is not null)
            {
                foreach (var video in returnedBrushVideos)
                {
                    try
                    {
                        video.Dispose();
                    }
                    catch (Exception error) { lock (failureGate) { failedReturns.Add(video); } errors.Add(error); }
                }
            }

            if (returnedPublicFrames is not null)
            {
                foreach (var frame in returnedPublicFrames)
                {
                    try
                    {
                        frame.Dispose();
                    }
                    catch (Exception error) { lock (failureGate) { failedReturns.Add(frame); } errors.Add(error); }
                }
            }

            if (errors.Count != 0)
            {
                throw new AggregateException("Working graph effects did not all return.", errors);
            }
        }
        public void Isolate()
        {
            ID2D1Effect[] returned;
            ID2D1Image[] returnedImages;
            DirectXWorkingGraphNode[] returnedNodes;
            NativeWorkingGraphResources[] returnedChildren;
            DirectXTransformOutputLease[] returnedInputs;
            List<DirectXCompletedOriginalImage>? returnedOriginals;
            List<NativeBitmapBrushVideoFrame>? returnedBrushVideos;
            List<FrameImageHold>? returnedPublicFrames;
            lock (gate)
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                returned = effects.ToArray();
                effects.Clear();
                returnedImages = images.ToArray();
                images.Clear();
                returnedNodes = nodes.ToArray();
                nodes.Clear();
                returnedChildren = children.ToArray();
                children.Clear();
                returnedInputs = inputs.ToArray();
                inputs.Clear();
                returnedOriginals = originals;
                originals = null;
                returnedBrushVideos = brushVideos;
                brushVideos = null;
                returnedPublicFrames = publicFrames;
                publicFrames = null;
            }
            var errors = new List<Exception>();
            void IsolateOne(IDisposable value, Action isolate)
            {
                try
                {
                    BeforeIsolateForTests?.Invoke(value);
                    isolate();
                }
                catch (Exception error) { lock (failureGate) { failedReturns.Add(value); } errors.Add(error); }
            }
            foreach (var effect in returned)
            {
                IsolateOne(effect, () => NativeResourceIsolation.Retain([effect]));
            }

            foreach (var image in returnedImages)
            {
                IsolateOne(image, () => NativeResourceIsolation.Retain([image]));
            }

            foreach (var node in returnedNodes)
            {
                IsolateOne(node, node.Isolate);
            }

            foreach (var child in returnedChildren)
            {
                IsolateOne(child, child.Isolate);
            }

            foreach (var input in returnedInputs)
            {
                IsolateOne(input, () => { input.Abandon(YMM4ColorManagementPlugin.PluginApi.Frames.CompletionUnknownReason.CompletionUnknown); input.Dispose(); });
            }

            if (returnedOriginals is not null)
            {
                foreach (var original in returnedOriginals)
                {
                    IsolateOne(original, original.Isolate);
                }
            }

            if (returnedBrushVideos is not null)
            {
                foreach (var video in returnedBrushVideos)
                {
                    IsolateOne(video, video.Isolate);
                }
            }

            if (returnedPublicFrames is not null)
            {
                foreach (var frame in returnedPublicFrames)
                {
                    IsolateOne(frame, frame.Isolate);
                }
            }

            if (errors.Count != 0)
            {
                throw new AggregateException("Graph dependency isolation failed; unreturned references retained", errors);
            }
        }
    }
}
