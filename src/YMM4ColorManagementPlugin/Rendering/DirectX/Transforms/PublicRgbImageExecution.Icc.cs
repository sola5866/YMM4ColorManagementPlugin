using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using AlphaMode = YMM4ColorManagementPlugin.PluginApi.Frames.AlphaMode;
using PixelFormat = YMM4ColorManagementPlugin.PluginApi.Frames.PixelFormat;
using ColorSpace = YMM4ColorManagementPlugin.PluginApi.ColorSpace;
using NativeColorSpace = Vortice.Direct2D1.ColorSpace;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    internal sealed partial class PublicRgbImageExecution
    {
        private static readonly RgbGamut bt2020 = new(RgbPrimaries.Bt2020, WhitePoint.D65);
        private static readonly ColorSpace copyEncoding = LinearBt2020(LuminanceDefinition.RelativeWhite);

        internal static ColorSpace LinearBt2020(LuminanceDefinition white)
            => ColorSpace.Rgb(bt2020, TransferFunction.Linear, white);

        public ColorResult<FrameLease> ConvertToColorSpace(FrameLease input, FrameColorConversionPlan plan,
            ColorConversionConditions conditions = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(plan);
            var status = session.CheckTransformAccess();
            if (status != ColorStatus.Success)
            {
                return ColorResult<FrameLease>.FromStatus(status);
            }

            var retained = input.TryRetain(session);
            if (!retained.TryGet(out var sourceHold))
            {
                return ColorResult<FrameLease>.FromStatus(retained.Status);
            }

            using (sourceHold)
            {
                var frame = input.Frame;
                if (frame.Color is not IccRgbFrameColor && plan.Target is RgbFrameColor targetRgb)
                {
                    return ConvertToColorSpace(input, ColorConversionPlan.ForImage(targetRgb.ColorSpace, plan.Mapping,
                        pixelFormat: plan.PixelFormat, alphaMode: plan.AlphaMode), conditions);
                }

                if (frame.Color is null)
                {
                    return ColorResult<FrameLease>.FromStatus(ColorStatus.UnknownColor);
                }

                if (FrameRasterGeometry.IsEmpty(frame.Pixels.Description.DrawingBounds))
                {
                    return ColorResult<FrameLease>.FromStatus(ColorStatus.NoOutput);
                }

                if (frame.Color == plan.Target && plan.Mapping == ColorMapping.None
                    && frame.Pixels.Description.PixelFormat == plan.PixelFormat && frame.Pixels.Description.AlphaMode == plan.AlphaMode)
                {
                    return ColorResult<FrameLease>.Ok(input.Share());
                }

                return ConvertWithIcc(input, plan, conditions);
            }
        }

        private ColorResult<FrameLease> ConvertWithIcc(FrameLease input, FrameColorConversionPlan plan, ColorConversionConditions conditions)
        {
            FrameLease? decoded = null;
            FrameLease? drawable = null;
            try
            {
                if (input.Frame.Color is IccRgbFrameColor source)
                {
                    if (!source.Profile.CanDecode)
                    {
                        return Unsupported("icc-device-to-pcs-missing");
                    }

                    if (input.Frame.Pixels.Description.AlphaMode == AlphaMode.Straight)
                    {
                        using var values = input.WithColor(copyEncoding, ColorOrigin.Known);
                        var premultiplied = ConvertToColorSpace(values, ColorConversionPlan.ForImage(copyEncoding), conditions);
                        if (!premultiplied.TryGet(out drawable))
                        {
                            return premultiplied;
                        }
                    }

                    var decodedResult = DecodeIcc(drawable ?? input, source);
                    if (!decodedResult.TryGet(out decoded))
                    {
                        return decodedResult;
                    }
                }

                if (plan.Target is RgbFrameColor rgb)
                {
                    return ConvertToColorSpace(decoded!, ColorConversionPlan.ForImage(rgb.ColorSpace, plan.Mapping,
                        pixelFormat: plan.PixelFormat, alphaMode: plan.AlphaMode), conditions);
                }

                var target = (IccRgbFrameColor)plan.Target;
                if (!target.Profile.CanEncode)
                {
                    return Unsupported("icc-pcs-to-device-missing");
                }

                var linear = LinearBt2020(target.Luminance);
                var prepared = ConvertToColorSpace(decoded ?? input, ColorConversionPlan.ForImage(linear, plan.Mapping), conditions);
                if (!prepared.TryGet(out var mapped))
                {
                    return prepared;
                }

                using (mapped)
                {
                    var identity = session.GetOrCreateIdentity();
                    using var sourceContext = identity.BorrowIccContext(context, profile: null);
                    using var targetContext = identity.BorrowIccContext(context, target.Profile);
                    var result = CreateIccFrame(mapped, sourceContext, targetContext, target);
                    if (!result.TryGet(out var encoded))
                    {
                        return result;
                    }

                    // 数値変換の恒等処理で、ICC 符号値のまま画素形式とアルファだけを変えます。
                    using (encoded)
                    using (var values = encoded.WithColor(copyEncoding, ColorOrigin.Known))
                    {
                        var copy = ConvertToColorSpace(values, ColorConversionPlan.ForImage(copyEncoding,
                            pixelFormat: plan.PixelFormat, alphaMode: plan.AlphaMode), conditions);
                        if (!copy.TryGet(out var surface))
                        {
                            return copy.Status == ColorStatus.Failed
                                ? Unsupported(copy.Detail ?? "icc-encode-execution-failed") : copy;
                        }

                        using (surface)
                        {
                            return ColorResult<FrameLease>.Ok(surface.ShareWithFrameColor(target, ColorOrigin.Known, mapped.Frame.ToneOutputPeakNits));
                        }
                    }
                }
            }
            catch (SharpGenException error)
            {
                return NativeFailure(error);
            }
            finally
            {
                decoded?.Dispose();
                drawable?.Dispose();
            }
        }

        private ColorResult<FrameLease> DecodeIcc(FrameLease input, IccRgbFrameColor source)
        {
            var identity = session.GetOrCreateIdentity();
            using var sourceContext = identity.BorrowIccContext(context, source.Profile);
            using var targetContext = identity.BorrowIccContext(context, profile: null);
            return CreateIccFrame(input, sourceContext, targetContext, new RgbFrameColor(LinearBt2020(source.Luminance)));
        }

        internal static ID2D1Image CreateIccDecodeGraph(ID2D1DeviceContext context, ID2D1Image input, IccRgbProfile profile,
            bool toSrgb, DirectXFrameIdentityOwner? identity = null)
        {
            if (!profile.CanDecode)
            {
                throw new NotSupportedException("icc-device-to-pcs-missing");
            }

            using var source = identity?.BorrowIccContext(context, profile)
                ?? context.CreateColorContext(NativeColorSpace.Custom, profile.BytesForColorContext);
            using var target = identity?.BorrowIccContext(context, profile: null, srgb: toSrgb)
                ?? (toSrgb ? context.CreateColorContext(NativeColorSpace.Srgb, []) : CreateLinearContext(context));
            return CreateIccGraph(context, input, source, target, clamp: toSrgb);
        }

        private ColorResult<FrameLease> CreateIccFrame(FrameLease source, ID2D1ColorContext sourceContext,
            ID2D1ColorContext targetContext, FrameColor target)
        {
            var frame = source.Frame;
            if (frame.Pixels.Description.AlphaMode == AlphaMode.Straight)
            {
                return Unsupported("icc-direct2d-requires-drawable-alpha");
            }

            var acquired = source.TryRetain(session);
            if (!acquired.TryGet(out var dependency))
            {
                return ColorResult<FrameLease>.FromStatus(acquired.Status);
            }

            try
            {
                using var graph = CreateIccGraph(context, dependency.Image, sourceContext, targetContext, clamp: false);
                var bounds = context.GetImageLocalBounds(graph);
                var description = new PixelImageDescription(PixelFormat.Rgba32Float, AlphaMode.Premultiplied,
                    new(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom),
                    ImageTransport.DeferredGraph, DrawPrecision.Float32, null,
                    frame.Pixels.Description.DpiX, frame.Pixels.Description.DpiY);
                var hold = new FrameImageHold(graph.QueryInterface<ID2D1Image>(), [dependency]);
                dependency = null;
                return ColorResult<FrameLease>.Ok(FrameLease.FromFrameColor(session, hold, description, target, ColorOrigin.Known, frame.UpdateId));
            }
            finally
            {
                dependency?.Dispose();
            }
        }

        internal static ID2D1Image CreateIccGraph(ID2D1DeviceContext context, ID2D1Image input,
            ID2D1ColorContext source, ID2D1ColorContext target, bool clamp)
        {
            using var transform = new Vortice.Direct2D1.Effects.ColorManagement(context)
            {
                SourceColorContext = source,
                DestinationColorContext = target,
                SourceRenderingIntent = ColorManagementRenderingIntent.RelativeColorimetric,
                DestinationRenderingIntent = ColorManagementRenderingIntent.RelativeColorimetric,
                AlphaMode = ColorManagementAlphaMode.Premultiplied,
                Quality = ColormanagementQuality.Best
            };
            transform.SetValue((int)Property.Precision, BufferPrecision.PerChannel32Float);
            transform.SetInput(0, input, true);
            var converted = transform.Output;
            if (!clamp)
            {
                return converted;
            }

            // Direct2D はストレート RGB を範囲内に収めてから再びアルファを乗算します。
            using (converted)
            using (var limit = new Vortice.Direct2D1.Effects.ColorMatrix(context)
            {
                AlphaMode = ColorMatrixAlphaMode.Premultiplied,
                Matrix = new Matrix5x4 { M11 = 1, M22 = 1, M33 = 1, M44 = 1 }
            })
            {
                limit.SetValue((int)ColorMatrixProperties.ClampOutput, true);
                limit.SetValue((int)Property.Precision, BufferPrecision.PerChannel32Float);
                limit.SetInput(0, converted, true);
                return limit.Output;
            }
        }

        internal static ID2D1ColorContext CreateLinearContext(ID2D1DeviceContext context)
        {
            using var modern = context.QueryInterface<ID2D1DeviceContext5>();
            var profile = new SimpleColorProfile
            {
                RedPrimary = new(.708f, .292f),
                GreenPrimary = new(.170f, .797f),
                BluePrimary = new(.131f, .046f),
                WhitePointXZ = new((float)(.3127 / .3290), (float)((1 - .3127 - .3290) / .3290)),
                Gamma = Gamma1.G10
            };
            return modern.CreateColorContextFromSimpleColorProfile(ref profile);
        }

        private static ColorResult<FrameLease> NativeFailure(SharpGenException error)
        {
            var status = ColorGraphicsSession.FromNativeError(error.HResult);
            return ColorResult<FrameLease>.FromStatus(
                status is ColorStatus.Failed or ColorStatus.InvalidPixels ? ColorStatus.Unsupported : status,
                error.Message);
        }

        private static ColorResult<FrameLease> Unsupported(string reason)
            => ColorResult<FrameLease>.FromStatus(ColorStatus.Unsupported, reason);
    }
}

