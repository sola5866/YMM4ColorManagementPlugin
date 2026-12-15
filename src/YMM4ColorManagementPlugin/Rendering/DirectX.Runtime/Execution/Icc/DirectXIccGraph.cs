using Vortice.Mathematics;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using ColorSpace = YMM4ColorManagementPlugin.PluginApi.ColorSpace;
using NativeColorSpace = Vortice.Direct2D1.ColorSpace;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Icc
{
    // WIC の原画を内部の数値 RGB グラフへ取り込む。
    internal static class DirectXIccGraph
    {
        internal static ColorSpace LinearBt2020(LuminanceDefinition white)
            => ColorSpace.Rgb(new(RgbPrimaries.Bt2020, WhitePoint.D65), TransferFunction.Linear, white);

        internal static IccDecodeGraph CreateIccDecodeGraph(ID2D1DeviceContext context, ID2D1Image input, IccRgbProfile profile,
            bool toSrgb, DirectXFrameIdentityOwner? identity = null)
        {
            if (!profile.CanDecode)
            {
                throw new NotSupportedException("icc-device-to-pcs-missing");
            }

            if (!profile.HasInputTable)
            {
                var matrix = IccDecodeProgram.Inspect(profile);
                var program = matrix.Program ?? throw new NotSupportedException(matrix.Reason);
                var drawing = ColorEncodingDrawing.CreateIccDecode(context, program, opaque: false, toSrgb);
                try
                {
                    drawing.Effect.SetInput(0, input, true);
                    return new(drawing.Effect.Output, drawing);
                }
                catch (Exception error)
                {
                    drawing.DiscardUnsubmitted(error);
                    throw;
                }
            }

            using var source = identity?.BorrowIccContext(context, profile)
                ?? context.CreateColorContext(NativeColorSpace.Custom, profile.BytesForColorContext);
            using var target = identity?.BorrowIccContext(context, profile: null, srgb: toSrgb)
                ?? (toSrgb ? context.CreateColorContext(NativeColorSpace.Srgb, []) : CreateLinearContext(context));
            return new(CreateIccGraph(context, input, source, target, clamp: toSrgb), null);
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
            if (!clamp)
            {
                return transform.Output;
            }

            using var converted = transform.Output;
            return ClampPremultipliedRgb(context, converted);
        }

        internal static ID2D1Image ClampPremultipliedRgb(ID2D1DeviceContext context, ID2D1Image input)
        {
            // Direct2D はストレート RGB を範囲内に収めてから再びアルファを乗算します。
            using var limit = new Vortice.Direct2D1.Effects.ColorMatrix(context)
            {
                AlphaMode = ColorMatrixAlphaMode.Premultiplied,
                Matrix = new Matrix5x4 { M11 = 1, M22 = 1, M33 = 1, M44 = 1 }
            };
            limit.SetValue((int)ColorMatrixProperties.ClampOutput, true);
            limit.SetValue((int)Property.Precision, BufferPrecision.PerChannel32Float);
            limit.SetInput(0, input, true);
            return limit.Output;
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
    }

    internal sealed class IccDecodeGraph(ID2D1Image image, ColorEncodingDrawing? drawing) : IDirectXFrameNativeStorage
    {
        internal ID2D1Image Image { get; } = image;

        public void Dispose()
        {
            try
            {
                Image.Dispose();
                drawing?.Dispose();
            }
            catch
            {
                Isolate();
                throw;
            }
        }

        public void Isolate()
        {
            NativeResourceIsolation.Retain(
                new[] { Image }.Where(resource => resource.NativePointer != 0)
                    .Concat<SharpGen.Runtime.ComObject>(drawing?.GetNativeForIsolation() ?? []));
        }
    }
}
