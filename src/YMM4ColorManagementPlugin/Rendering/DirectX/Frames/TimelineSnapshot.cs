using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using Vortice.DXGI;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;
using ColorSpace = YMM4ColorManagementPlugin.PluginApi.ColorSpace;
using AlphaMode = YMM4ColorManagementPlugin.PluginApi.Frames.AlphaMode;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    internal static class TimelineSnapshot
    {
        internal static FrameLease Capture(ColorGraphicsSession session, IUpdatedTimelineRgbRead source,
            ColorSpace? color, ColorUpdateId update)
        {
            var bounds = source.Info.DrawingBounds;
            var geometry = new FrameRasterGeometry(bounds, bounds);
            using var device = session.DeviceContext.Device;
            using var render = device.CreateDeviceContext();
            render.SetDpi(96, 96);
            const Format format = Format.R32G32B32A32_Float;
            var size = new SizeI(geometry.StorageWidth, geometry.StorageHeight);
            var bytes = DirectXResourceMemory.BitmapBytes(render, size.Width, size.Height, format);
            var allocation = DirectXResourceMemory.Reserve(DirectXResourceMemory.For(render), bytes, 0, "public-timeline");
            FrameImageHold? target = null;
            FrameLease? result = null;
            bool began = false, completed = false;
            try
            {
                var bitmap = render.CreateBitmap(size, new BitmapProperties1(
                    new(format, Vortice.DCommon.AlphaMode.Premultiplied), 96, 96, BitmapOptions.Target));
                target = new(bitmap, [], allocation);
                var claim = allocation;
                allocation = null;
                claim?.Commit();

                render.Target = bitmap;
                var offset = new Vector2(geometry.RasterBounds.Left, geometry.RasterBounds.Top);
                render.Transform = Matrix3x2.CreateTranslation(-offset);
                render.BeginDraw();
                began = true;
                try
                {
                    render.Clear(new Color4());
                    render.DrawImage(source.Image, InterpolationMode.NearestNeighbor, CompositeMode.SourceCopy);
                }
                finally
                {
                    try { render.EndDraw().CheckError(); }
                    finally { render.Target = null; }
                }

                // 既存の借用にコピー終了を通知してから、次の標準 Update から独立した面を公開する。
                source.Dispose();
                completed = true;
                bool shifted = offset != Vector2.Zero;
                using var translation = shifted ? new AffineTransform2D(render) : null;
                if (translation is not null)
                {
                    translation.TransformMatrix = Matrix3x2.CreateTranslation(offset);
                    translation.InterPolationMode = AffineTransform2DInterpolationMode.NearestNeighbor;
                    translation.SetInput(0, bitmap, true);
                }

                var positioned = translation?.Output ?? bitmap.QueryInterface<ID2D1Image>();
                var description = new PixelImageDescription(PixelFormat.Rgba32Float, AlphaMode.Premultiplied,
                    geometry.RasterBounds, shifted ? ImageTransport.DeferredGraph : ImageTransport.MaterializedSurface,
                    DrawPrecision.Float32, shifted ? null : PixelFormat.Rgba32Float, 96, 96);
                result = new FrameLease(session, new(positioned, [target]), description,
                    color, color is null ? ColorOrigin.Unknown : ColorOrigin.Known, update, null);
                target = null;
                return result;
            }
            finally
            {
                if (began && !completed)
                {
                    target?.Isolate();
                    (source as IUpdatedTimelineRgbDrawRead)?.AbortDraw();
                }
                else
                {
                    target?.Dispose();
                }
                allocation?.Dispose();
            }
        }
    }
}
