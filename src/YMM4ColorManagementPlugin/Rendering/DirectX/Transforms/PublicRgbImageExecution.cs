using System.Numerics;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using ColorSpace = YMM4ColorManagementPlugin.PluginApi.ColorSpace;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>現在の描画セッションで RGB 画像を変換します。</summary>
    public interface IColorTransforms
    {
        ColorResult<FrameLease> ConvertToColorSpace(FrameLease input, ColorSpace target,
            ColorConversionConditions conditions = default);

        ColorResult<FrameLease> ConvertToColorSpace(FrameLease input, ColorConversionPlan plan,
            ColorConversionConditions conditions = default);

        ColorResult<ColorManagedBitmap> ConvertToBitmap(FrameLease input, BitmapConversionPlan plan,
            ColorConversionConditions conditions = default);

        ColorResult<FrameLease> ConvertPrimaries(FrameLease input, RgbGamut targetGamut);

        ColorResult<FrameLease> ApplyToneMapping(FrameLease input, ColorSpace target, ToneMapping tone,
            ColorConversionConditions conditions = default);

        ColorResult<FrameLease> ApplyGamutMapping(FrameLease input, ColorSpace target, GamutMapping gamut,
            ColorConversionConditions conditions = default);
    }

    public interface IFrameColorTransforms : IColorTransforms
    {
        ColorResult<FrameLease> ConvertToColorSpace(FrameLease input, FrameColorConversionPlan plan,
            ColorConversionConditions conditions = default);
    }

    internal sealed partial class PublicRgbImageExecution(ColorGraphicsSession session, ID2D1DeviceContext context) : IFrameColorTransforms
    {
        public ColorResult<FrameLease> ConvertToColorSpace(FrameLease input, ColorSpace target,
            ColorConversionConditions conditions = default)
            => ConvertToColorSpace(input, ColorConversionPlan.ForImage(target), conditions);

        public ColorResult<FrameLease> ConvertToColorSpace(FrameLease input, ColorConversionPlan plan,
            ColorConversionConditions conditions = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(plan);
            var status = session.CheckTransformAccess();
            if (status != ColorStatus.Success)
            {
                return ColorResult<FrameLease>.FromStatus(status);
            }

            var acquired = input.TryRetain(session);
            if (!acquired.TryGet(out var hold))
            {
                return ColorResult<FrameLease>.FromStatus(acquired.Status);
            }

            using (hold)
            {
                var frame = input.Frame;
                var description = frame.Pixels.Description;
                if (plan is { PixelFormat: PixelFormat.Bgra8Unorm, AlphaMode: AlphaMode.Straight })
                {
                    return ColorResult<FrameLease>.FromStatus(ColorStatus.Unsupported);
                }

                var bounds = description.DrawingBounds;
                if (FrameRasterGeometry.IsEmpty(bounds))
                {
                    return ColorResult<FrameLease>.FromStatus(ColorStatus.NoOutput);
                }

                var prepared = RgbConversionPreparation.TryCreate(frame.ColorSpace, plan, conditions);
                if (!prepared.TryGet(out var preparation))
                {
                    return ColorResult<FrameLease>.FromStatus(prepared.Status, prepared.Detail);
                }

                return Execute(hold.Image, description, frame.UpdateId, plan, preparation);
            }
        }

        public ColorResult<FrameLease> ConvertPrimaries(FrameLease input, RgbGamut targetGamut)
        {
            ArgumentNullException.ThrowIfNull(input);
            var status = session.CheckTransformAccess();
            if (status != ColorStatus.Success)
            {
                return ColorResult<FrameLease>.FromStatus(status);
            }

            var frame = input.Frame;
            if (frame.ColorSpace is not { } source)
            {
                return ColorResult<FrameLease>.FromStatus(ColorStatus.UnknownColor);
            }
            if (source.Transfer != TransferFunction.Linear || frame.Pixels.Description is not
                { PixelFormat: PixelFormat.Rgba32Float, AlphaMode: AlphaMode.Straight })
            {
                return ColorResult<FrameLease>.FromStatus(ColorStatus.Unsupported);
            }

            var target = ColorSpace.Rgb(targetGamut, TransferFunction.Linear, source.Luminance);
            return ConvertToColorSpace(input, ColorConversionPlan.ForImage(target, alphaMode: AlphaMode.Straight));
        }

        public ColorResult<FrameLease> ApplyToneMapping(FrameLease input, ColorSpace target, ToneMapping tone,
            ColorConversionConditions conditions = default)
            => ConvertToLinear(input, target, new(tone, GamutMapping.None), conditions);

        public ColorResult<ColorManagedBitmap> ConvertToBitmap(FrameLease input, BitmapConversionPlan plan,
            ColorConversionConditions conditions = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(plan);
            var status = session.CheckTransformAccess();
            if (status != ColorStatus.Success)
            {
                return ColorResult<ColorManagedBitmap>.FromStatus(status);
            }

            if (session.IsDrawOpen)
            {
                return ColorResult<ColorManagedBitmap>.FromStatus(ColorStatus.Busy);
            }

            var final = plan.Conversion;
            var numeric = ColorConversionPlan.ForImage(final.Target, final.Mapping, final.InterpretInputAs,
                alphaMode: final.AlphaMode == AlphaMode.Premultiplied ? AlphaMode.Premultiplied : AlphaMode.Straight);
            var converted = ConvertToColorSpace(input, numeric, conditions);
            if (!converted.TryGet(out var lease))
            {
                return ColorResult<ColorManagedBitmap>.FromStatus(converted.Status, converted.Detail);
            }

            using (lease)
            {
                try
                {
                    return ColorResult<ColorManagedBitmap>.Ok(PublicBitmapReadback.Copy(context, lease, final));
                }
                catch (SharpGenException error)
                {
                    return ColorResult<ColorManagedBitmap>.FromStatus(ColorGraphicsSession.FromNativeError(error.HResult), error.Message);
                }
                catch (Exception error) when (error is OverflowException or OutOfMemoryException)
                {
                    return ColorResult<ColorManagedBitmap>.FromStatus(ColorStatus.ResourceLimit, error.Message);
                }
            }
        }

        public ColorResult<FrameLease> ApplyGamutMapping(FrameLease input, ColorSpace target, GamutMapping gamut,
            ColorConversionConditions conditions = default)
            => ConvertToLinear(input, target, new(ToneMapping.None, gamut), conditions);

        private ColorResult<FrameLease> ConvertToLinear(FrameLease input, ColorSpace target, ColorMapping mapping,
            ColorConversionConditions conditions)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(target);
            var status = session.CheckTransformAccess();
            if (status != ColorStatus.Success)
            {
                return ColorResult<FrameLease>.FromStatus(status);
            }

            var frame = input.Frame;
            var referenceWhite = target.Luminance.ReferenceWhiteNits ?? conditions.SdrWhiteNits ??
                frame.ColorSpace?.Luminance.ReferenceWhiteNits;
            var luminance = referenceWhite is { } white ? LuminanceDefinition.Absolute(white, 100) : LuminanceDefinition.RelativeWhite;
            var linear = ColorSpace.Rgb(target.Gamut, TransferFunction.Linear, luminance);
            if (mapping.Gamut.Kind != GamutMappingKind.None && conditions.GamutPeakNits is null && frame.ToneOutputPeakNits is { } peak)
            {
                conditions = new(conditions.SdrWhiteNits, peak);
            }

            return ConvertToColorSpace(input, ColorConversionPlan.ForImage(linear, mapping), conditions);
        }

        private ColorResult<FrameLease> Execute(ID2D1Image image, PixelImageDescription input, ColorUpdateId? updateId,
            ColorConversionPlan plan, RgbConversionPreparation preparation)
        {
            ColorEncodingCandidate? candidate = null;
            FrameImageHold? materialized = null;
            ID2D1Image? output = null;
            FrameLease? lease = null;
            bool succeeded = false;
            try
            {
                var bounds = input.DrawingBounds;
                bool straightInput = input.AlphaMode == AlphaMode.Straight;
                bool nonDefaultDpi = input.DpiX != 96 || input.DpiY != 96;
                var drawing = straightInput ? bounds : FrameRasterGeometry.ReadImageBounds(context, image, image).Drawing;
                if (FrameRasterGeometry.IsEmpty(drawing))
                {
                    return ColorResult<FrameLease>.FromStatus(ColorStatus.NoOutput);
                }

                bool needsRawSource = straightInput || nonDefaultDpi && input.Transport == ImageTransport.MaterializedSurface;
                using var bitmap = needsRawSource ? image.QueryInterfaceOrNull<ID2D1Bitmap1>() : null;
                if (needsRawSource && bitmap is null)
                {
                    return ColorResult<FrameLease>.FromStatus(ColorStatus.Unsupported);
                }

                var identity = session.GetOrCreateIdentity();
                using (var d2d = context.Device)
                {
                    using var render = d2d.CreateDeviceContext();
                    render.SetDpi(96, 96);
                    var dpiScale = new Vector2(input.DpiX / 96, input.DpiY / 96);
                    using var scale = nonDefaultDpi && bitmap is null
                        ? TransformImage(render, image, Matrix3x2.CreateScale(dpiScale)) : null;
                    using var scaledImage = scale?.Output;
                    // 確定済み面はテクセルを直接読み、遅延グラフは指定 DPI のグリッドに描画する。
                    var raster = scaledImage is not null ? FrameRasterGeometry.ReadImageBounds(render, scaledImage, scaledImage).Drawing :
                        nonDefaultDpi && bitmap is not null ? RasterOfSurface(bounds, dpiScale, bitmap) : drawing;
                    var geometry = new FrameRasterGeometry(bounds, raster);
                    using var device2 = d2d.QueryInterface<ID2D1Device2>();
                    using var dxgi = device2.DxgiDevice;
                    using var device = dxgi.QueryInterface<ID3D11Device1>();
                    using var immediate = device.ImmediateContext;
                    using var queue = immediate.QueryInterface<ID3D11DeviceContext1>();
                    var program = Transforms.PublicRgbConversionProgram.Create(preparation, plan, input.AlphaMode);
                    bool half = plan.PixelFormat == PixelFormat.Rgba16Float;
                    using var resources = ColorEncodingResources.Create(device, identity.Stamp.DeviceGeneration, program,
                        ColorEncodingDirection.Encode, numericPolicy: NumericPixelPolicy.StandardCompatible,
                        numericStorage: half ? ColorEncodingNumericStorage.Rgb32To16 : ColorEncodingNumericStorage.Rgb32,
                        immutableOwner: identity);
                    candidate = ColorEncodingCandidate.Create(device, render, geometry.StorageWidth, geometry.StorageHeight,
                        pixelFormat: half ? PixelFormat.Rgba16Float : PixelFormat.Rgba32Float, opaque: plan.AlphaMode == AlphaMode.Opaque,
                        dpiX: input.DpiX, dpiY: input.DpiY);

                    bool straightOutput = plan.AlphaMode == AlphaMode.Straight;
                    bool directlyPositioned = straightOutput || nonDefaultDpi;
                    using var capture = needsRawSource && directlyPositioned ? null : ColorEncodingInputCapture.Create(device, render, geometry);
                    capture?.BindContextsForReuse(render, queue);
                    if (bitmap is not null)
                    {
                        if (bitmap.PixelSize.Width != geometry.StorageWidth ||
                            bitmap.PixelSize.Height != geometry.StorageHeight)
                        {
                            return ColorResult<FrameLease>.FromStatus(ColorStatus.Unsupported);
                        }
                        using var rawSurface = bitmap.Surface;
                        using var texture = rawSurface.QueryInterface<ID3D11Texture2D>();
                        using var view = device.CreateShaderResourceView(texture);
                        candidate.Execute(queue, resources, view);
                        capture?.PreparePositionOnly(render, queue);
                    }
                    else
                    {
                        capture!.Capture(render, queue, scaledImage ?? image);
                        candidate.Execute(queue, resources, capture, capture.SubmissionEpoch, CancellationToken.None);
                    }

                    materialized = new(candidate.Image.QueryInterface<ID2D1Image>(), [], candidate);
                    candidate = null;
                    if (plan.PixelFormat == PixelFormat.Bgra8Unorm)
                    {
                        using var intermediate = materialized;
                        materialized = null;
                        materialized = PublicBgraSurface.Pack(render, device, intermediate, plan.AlphaMode, input.DpiX, input.DpiY);
                    }

                    using var surfaceBitmap = materialized.Image.QueryInterface<ID2D1Bitmap1>();
                    if (!directlyPositioned)
                    {
                        capture!.PositionOutput(render, queue, surfaceBitmap);
                    }
                    var rasterOrigin = new Vector2(geometry.RasterBounds.Left, geometry.RasterBounds.Top);
                    using var offset = nonDefaultDpi && !straightOutput && rasterOrigin != Vector2.Zero
                        ? TransformImage(render, surfaceBitmap, Matrix3x2.CreateTranslation(rasterOrigin / dpiScale)) : null;
                    using var offsetImage = offset?.Output;
                    var positioned = offsetImage ?? (directlyPositioned ? surfaceBitmap : capture!.PositionedImage);
                    var actual = straightOutput ? bounds : FrameRasterGeometry.ReadImageBounds(render, positioned, positioned).Drawing;
                    bool surface = positioned.NativePointer == surfaceBitmap.NativePointer;
                    var description = new PixelImageDescription(plan.PixelFormat, plan.AlphaMode, actual,
                        surface ? ImageTransport.MaterializedSurface : ImageTransport.DeferredGraph, DrawPrecision.Float32,
                        surface ? plan.PixelFormat : null, input.DpiX, input.DpiY);
                    var status = session.CheckTransformAccess();
                    if (status != ColorStatus.Success)
                    {
                        return ColorResult<FrameLease>.FromStatus(status);
                    }

                    output = positioned.QueryInterface<ID2D1Image>();
                    var hold = new FrameImageHold(output, [materialized]);
                    lease = new FrameLease(session, hold, description, plan.Target, ColorOrigin.Known, updateId,
                        preparation.ToneOutputPeakNits);
                    output = null;
                    materialized = null;
                }

                succeeded = true;
                return ColorResult<FrameLease>.Ok(lease);
            }
            catch (SharpGenException error)
            {
                return ColorResult<FrameLease>.FromStatus(ColorGraphicsSession.FromNativeError(error.HResult), error.Message);
            }
            catch (TimeoutException error)
            {
                return ColorResult<FrameLease>.FromStatus(ColorStatus.TimedOut, error.Message);
            }
            catch (NotSupportedException error)
            {
                return ColorResult<FrameLease>.FromStatus(ColorStatus.Unsupported, error.Message);
            }
            catch (ArgumentOutOfRangeException error)
            {
                return ColorResult<FrameLease>.FromStatus(ColorStatus.Unsupported, error.Message);
            }
            finally
            {
                if (!succeeded)
                {
                    lease?.Dispose();
                }

                output?.Dispose();
                materialized?.Dispose();
                candidate?.Dispose();
            }
        }

        private static AffineTransform2D TransformImage(ID2D1DeviceContext render, ID2D1Image image, Matrix3x2 matrix)
        {
            var effect = new AffineTransform2D(render);
            try
            {
                effect.InterPolationMode = AffineTransform2DInterpolationMode.NearestNeighbor;
                effect.TransformMatrix = matrix;
                effect.SetInput(0, image, true);
                return effect;
            }
            catch
            {
                effect.Dispose();
                throw;
            }
        }

        private static FrameBounds RasterOfSurface(FrameBounds bounds, Vector2 dpiScale, ID2D1Bitmap1 bitmap)
        {
            float left = MathF.Floor(bounds.Left * dpiScale.X);
            float top = MathF.Floor(bounds.Top * dpiScale.Y);
            return new(left, top, left + bitmap.PixelSize.Width, top + bitmap.PixelSize.Height);
        }
    }
}
