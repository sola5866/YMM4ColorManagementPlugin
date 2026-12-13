using YMM4ColorManagementPlugin.Integration.Composition.Timeline.Brushes;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineInputs;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Shape;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FileSources;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.SourceUpdates;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        internal Action<NativeStockLeafObservation>? AfterStockLeafForTests
        {
            get; set;
        }
        internal StockWicBitmapConnection WicForTests => wic;

        private IStockLeafUpdateScope? BeginLeaf(object native)
        {
            if (correspondence.Current is null)
            {
                return null;
            }

            var call = RequireCall();
            var boundary = NativeStockLeafObservation.For(native);
            if (boundary.Item.GetValue(native) is not YukkuriMovieMaker.Project.Items.IVideoItem item || !call.Scope.ContainsItem(item))
            {
                throw new InvalidOperationException("Stock leaf Update is outside its containing native root.");
            }

            var generated = NativeStockLeafObservation.BeginGeneratedUpdate(native, boundary);
            if (!call.UpdatingLeaves.Add(native))
            {
                throw new InvalidOperationException("Stock leaf native Update reentered.");
            }

            foreach (var old in call.Leaves.Values)
            {
                old.Invalidate(native);
            }

            var leaf = new LeafCall(this, call, native, boundary, generated, call.ActiveLeaf);
            call.ActiveLeaf = leaf;
            return leaf;
        }

        private void UpdateSelectedSpectrum(IShapeSource wrapper, IAudioSpectrumSource source,
            TimelineItemSourceDescription description, float[] spectrum)
        {
            var leaf = current.Value?.ActiveLeaf;
            var before = leaf?.BeginSpectrumUpdate(wrapper, source) ?? default;
            source.Update(description, spectrum);
            if (before.Provider is not null)
            {
                leaf!.CompleteSpectrumUpdate(wrapper, source, before);
            }
        }
        private void ClosingLeaf(object native)
        {
            Image.CloseNative(native);
            // 標準の先読みが、ワーカーへこの AsyncLocal を引き継ぐ場合がある。
            // 末端入力の終了通知で CPU 側の情報は無効になるが、ワーカーにルートの評価権限は渡らない。
            if (current.Value is not { } call)
            {
                return;
            }

            foreach (var leaf in call.Leaves.Values)
            {
                leaf.Invalidate(native);
            }
        }
        private sealed class LeafCall(NativeTimelineCompositionConnection owner, TimelineUpdateScope call, object native,
            NativeStockLeafObservation.Boundary boundary, NativeStockLeafObservation.GeneratedUpdate generated,
            LeafCall? previous) : IStockLeafUpdateScope
        {
            private bool closed;
            private bool spectrumInvoked;
            private NativeStockLeafObservation.SpectrumPublication? spectrum;
            private FanFileBrushColor? fanColor;

            internal void PublishFanFileColor(FanFileBrushColor color)
            {
                if (closed || boundary.ShapeImage is null || fanColor is not null)
                {
                    throw new InvalidOperationException("The fan bitmap is outside its shape update.");
                }

                fanColor = color;
            }

            internal NativeStockLeafObservation.GeneratedUpdate BeginSpectrumUpdate(IShapeSource wrapper, IAudioSpectrumSource source)
            {
                if (boundary.ShapeImage is null || !ReferenceEquals(boundary.Source.GetValue(native), wrapper))
                {
                    return default;
                }

                if (spectrumInvoked)
                {
                    throw new InvalidOperationException("Native shape invoked its spectrum source more than once.");
                }

                call.Scope.RequireCurrent();
                spectrumInvoked = true;
                return NativeStockLeafObservation.BeginGeneratedSourceUpdate(source);
            }

            internal void CompleteSpectrumUpdate(IShapeSource wrapper, IAudioSpectrumSource source, NativeStockLeafObservation.GeneratedUpdate before)
            {
                call.Scope.RequireCurrent();
                spectrum = NativeStockLeafObservation.CompleteSpectrumUpdate(wrapper, source, before);
            }

            public void Complete()
            {
                if (closed || !ReferenceEquals(owner.RequireCall(), call))
                {
                    throw new InvalidOperationException("Stock leaf completion changed native root callback.");
                }

                var fanRevision = fanColor is null ? 0 : Interlocked.Increment(ref owner.fanRgbRevision);
                var observation = NativeStockLeafObservation.Capture(native, call.Scope, generated, spectrum, fanColor?.OutputColor,
                    fanRevision, fanColor?.DrawingEncoder is not null ? EncodeFanDrawing : null);
                if (observation is not null)
                {
                    call.Leaves[observation.Output] = observation;
                    owner.AfterStockLeafForTests?.Invoke(observation);
                }
            }

            private ID2D1Image EncodeFanDrawing(ID2D1Image drawing)
            {
                var scope = call.Scope;
                var node = DirectXWorkingGraphNode.Create(scope.Identity, scope.Context, fanColor!.DrawingEncoder!, drawing);
                call.OwnGraphDependency(node);
                var encoded = node.RetainImage();
                call.OwnGraphDependency(encoded);
                return encoded;
            }
            public void Fault(Exception cause) => call.Scope.Fault(cause);
            public void Dispose()
            {
                if (closed)
                {
                    return;
                }

                if (!ReferenceEquals(call.ActiveLeaf, this))
                {
                    throw new InvalidOperationException("Stock leaf Update returned out of order.");
                }

                closed = true;
                call.ActiveLeaf = previous;
                call.UpdatingLeaves.Remove(native);
            }
        }
    }
}
