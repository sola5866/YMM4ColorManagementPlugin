using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi;
namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11
{
    // 実行資源を持たない画素座標のジオメトリ。ラスタライズ先の割り当ては、意味やレイアウト上の範囲を変えない。
    internal sealed class FrameRasterGeometry
    {
        private const int MaximumDimension = 16384;

        internal static (FrameBounds Drawing, FrameBounds Layout) ReadImageBounds(
            ID2D1DeviceContext context, ID2D1Image drawing, ID2D1Image layout, Action? afterQueryForTests = null)
        {
            var drawingPointer = drawing.NativePointer;
            var drawingBounds = Read(drawing);
            // 別々の COM ラッパーでも、同じ有効なネイティブ画像の範囲は共有できる。
            var layoutBounds = drawingPointer != 0 && drawingPointer == layout.NativePointer ? drawingBounds : Read(layout);
            return (drawingBounds, layoutBounds);

            FrameBounds Read(ID2D1Image image)
            {
                var bounds = context.GetImageLocalBounds(image);
                afterQueryForTests?.Invoke();
                return new(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
            }
        }

        internal static bool ExceedsMaximumSize(FrameBounds bounds) =>
            bounds.IsValid && !IsEmpty(bounds) &&
            ((double)MathF.Ceiling(bounds.Right) - MathF.Floor(bounds.Left) > MaximumDimension ||
             (double)MathF.Ceiling(bounds.Bottom) - MathF.Floor(bounds.Top) > MaximumDimension);

        internal static bool IsEmpty(FrameBounds bounds) => bounds == new FrameBounds(float.PositiveInfinity, float.PositiveInfinity, float.MaxValue, float.MaxValue)
            || float.IsFinite(bounds.Left) && float.IsFinite(bounds.Top) && float.IsFinite(bounds.Right) && float.IsFinite(bounds.Bottom)
            && (bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top);
        public FrameRasterGeometry(FrameBounds semanticBounds, FrameBounds drawingBounds)
            : this(semanticBounds, drawingBounds, layoutBounds: null) { }

        public FrameRasterGeometry(FrameBounds semanticBounds, FrameBounds drawingBounds,
            FrameBounds layoutBounds)
            : this(semanticBounds, drawingBounds, (FrameBounds?)layoutBounds) { }

        private FrameRasterGeometry(FrameBounds semanticBounds, FrameBounds drawingBounds,
            FrameBounds? layoutBounds)
        {
            Validate(semanticBounds, nameof(semanticBounds));
            Validate(drawingBounds, nameof(drawingBounds));
            if (layoutBounds is { } layout)
            {
                Validate(layout, nameof(layoutBounds));
            }

            SemanticBounds = semanticBounds;
            DrawingBounds = drawingBounds;
            LayoutBounds = layoutBounds ?? drawingBounds;
            RasterBounds = new(MathF.Floor(drawingBounds.Left), MathF.Floor(drawingBounds.Top),
                MathF.Ceiling(drawingBounds.Right), MathF.Ceiling(drawingBounds.Bottom));
            var width = (double)RasterBounds.Right - RasterBounds.Left;
            var height = (double)RasterBounds.Bottom - RasterBounds.Top;
            if (width <= 0 || height <= 0 || width > MaximumDimension || height > MaximumDimension)
            {
                throw new ArgumentOutOfRangeException(nameof(drawingBounds), "color-encoding-raster-size-unsupported");
            }

            StorageWidth = (int)width;
            StorageHeight = (int)height;
        }
        public FrameBounds SemanticBounds
        {
            get;
        }
        public FrameBounds DrawingBounds
        {
            get;
        }
        public FrameBounds LayoutBounds
        {
            get;
        }
        public FrameBounds RasterBounds
        {
            get;
        }
        public int StorageWidth
        {
            get;
        }
        public int StorageHeight
        {
            get;
        }
        private static void Validate(FrameBounds bounds, string name)
        {
            if (!float.IsFinite(bounds.Left) || !float.IsFinite(bounds.Top) || !float.IsFinite(bounds.Right)
                || !float.IsFinite(bounds.Bottom) || bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top)
            {
                throw new ArgumentOutOfRangeException(name, "color-encoding-geometry-invalid");
            }
        }
    }

}
