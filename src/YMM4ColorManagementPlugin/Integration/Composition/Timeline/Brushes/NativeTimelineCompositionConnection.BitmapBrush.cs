using YMM4ColorManagementPlugin.Integration.Composition.Timeline.Brushes;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.Brushes;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        private readonly DirectXFileBrushRenderer fileBrushRenderer = new();

        private NativeBitmapBrushVideoFrame PrepareFileBrush(IGpuRgbRead input, BrushCompositionConnection.Target target)
        {
            var call = RequireCall();
            var scope = call.Scope;
            var color = input.Color;
            var fan = target.UseFanFileColor && call.ActiveLeaf is not null;
            if (fan && input is IRetainableFileRgbRead stable &&
                color.Plan.Encoding.Id == "bt2020-d65-linear" && color.Semantics.Luminance == RgbLuminanceState.RelativeWhite)
            {
                // 線形光の不変面をネイティブの模様に渡す。補間と輪郭の被覆を同じ線形 RGB で評価する。
                return ClaimFileBrush(scope, stable.RetainBitmap(), new(Describe(color)));
            }
            if (fan && color.Semantics.Luminance == RgbLuminanceState.Absolute &&
                color.Plan.Encoding.Id is "bt2020-d65-pq" or "bt2020-d65-hlg")
            {
                var source = Describe(color);
                var linear = fileBrushRenderer.PrepareFanVideo(scope.Identity, scope.Context, input, out var encoder);
                return ClaimFileBrush(scope, linear, new(source, encoder));
            }
            var retained = fileBrushRenderer.Prepare(scope.Identity, scope.Context, input, target.Color, target.PlacementWhite);
            return ClaimFileBrush(scope, retained);

            static SourceRgbDescription Describe(ResolvedRgbColor color)
                => new(new ColorEncoding(color.Plan.Encoding, color.Plan.Parameters), color.Pixels, color.Semantics);
        }

        private NativeBitmapBrushVideoFrame? PrepareStandardFileBrush(ID2D1Bitmap input, BrushCompositionConnection.Target target)
        {
            var scope = RequireCall().Scope;
            var retained = fileBrushRenderer.PrepareStandard(scope.Identity, scope.Context, input, target.Color, target.PlacementWhite);
            return retained is null ? null : ClaimFileBrush(scope, retained);
        }

        private static NativeBitmapBrushVideoFrame ClaimFileBrush(NativeTimelineRootScopeConnection.Scope scope, IRetainedFileRgbBitmap retained,
            FanFileBrushColor? fanColor = null)
        {
            try
            {
                scope.RequireCurrent();
                return new NativeBitmapBrushVideoFrame(retained.Bitmap, retained, retained.Abandon, fanColor);
            }
            catch
            {
                retained.Dispose();
                throw;
            }
        }

        private void HoldFileBrush(NativeBitmapBrushVideoFrame owned)
        {
            var call = RequireCall();
            var fanColor = owned.FanColor;
            call.OwnBrushVideo(owned);
            if (fanColor is not null)
            {
                call.ActiveLeaf?.PublishFanFileColor(fanColor);
            }
        }

        private BrushCompositionConnection.Target? FanDrawingTarget(BrushCompositionConnection.Target? previous)
        {
            if (current.Value is not { } call)
            {
                return null;
            }

            var white = call.Scope.ColorOperation.InputPlacement.SdrWhiteNits;
            if (previous is { } known && known.PlacementWhite == white)
            {
                return known;
            }

            // 標準の扇形が描くのは合成前の sRGB。配置時に同じ基準白を使う。
            var color = generatedInputColors.Prepare(source: null, sdrPlacementWhiteNits: white).FrameColor.Resolved
                ?? throw new InvalidOperationException("Native fan drawing color was not resolved.");
            return new(color, white, UseFanFileColor: true);
        }
    }
}
