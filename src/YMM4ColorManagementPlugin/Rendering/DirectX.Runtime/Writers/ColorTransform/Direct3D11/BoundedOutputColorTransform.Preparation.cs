using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Writers.ColorTransform.Direct3D11
{
    internal sealed partial class BoundedOutputColorTransform
    {
        internal static IColorTextureTransform Prepare(ID3D11Device device, int width, int height, ColorSpace input,
            ColorSpace output, ColorMapping mapping, double sdrWhiteNits, double targetPeakNits)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(output);
            ArgumentNullException.ThrowIfNull(mapping);
            if (input.Luminance.LinearUnitNits is null)
            {
                throw new NotSupportedException("The input requires an absolute luminance scale.");
            }

            var profile = OutputProfile(output, sdrWhiteNits);
            var tone = mapping.Tone;
            var gamut = mapping.Gamut;
            if (tone.Kind is not (ToneMappingKind.RgbClip or ToneMappingKind.Mobius) ||
                gamut.Kind is not (GamutMappingKind.RgbClip or GamutMappingKind.LuminancePreservingSoftCompression))
            {
                throw new NotSupportedException("Unsupported bounded output mapping.");
            }

            var request = new OutputMappingRequest(tone.Kind == ToneMappingKind.RgbClip ? "clip" : "mobius",
                gamut.Kind == GamutMappingKind.RgbClip ? "clip" : "luminance-soft", Automatic: false,
                InputPeakNits: tone.InputPeakNits ?? 1000, OutputPeakNits: tone.OutputPeakNits!.Value,
                KneeNits: tone.KneeNits ?? 0, ExposureEv: tone.ExposureEv ?? 0,
                HighlightSaturationPercent: tone.HighlightSaturationPercent ?? 100,
                ClippingNits: tone.OutputPeakNits.Value, CompressionStartPercent: gamut.StartPercent ?? 80);
            var transform = new BoundedOutputColorDescription(profile, sdrWhiteNits, targetPeakNits, request);
            if (transform.Peak != targetPeakNits)
            {
                throw new ArgumentException("The SDR peak must equal the SDR white.", nameof(targetPeakNits));
            }

            var source = PublicSourceColor.Describe(input, AlphaMode.Premultiplied);
            var plan = ColorEncodingCompiler.Compile(SourceRgbDescriptionResolver.View(source),
                source.Encoding.Definition!, source.Encoding.Parameters);
            return new BoundedOutputColorTransform(device, width, height, transform, null, null, false, null, plan);
        }

        private static string OutputProfile(ColorSpace space, double white)
        {
            bool wide = space.Primaries == RgbPrimaries.Bt2020;
            if (space.WhitePoint == WhitePoint.D65 && (wide || space.Primaries == RgbPrimaries.Bt709))
            {
                if (wide && space.Transfer.Equals(TransferFunction.Pq))
                {
                    return "hdr-bt2100-pq";
                }
                if (wide && space.Transfer.Equals(TransferFunction.Hlg(1000, 1.2)))
                {
                    return "hdr-bt2100-hlg";
                }
                if (space.Luminance == LuminanceDefinition.ReferenceWhite(white))
                {
                    if (!wide && space.Transfer.Equals(TransferFunction.Srgb))
                    {
                        return "srgb";
                    }
                    if (space.Transfer.Equals(TransferFunction.Gamma(2.4)))
                    {
                        return wide ? "sdr-bt2020" : "sdr-bt709";
                    }
                }
            }

            throw new NotSupportedException("Unsupported bounded output color space.");
        }
    }
}
