using Vortice.Mathematics;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using YMM4ColorManagementPlugin.PluginApi;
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
    }
}
