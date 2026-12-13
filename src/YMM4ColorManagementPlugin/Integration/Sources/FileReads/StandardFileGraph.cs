using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using AlphaMode = YMM4ColorManagementPlugin.PluginApi.Frames.AlphaMode;
using ColorSpace = YMM4ColorManagementPlugin.PluginApi.ColorSpace;

namespace YMM4ColorManagementPlugin.Integration.Sources.FileReads
{
    internal static class StandardFileGraph
    {
        private static readonly RgbFrameColor standard = new(ColorSpace.Rgb(
            new(RgbPrimaries.Bt709, WhitePoint.D65), TransferFunction.Srgb, LuminanceDefinition.RelativeWhite));

        internal static ColorResult<ColorImageInfo> Describe(ColorGraphicsSession session, ID2D1Image? image,
            ColorOutputInfo? publication, SourceReadRequest request)
        {
            try
            {
                if (publication is not { Kind: ColorOutputKind.Unpublished or ColorOutputKind.Empty }
                    && image is { NativePointer: not 0 })
                {
                    _ = session.DeviceContext.GetImageLocalBounds(image);
                }

                var described = DescribeImage(image, publication);
                return described.TryGet(out var info) && request.Precision == SourcePrecision.Rgba32Float
                    && info.Precision != DrawPrecision.Float32
                    ? ColorResult<ColorImageInfo>.FromStatus(ColorStatus.Unsupported) : described;
            }
            catch (SharpGenException error)
            {
                return ColorResult<ColorImageInfo>.FromStatus(ColorGraphicsSession.FromNativeError(error.HResult), error.Message);
            }
        }

        internal static ColorResult<ColorImageInfo> DescribeImage(ID2D1Image? image, ColorOutputInfo? publication)
        {
            if (publication is { Kind: ColorOutputKind.Unpublished })
            {
                return ColorResult<ColorImageInfo>.FromStatus(ColorStatus.NotUpdated);
            }

            if (publication is { Kind: ColorOutputKind.Empty } || image is not { NativePointer: not 0 })
            {
                return ColorResult<ColorImageInfo>.FromStatus(ColorStatus.NoOutput);
            }

            try
            {
                using var bitmap = image.QueryInterfaceOrNull<ID2D1Bitmap>();
                var info = publication?.ImageInfo ?? new ColorImageInfo(standard, ColorOrigin.Assumed, AlphaMode.Premultiplied, null);
                if (!Enum.IsDefined(info.Alpha) || info.Alpha == AlphaMode.Straight || !Enum.IsDefined(info.Origin)
                    || (info.Color is null) != (info.Origin == ColorOrigin.Unknown)
                    || info.Color is not (null or RgbFrameColor or IccRgbFrameColor)
                    || info.Precision is { } declared && !Enum.IsDefined(declared)
                    || info.SourceDpi is { } dpi && (!float.IsFinite(dpi.X) || !float.IsFinite(dpi.Y) || dpi.X <= 0 || dpi.Y <= 0)
                    || info.ToneOutputPeakNits is { } peak && (!double.IsFinite(peak) || peak < 0)
                    || info.ReferencePeakNits is { } reference && (!double.IsFinite(reference) || reference < 0))
                {
                    return ColorResult<ColorImageInfo>.FromStatus(ColorStatus.InvalidPixels);
                }

                if (bitmap is not null)
                {
                    using var drawable = bitmap.QueryInterfaceOrNull<ID2D1Bitmap1>();
                    var alpha = bitmap.PixelFormat.AlphaMode switch
                    {
                        Vortice.DCommon.AlphaMode.Ignore => AlphaMode.Opaque,
                        Vortice.DCommon.AlphaMode.Premultiplied => AlphaMode.Premultiplied,
                        _ => (AlphaMode?)null,
                    };
                    if (alpha is null || drawable is not null && (drawable.Options & BitmapOptions.CannotDraw) != 0
                        || publication is not null && info.Alpha != alpha)
                    {
                        return ColorResult<ColorImageInfo>.FromStatus(ColorStatus.InvalidPixels);
                    }

                    var nativePrecision = bitmap.PixelFormat.Format switch
                    {
                        Format.R32G32B32A32_Float => DrawPrecision.Float32,
                        Format.R16G16B16A16_Float => DrawPrecision.Float16,
                        _ => (DrawPrecision?)null,
                    };
                    var precision = publication is null ? nativePrecision : (nativePrecision, info.Precision) switch
                    {
                        (null, _) or (_, null) => null,
                        (DrawPrecision.Float32, DrawPrecision.Float32) => DrawPrecision.Float32,
                        _ => DrawPrecision.Float16,
                    };
                    bitmap.GetDpi(out float dpiX, out float dpiY);
                    info = info with { Alpha = alpha.Value, Precision = precision, SourceDpi = new(dpiX, dpiY) };
                }

                return ColorResult<ColorImageInfo>.Ok(info);
            }
            catch (SharpGenException error)
            {
                return ColorResult<ColorImageInfo>.FromStatus(ColorGraphicsSession.FromNativeError(error.HResult), error.Message);
            }
        }
    }

    internal sealed class StandardImageSourceOutput(ColorGraphicsSession session, Func<ID2D1Bitmap?> currentOutput,
        ID2D1Bitmap image, ColorGraphInfo info) : IColorSourceOutput
    {
        private int disposed;

        public ColorStatus UseOutput(ColorOutputAction action, ColorUpdateId? expected = null)
        {
            ArgumentNullException.ThrowIfNull(action);
            if (Volatile.Read(ref disposed) != 0)
            {
                return ColorStatus.Stopped;
            }

            var status = session.CheckAccess();
            if (status != ColorStatus.Success || session.IsDrawOpen)
            {
                return status == ColorStatus.Success ? ColorStatus.Busy : status;
            }

            if (expected is { } update && update != info.UpdateId)
            {
                return update.SourceId == info.UpdateId.SourceId ? ColorStatus.StaleUpdate : ColorStatus.WrongSource;
            }

            try
            {
                if (!ReferenceEquals(image, currentOutput()) || image.NativePointer == 0)
                {
                    return ColorStatus.StaleUpdate;
                }

                using var retained = new FrameImageHold(image.QueryInterface<ID2D1Image>(), []);
                return FileGraphBorrow.Use(session, retained, info, action, canRetainForBrush: true);
            }
            catch (ObjectDisposedException)
            {
                return ColorStatus.Stopped;
            }
            catch (SharpGenException error)
            {
                return ColorGraphicsSession.FromNativeError(error.HResult);
            }
        }

        public void Dispose() => Interlocked.Exchange(ref disposed, 1);
    }
}
