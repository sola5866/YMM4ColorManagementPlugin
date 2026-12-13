using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames
{
    /// <summary>独立した上流参照を持つ派生ネイティブグラフです。
    /// CPU と GPU の寿命は既存の出力所有者が管理し、このスコープはフレーム表を作りません。
    /// Acquire は成否にかかわらず、渡された上流参照の所有権を受け取ります。</summary>
    internal sealed class DirectXDerivedFrameInput : IDisposable
    {
        private static readonly object failureGate = new();
        private static readonly HashSet<IDisposable> failedReturns = [];
        private readonly DirectXTransformOutputLease output;
        private bool closed;
        private readonly DirectXFrameInputLease? input;
        private DirectXDerivedFrameInput(DirectXTransformOutputLease output, DirectXFrameInputLease? input)
        {
            this.output = output;
            this.input = input;
        }
        internal DirectXFrameInputLease Input => input ?? throw new InvalidOperationException("Derived graph was acquired only as an output.");
        internal Task Completion => output.CleanupCompletion;
        internal DirectXTransformOutputLease RetainOutput()
        {
            ObjectDisposedException.ThrowIf(closed, this);
            return (DirectXTransformOutputLease)output.Retain();
        }
        internal static DirectXDerivedFrameInput Acquire(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context,
            IColorFrame ownedUpstream, ColorFrameInfo frozenUpstream, ID2D1Image graph, IFrameUseFactory uses,
            DirectXCompletionMarker? producerProof, Action requireCurrent, bool acquireInput = true, FrameBounds? emptyCanonicalCanvas = null, bool allowEmptyDrawing = false, EffectExecutionStamp? processedRgbEffect = null)
            => AcquireCore(identity, context, ownedUpstream, frozenUpstream, graph, uses, producerProof, requireCurrent, acquireInput, emptyCanonicalCanvas, allowEmptyDrawing, processedRgbEffect, null);
        internal static DirectXDerivedFrameInput AcquireForUpdateGraph(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context,
            IColorFrame ownedUpstream, ColorFrameInfo frozenUpstream, ID2D1Image graph, IFrameUseFactory uses,
            IFrameUpdateReadAuthority authority, Action requireCurrent, bool acquireInput = true, FrameBounds? emptyCanonicalCanvas = null, bool allowEmptyDrawing = false, EffectExecutionStamp? processedRgbEffect = null)
            => AcquireCore(identity, context, ownedUpstream, frozenUpstream, graph, uses, null, requireCurrent, acquireInput, emptyCanonicalCanvas, allowEmptyDrawing, processedRgbEffect, authority);
        private static DirectXDerivedFrameInput AcquireCore(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context,
            IColorFrame ownedUpstream, ColorFrameInfo frozenUpstream, ID2D1Image graph, IFrameUseFactory uses,
            DirectXCompletionMarker? producerProof, Action requireCurrent, bool acquireInput, FrameBounds? emptyCanonicalCanvas, bool allowEmptyDrawing, EffectExecutionStamp? processedRgbEffect, IFrameUpdateReadAuthority? updateAuthority)
        {
            ArgumentNullException.ThrowIfNull(ownedUpstream);
            DirectXTransformOutputLease? output = null;
            DirectXFrameInputLease? input = null;
            var transferred = false;
            try
            {
                ArgumentNullException.ThrowIfNull(identity);
                ArgumentNullException.ThrowIfNull(context);
                ArgumentNullException.ThrowIfNull(frozenUpstream);
                ArgumentNullException.ThrowIfNull(graph);
                ArgumentNullException.ThrowIfNull(uses);
                ArgumentNullException.ThrowIfNull(requireCurrent);
                Check();
                if (processedRgbEffect is { } effect && (!effect.IsValid || frozenUpstream.RgbSemantics is null || frozenUpstream.PixelFormat != PixelFormat.Rgba32Float))
                {
                    throw new InvalidOperationException("Processed ordinary graph requires RGBv2 and its exact effect stamp.");
                }

                FrameBounds drawing;
                if (ownedUpstream is DirectXTransformOutputLease { HasVideoPlacementImage: true } placement
                    && placement.CanAliasCompletedGraph(context, frozenUpstream, graph))
                {
                    drawing = frozenUpstream.RasterBounds;
                }
                else
                {
                    var bounds = context.GetImageLocalBounds(graph);
                    drawing = new(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
                }

                Check();
                var emptyDrawing = allowEmptyDrawing && FrameRasterGeometry.IsEmpty(drawing);
                // 空の D2D グラフもゼロより大きいストレージを必要とするが、画素は描かない。
                if (emptyDrawing)
                {
                    drawing = frozenUpstream.DrawingBounds;
                }

                if (emptyCanonicalCanvas is { } canvas)
                {
                    if (drawing != default || !canvas.IsValid || !(frozenUpstream.Stage == FrameStage.CanonicalWorking && frozenUpstream.PixelEncoding.IsCanonical
                        || frozenUpstream.Stage == FrameStage.WorkingRgb && frozenUpstream.RgbSemantics is not null && frozenUpstream.PixelFormat == PixelFormat.Rgba32Float)
                        || frozenUpstream.SemanticBounds != canvas || frozenUpstream.DrawingBounds != canvas || frozenUpstream.LayoutBounds != canvas)
                    {
                        throw new InvalidOperationException("Explicit transparent Canonical canvas differs from its empty native graph/snapshot.");
                    }

                    drawing = canvas;
                }
                var geometry = new FrameRasterGeometry(drawing, drawing, drawing);
                ColorFrameInfo MakeHeader(ResourceStamp resource) =>
                    frozenUpstream.RgbSemantics is { } rgb ? new ColorFrameInfo(rgb, frozenUpstream.Frame, frozenUpstream.Binding, frozenUpstream.Context, resource,
                        processedRgbEffect is null ? frozenUpstream.Stage : FrameStage.ProcessedRgb, frozenUpstream.Encoding, frozenUpstream.PixelFormat, FrameStorageKind.DeferredGraph, frozenUpstream.Precision, null, frozenUpstream.IsPremultiplied,
                        false, false, drawing, drawing, drawing, geometry.RasterBounds, new(geometry.StorageWidth, geometry.StorageHeight),
                        emptyDrawing ? "native-empty-effect-input" : emptyCanonicalCanvas is not null ? "native-empty-rgb-canvas-input" : "native-derived-effect-input", frozenUpstream.Metadata, processedRgbEffect ?? frozenUpstream.Effect, frozenUpstream.PixelEncoding, color: frozenUpstream.ColorOrNull)
                        { IccColor = frozenUpstream.IccColor, PublishedColorOrigin = frozenUpstream.PublishedColorOrigin } :
                    new(frozenUpstream.Frame, frozenUpstream.Binding, frozenUpstream.Context, resource,
                        frozenUpstream.Stage, frozenUpstream.Encoding, frozenUpstream.PixelFormat,
                        FrameStorageKind.DeferredGraph, frozenUpstream.Precision, null, frozenUpstream.IsPremultiplied,
                        false, false, drawing, drawing, drawing, geometry.RasterBounds,
                        new(geometry.StorageWidth, geometry.StorageHeight), emptyDrawing ? "native-empty-effect-input" : emptyCanonicalCanvas is null ? "native-derived-effect-input" : "native-empty-canonical-canvas-input",
                        frozenUpstream.Metadata, frozenUpstream.Effect, frozenUpstream.PixelEncoding);
                output = updateAuthority is not null
                    ? DirectXTransformOutputLease.CreateForUpdateGraph(identity, context, graph, graph, MakeHeader, uses, [ownedUpstream], updateAuthority, requireCurrent)
                    : producerProof is null
                    ? emptyDrawing || emptyCanonicalCanvas is not null
                        ? throw new InvalidOperationException("An empty graph requires its own completed producer.")
                        : ((DirectXTransformOutputLease)ownedUpstream).CreateCompletedGraphAlias(identity, context, frozenUpstream, graph, MakeHeader, uses, ownedUpstream)
                    : DirectXTransformOutputLease.Create(identity, context, graph, graph, MakeHeader,
                    uses, producerProof, [ownedUpstream], null,
                    emptyCanonicalCanvas is null && !emptyDrawing ? ((DirectXTransformOutputLease)ownedUpstream).GetValidatedSurface(context, frozenUpstream, graph) : null,
                    emptyCanonicalCanvas is null && !emptyDrawing ? ((DirectXTransformOutputLease)ownedUpstream).GetValidatedGraph(context, frozenUpstream, graph) : null,
                    emptyCanonicalCanvas is null && !emptyDrawing ? ((DirectXTransformOutputLease)ownedUpstream).GetCstOwnedGraph(context, frozenUpstream, graph) : null,
                    replayStableGraph: emptyCanonicalCanvas is null && !emptyDrawing && ((DirectXTransformOutputLease)ownedUpstream).HasReplayStableGraph(context, frozenUpstream, graph, unconditionalOnly: true));
                transferred = true;
                Check();
                if (acquireInput)
                {
                    input = output.AcquireInput(context);
                }

                Check();
                var result = new DirectXDerivedFrameInput(output, input);
                output = null;
                input = null;
                return result;
            }
            catch (Exception failure)
            {
                var errors = new List<Exception> { failure };
                Return(input, errors);
                Return(output, errors);
                if (!transferred)
                {
                    Return(ownedUpstream, errors);
                }

                if (errors.Count > 1)
                {
                    throw new AggregateException("Derived graph admission and cleanup failed.", errors);
                }

                throw;
            }
            void Check()
            {
                requireCurrent();
                if (ownedUpstream is not DirectXTransformOutputLease native || !native.IsIssuedBy(identity, context) ||
                    !identity.IsCurrent(context) || frozenUpstream.Context != identity.Stamp ||
                    !FrameBorrow.Matches(frozenUpstream, ownedUpstream.Info))
                {
                    throw new InvalidOperationException("Derived graph upstream/context changed.");
                }

                requireCurrent();
                if (!identity.IsCurrent(context))
                {
                    throw new InvalidOperationException("Derived graph context closed during observation.");
                }
            }
        }
        private static void Return(IDisposable? resource, List<Exception> errors)
        {
            if (resource is null)
            {
                return;
            }

            try
            {
                resource.Dispose();
            }
            catch (Exception failure)
            {
                errors.Add(failure);
                lock (failureGate)
                {
                    failedReturns.Add(resource);
                }
            }
        }
        public void Dispose()
        {
            if (closed)
            {
                return;
            }

            closed = true;
            var errors = new List<Exception>();
            Return(input, errors);
            Return(output, errors);
            if (errors.Count != 0)
            {
                throw new AggregateException("Derived graph reference closure failed.", errors);
            }
        }
    }
}
