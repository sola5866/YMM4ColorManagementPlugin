using System.Numerics;
using SharpGen.Runtime;
using Vortice;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using AlphaMode = YMM4ColorManagementPlugin.PluginApi.Frames.AlphaMode;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    internal sealed partial class ColorGraphicsSession
    {
        public ColorResult<FrameBounds> GetDrawingBounds(scoped ColorGraphView frame)
        {
            var access = CheckAccess();
            if (access != ColorStatus.Success)
            {
                return ColorResult<FrameBounds>.FromStatus(access);
            }

            try
            {
                if (frame.Image is not { NativePointer: not 0 } image)
                {
                    return ColorResult<FrameBounds>.FromStatus(ColorStatus.NoOutput);
                }
                var bounds = ReadDrawingBounds(DeviceContext, image);
                return ColorResult<FrameBounds>.Ok(frame.SurfaceBounds ?? bounds);
            }
            catch (SharpGenException error)
            {
                return SurfaceFailure<FrameBounds>(error);
            }
        }

        public ColorStatus UseGraph(ColorSurface surface, ColorOutputAction action)
        {
            ArgumentNullException.ThrowIfNull(surface);
            ArgumentNullException.ThrowIfNull(action);
            var retained = RetainSurface(surface);
            if (!retained.TryGet(out var storage))
            {
                return retained.Status;
            }

            using (storage)
            {
                PositionedColorSurface graph;
                try
                {
                    graph = new(DeviceContext, (ID2D1Bitmap1)storage.Image, surface.Description);
                }
                catch (Exception error) when (IsSurfaceFailure(error))
                {
                    return SurfaceFailure<ColorSurface>(error).Status;
                }

                using (graph)
                {
                    var info = surface.Info.ImageInfo;
                    if (surface.Description.Alpha == AlphaMode.Straight)
                    {
                        info = info with { Alpha = AlphaMode.Premultiplied };
                    }
                    return action(new(graph.Image, surface.Info with { ImageInfo = info }, () => storage.Retain().Isolate(),
                        surface.Description.DrawingBounds, drawSession: this));
                }
            }
        }

        public ColorResult<ColorSurface> Materialize(scoped ColorGraphView source, ColorSurfaceOptions options,
            ColorTransformPlan? plan = null, ColorConversionConditions conditions = default)
            => MaterializeGraph(source, new(options), plan, conditions);

        public ColorResult<ColorSurface> Materialize(ColorSurface source, ColorSurfaceOptions options,
            ColorTransformPlan? plan = null, ColorConversionConditions conditions = default)
            => MaterializeSurface(source, new(options), plan, conditions);

        public ColorResult<ColorManagedBitmap> RenderBitmap(scoped ColorGraphView source, ColorBitmapOptions options,
            ColorTransformPlan? plan = null, ColorConversionConditions conditions = default)
            => ReadBitmap(MaterializeGraph(source, options, plan, conditions));

        public ColorResult<ColorManagedBitmap> RenderBitmap(ColorSurface source, ColorBitmapOptions options,
            ColorTransformPlan? plan = null, ColorConversionConditions conditions = default)
            => ReadBitmap(MaterializeSurface(source, options, plan, conditions));

        private ColorResult<ColorSurface> MaterializeGraph(scoped ColorGraphView source, ColorBitmapOptions request,
            ColorTransformPlan? plan, ColorConversionConditions conditions)
        {
            ValidateSurfaceOptions(request);
            var access = CheckAccess();
            if (access != ColorStatus.Success || IsDrawOpen)
            {
                return ColorResult<ColorSurface>.FromStatus(access == ColorStatus.Success ? ColorStatus.Busy : access);
            }
            if (source.Image is not { NativePointer: not 0 } image)
            {
                return ColorResult<ColorSurface>.FromStatus(ColorStatus.NoOutput);
            }
            if (source.Info.ImageInfo.Alpha == AlphaMode.Straight)
            {
                return ColorResult<ColorSurface>.FromStatus(ColorStatus.Unsupported);
            }

            try
            {
                using var device = DeviceContext.Device;
                using var render = device.CreateDeviceContext();
                var bounds = ReadDrawingBounds(render, image);
                var geometry = DescribeSurface(render, source.SurfaceBounds ?? bounds, request);
                if (!geometry.TryGet(out var description))
                {
                    return ColorResult<ColorSurface>.FromStatus(geometry.Status, geometry.Detail);
                }

                if (plan is null)
                {
                    return RasterizeGraph(render, image, source.Info, description, request.Background, source.OnUnprovenSubmission);
                }

                var created = Transforms.CreateGraphTransform();
                if (!created.TryGet(out var transform))
                {
                    return ColorResult<ColorSurface>.FromStatus(created.Status, created.Detail);
                }
                var onUnprovenSubmission = source.OnUnprovenSubmission;
                using (transform)
                {
                    var info = source.Info;
                    var updated = transform.Update(image, in info, plan, conditions);
                    return updated.TryGet(out var outputInfo)
                        ? RasterizeGraph(render, transform.Output, info with { ImageInfo = outputInfo }, description, request.Background, IsolateTransform)
                        : ColorResult<ColorSurface>.FromStatus(updated.Status, updated.Detail);

                    void IsolateTransform()
                    {
                        try { ((DirectXColorTransformNode)transform).Isolate(); }
                        finally { onUnprovenSubmission?.Invoke(); }
                    }
                }
            }
            catch (Exception error) when (IsSurfaceFailure(error))
            {
                return SurfaceFailure<ColorSurface>(error);
            }
        }

        private ColorResult<ColorSurface> MaterializeSurface(ColorSurface source, ColorBitmapOptions request,
            ColorTransformPlan? plan, ColorConversionConditions conditions)
        {
            ArgumentNullException.ThrowIfNull(source);
            ValidateSurfaceOptions(request);
            if (IsDrawOpen)
            {
                return ColorResult<ColorSurface>.FromStatus(ColorStatus.Busy);
            }

            try
            {
                var retained = RetainSurface(source);
                if (!retained.TryGet(out var storage))
                {
                    return ColorResult<ColorSurface>.FromStatus(retained.Status, retained.Detail);
                }

                using (storage)
                using (var device = DeviceContext.Device)
                using (var render = device.CreateDeviceContext())
                {
                    var geometry = DescribeSurface(render, source.Description.DrawingBounds, request);
                    if (!geometry.TryGet(out var description))
                    {
                        return ColorResult<ColorSurface>.FromStatus(geometry.Status, geometry.Detail);
                    }

                    var bitmap = (ID2D1Bitmap1)storage.Image;
                    if (plan is null && request.Background == BitmapBackground.Transparent && description == source.Description)
                    {
                        return OwnSurface(PublicColorSurfaceRaster.Copy(render, bitmap, description), description, source.Info);
                    }
                    if (source.Description.Alpha == AlphaMode.Straight)
                    {
                        return RasterizeStraight(render, bitmap, source, description, request.Background, plan, conditions);
                    }

                    using var graph = new PositionedColorSurface(DeviceContext, bitmap, source.Description);
                    return MaterializeGraph(new(graph.Image, source.Info, () => storage.Retain().Isolate(), source.Description.DrawingBounds),
                        request, plan, conditions);
                }
            }
            catch (Exception error) when (IsSurfaceFailure(error))
            {
                return SurfaceFailure<ColorSurface>(error);
            }
        }

        private ColorResult<ColorSurface> RasterizeGraph(ID2D1DeviceContext render, ID2D1Image image,
            ColorGraphInfo info, ColorSurfaceDescription description, BitmapBackground background, Action? onUnprovenSubmission)
        {
            if (description.Alpha != AlphaMode.Straight && (background == BitmapBackground.StandardBlack ||
                description.Alpha == AlphaMode.Premultiplied || info.ImageInfo.Alpha == AlphaMode.Opaque))
            {
                return OwnSurface(PublicColorSurfaceRaster.Draw(render, image, description, background, onUnprovenSubmission), description, info);
            }

            // 透明なグラフの描画結果をストレート形式に格納するときは、被覆率から RGB を分離する。
            var capture = description with { Format = PixelFormat.Rgba32Float, Alpha = AlphaMode.Premultiplied };
            using var storage = PublicColorSurfaceRaster.Draw(render, image, capture, BitmapBackground.Transparent, onUnprovenSubmission);
            var pixels = PublicColorSurfaceRaster.ReadRgba(render, (ID2D1Bitmap1)storage.Image, capture, capture);
            return OwnSurface(PublicColorSurfaceRaster.UploadRgba(render, pixels, capture.Alpha, description, background),
                description, info);
        }

        private ColorResult<ColorSurface> RasterizeStraight(ID2D1DeviceContext render, ID2D1Bitmap1 bitmap, ColorSurface source,
            ColorSurfaceDescription description, BitmapBackground background, ColorTransformPlan? plan,
            ColorConversionConditions conditions)
        {
            var info = source.Info;
            var pixels = PublicColorSurfaceRaster.ReadRgba(render, bitmap, source.Description, description);
            if (plan is not null)
            {
                // ICC と数値変換の両方に、不透明な RGB として渡してゼロ被覆率の値も変換する。
                // 変換前の被覆率は色の演算から独立して保持する。
                var captured = description with { Format = PixelFormat.Rgba32Float, Alpha = AlphaMode.Opaque };
                using var opaque = PublicColorSurfaceRaster.UploadRgba(render, pixels, AlphaMode.Straight, captured, BitmapBackground.Transparent);
                using var graph = new PositionedColorSurface(DeviceContext, (ID2D1Bitmap1)opaque.Image, captured);
                var opaqueInfo = info with { ImageInfo = info.ImageInfo with { Alpha = AlphaMode.Opaque, SourceDpi = captured.Dpi } };
                var converted = MaterializeGraph(new(graph.Image, opaqueInfo, () => opaque.Retain().Isolate(), captured.DrawingBounds),
                    new(new(captured.Format, captured.Alpha, captured.DrawingBounds, captured.Dpi)), plan, conditions);
                if (!converted.TryGet(out var surface))
                {
                    return converted;
                }
                using (surface)
                {
                    var mapped = PublicColorSurfaceRaster.ReadRgba(render, surface.Bitmap, surface.Description, captured);
                    for (int i = 0; i < pixels.Length; i += 4)
                    {
                        mapped[i + 3] = pixels[i + 3];
                    }
                    pixels = mapped;
                    info = surface.Info;
                }
            }

            return OwnSurface(PublicColorSurfaceRaster.UploadRgba(render, pixels, AlphaMode.Straight, description, background),
                description, info);
        }

        private ColorResult<ColorManagedBitmap> ReadBitmap(ColorResult<ColorSurface> materialized)
        {
            if (!materialized.TryGet(out var surface))
            {
                return ColorResult<ColorManagedBitmap>.FromStatus(materialized.Status, materialized.Detail);
            }

            using (surface)
            {
                try
                {
                    using var device = DeviceContext.Device;
                    using var render = device.CreateDeviceContext();
                    var bytes = PublicColorSurfaceRaster.Read(render, surface.Bitmap, out int stride);
                    return ColorResult<ColorManagedBitmap>.Ok(new(bytes, stride, surface.Description, surface.Info));
                }
                catch (Exception error) when (IsSurfaceFailure(error))
                {
                    return SurfaceFailure<ColorManagedBitmap>(error);
                }
            }
        }

        private ColorResult<IColorSurfaceStorage> RetainSurface(ColorSurface surface)
        {
            var access = CheckAccess();
            if (access != ColorStatus.Success)
            {
                return ColorResult<IColorSurfaceStorage>.FromStatus(access);
            }

            try
            {
                using var graphics = DeviceContext.Device;
                using var d2d = graphics.QueryInterface<ID2D1Device2>();
                using var dxgi = d2d.DxgiDevice;
                using var device = dxgi.QueryInterface<ID3D11Device>();
                if (device.DeviceRemovedReason.Failure)
                {
                    return ColorResult<IColorSurfaceStorage>.FromStatus(ColorStatus.DeviceLost);
                }
                return surface.Retain(GetOrCreateIdentity(), DeviceContext);
            }
            catch (SharpGenException error)
            {
                return SurfaceFailure<IColorSurfaceStorage>(error);
            }
        }

        private ColorResult<ColorSurface> OwnSurface(FrameImageHold storage, ColorSurfaceDescription description,
            ColorGraphInfo info)
        {
            try
            {
                var precision = description.Format switch
                {
                    PixelFormat.Rgba32Float => info.ImageInfo.Precision,
                    PixelFormat.Rgba16Float => DrawPrecision.Float16,
                    _ => (DrawPrecision?)null,
                };
                var storedInfo = info.ImageInfo with { Alpha = description.Alpha, SourceDpi = description.Dpi, Precision = precision };
                return ColorResult<ColorSurface>.Ok(new(GetOrCreateIdentity(), storage, description, info with { ImageInfo = storedInfo }));
            }
            catch
            {
                storage.Dispose();
                throw;
            }
        }

        private static FrameBounds ReadDrawingBounds(ID2D1DeviceContext render, ID2D1Image image)
            => FrameRasterGeometry.ReadImageBounds(render, image, image).Drawing;

        private static ColorResult<ColorSurfaceDescription> DescribeSurface(ID2D1DeviceContext render, FrameBounds bounds,
            ColorBitmapOptions request)
        {
            var options = request.Surface;
            bounds = options.Bounds ?? bounds;
            if (FrameRasterGeometry.IsEmpty(bounds))
            {
                return ColorResult<ColorSurfaceDescription>.FromStatus(ColorStatus.NoOutput);
            }
            if (!bounds.IsValid)
            {
                return ColorResult<ColorSurfaceDescription>.FromStatus(ColorStatus.InvalidPixels);
            }

            var dpi = options.Dpi ?? new ColorDpi(96, 96);
            double width = Math.Ceiling(((double)bounds.Right - bounds.Left) * dpi.X / 96);
            double height = Math.Ceiling(((double)bounds.Bottom - bounds.Top) * dpi.Y / 96);
            int maximum = render.MaximumBitmapSize;
            if (width > maximum || height > maximum)
            {
                return ColorResult<ColorSurfaceDescription>.FromStatus(ColorStatus.ResourceLimit);
            }
            var alpha = request.Background == BitmapBackground.StandardBlack ? AlphaMode.Opaque : options.Alpha;
            return ColorResult<ColorSurfaceDescription>.Ok(new(options.Format, alpha, (int)width, (int)height, dpi, bounds));
        }

        private static void ValidateSurfaceOptions(ColorBitmapOptions request)
        {
            var options = request.Surface;
            if (!Enum.IsDefined(options.Format) || !Enum.IsDefined(options.Alpha) || !Enum.IsDefined(request.Background) ||
                options.Bounds is { IsValid: false } || options.Dpi is { } dpi &&
                (!float.IsFinite(dpi.X) || dpi.X <= 0 || !float.IsFinite(dpi.Y) || dpi.Y <= 0))
            {
                throw new ArgumentOutOfRangeException(nameof(request));
            }
        }

        private static bool IsSurfaceFailure(Exception error) => error is
            SharpGenException or OverflowException or OutOfMemoryException or TimeoutException or NotSupportedException or
            PublicColorSurfaceRaster.SubmissionException;

        private static ColorResult<T> SurfaceFailure<T>(Exception error) => ColorResult<T>.FromStatus(error switch
        {
            SharpGenException native => FromNativeError(native.HResult),
            TimeoutException => ColorStatus.TimedOut,
            NotSupportedException => ColorStatus.Unsupported,
            PublicColorSurfaceRaster.SubmissionException => ColorStatus.Failed,
            _ => ColorStatus.ResourceLimit,
        }, error.Message);

        private sealed class PositionedColorSurface : IDisposable
        {
            private readonly Premultiply? premultiply;

            internal PositionedColorSurface(ID2D1DeviceContext context, ID2D1Bitmap1 bitmap, ColorSurfaceDescription description)
            {
                var bitmapBounds = ReadDrawingBounds(context, bitmap);
                var bounds = description.DrawingBounds;
                ID2D1Image? current = null;
                try
                {
                    if (description.Alpha == AlphaMode.Straight)
                    {
                        premultiply = new(context);
                        premultiply.SetValue((int)Property.Precision, BufferPrecision.PerChannel32Float);
                        premultiply.SetInput(0, bitmap, true);
                        current = premultiply.Output;
                    }
                    if (bitmapBounds != bounds)
                    {
                        Image = RecordPlacement(context, current ?? bitmap, description);
                    }
                    else
                    {
                        Image = current ?? bitmap.QueryInterface<ID2D1Image>();
                        current = null;
                    }
                }
                catch
                {
                    premultiply?.Dispose();
                    throw;
                }
                finally
                {
                    current?.Dispose();
                }
            }

            public ID2D1Image Image { get; }

            private static ID2D1CommandList RecordPlacement(ID2D1DeviceContext context, ID2D1Image image,
                ColorSurfaceDescription description)
            {
                using var device = context.Device;
                using var record = device.CreateDeviceContext();
                record.SetDpi(description.Dpi.X, description.Dpi.Y);
                var command = record.CreateCommandList();
                try
                {
                    var bounds = description.DrawingBounds;
                    var surfaceArea = new RawRectF(0, 0, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top);
                    // DIP の原点と範囲を記録し、描画先でサンプリングする時点まで画素を丸めない。
                    record.Target = command;
                    record.BeginDraw();
                    try
                    {
                        record.DrawImage(image, new Vector2(bounds.Left, bounds.Top), surfaceArea,
                            InterpolationMode.NearestNeighbor, CompositeMode.SourceOver);
                    }
                    finally
                    {
                        try { record.EndDraw().CheckError(); }
                        finally { record.Target = null; }
                    }
                    command.Close().CheckError();
                    return command;
                }
                catch
                {
                    command.Dispose();
                    throw;
                }
            }

            public void Dispose()
            {
                Image.Dispose();
                premultiply?.Dispose();
            }
        }
    }
}
