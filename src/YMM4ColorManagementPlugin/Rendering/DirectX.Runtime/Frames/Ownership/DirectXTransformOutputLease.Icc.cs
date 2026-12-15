using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Icc;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership
{
    internal sealed partial class DirectXTransformOutputLease
    {
        internal DirectXTransformOutputLease DecodeIcc(ID2D1DeviceContext context, EffectColorDescription target,
            bool toSrgb, Action requireCurrent)
        {
            var header = Info;
            var source = header.IccColor ?? throw new InvalidOperationException("icc-frame-profile-missing");
            var identity = RequireProducerIdentity(context, header);
            requireCurrent();

            // 変換ノードは今回の上流画像を保持します。GPU への提出は後続の読み手が管理します。
            var upstream = Retain();
            IccDecodeGraph? graph = null;
            try
            {
                graph = DirectXIccGraph.CreateIccDecodeGraph(context, aggregate.Payload.Image, source.Profile, toSrgb, identity);
                return CreateCore(identity, context, graph.Image, aggregate.Payload.Layout, resource =>
                    new ColorFrameInfo(target.RgbSemantics!, header.Frame, header.Binding, header.Context, resource,
                        FrameStage.ProcessedRgb, target.Pixels, PixelFormat.Rgba32Float, FrameStorageKind.DeferredGraph,
                        DrawPrecision.Float32, null, true, false, false, header.SemanticBounds, header.DrawingBounds,
                        header.LayoutBounds, header.RasterBounds, header.Storage, "native-icc-boundary",
                        header.Metadata, header.Effect, target.Encoding, target.FrozenColor),
                    aggregate.UseFactory, [upstream], graph, null, null,
                    replayStableGraph: HasReplayStableGraph(context, header, aggregate.Payload.Image, unconditionalOnly: true),
                    scopeCurrent: aggregate.ScopeCurrent);
            }
            catch
            {
                try
                {
                    graph?.Dispose();
                }
                finally
                {
                    upstream.Dispose();
                }
                throw;
            }
        }
    }
}

