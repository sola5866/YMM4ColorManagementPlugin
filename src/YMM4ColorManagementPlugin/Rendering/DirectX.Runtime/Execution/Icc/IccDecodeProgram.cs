using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using YMM4ColorManagementPlugin.ColorModel.Icc;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Icc
{
    internal sealed class IccDecodeProgram
    {
        private static readonly ConditionalWeakTable<IccRgbProfile, Inspection> inspections = new();
        private static readonly byte[] emptyTexels = new byte[16];

        private readonly SdrRgbColorTransform transform;

        private IccDecodeProgram(SdrRgbColorTransform transform)
        {
            this.transform = transform;
            var curves = transform.Curves;
            var sampleCount = curves.Max(curve => curve.Samples.Count);
            TextureHeight = Math.Max(1, (sampleCount + 255) / 256);
            TextureWidth = sampleCount == 0 ? 1 : 256;
            if (sampleCount == 0)
            {
                Texels = emptyTexels;
                return;
            }

            // 一つのテクセルに同じ添字の R・G・B を置く。各曲線は個別のサンプル数で補間する。
            var texels = new Vector4[TextureHeight * TextureWidth];
            for (var channel = 0; channel < curves.Count; channel++)
            {
                var samples = curves[channel].Samples;
                for (var sample = 0; sample < samples.Count; sample++)
                {
                    texels[sample][channel] = (float)samples[sample];
                }
            }

            Texels = MemoryMarshal.AsBytes(texels.AsSpan()).ToArray();
        }

        internal int TextureWidth { get; }
        internal int TextureHeight { get; }
        internal byte[] Texels { get; }
        internal Guid TextureId { get; } = Guid.NewGuid();

        internal static Inspection Inspect(IccRgbProfile profile) => inspections.GetValue(profile, static profile =>
        {
            if (profile.HasInputTable)
            {
                return new(null, "icc-input-lookup-not-supported-in-matrix-graph");
            }

            try
            {
                var transform = SdrMatrixTrcIccReader.ReadGraph(profile.BytesForColorContext);
                return new(new(transform), null);
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException or OverflowException)
            {
                return new(null, error.Message);
            }
        });

        internal DecodeConstants Constants(bool opaque, bool toSrgb)
        {
            var matrix = transform.GetLinearMatrix(toSrgb);
            var red = CurveConstants(transform.Curves[0]);
            var green = CurveConstants(transform.Curves[1]);
            var blue = CurveConstants(transform.Curves[2]);
            return new(
                new((float)matrix.M11, (float)matrix.M12, (float)matrix.M13, 0),
                new((float)matrix.M21, (float)matrix.M22, (float)matrix.M23, 0),
                new((float)matrix.M31, (float)matrix.M32, (float)matrix.M33, 0),
                red.First, red.Second, green.First, green.Second, blue.First, blue.Second,
                new(opaque ? 1 : 0, toSrgb ? 1 : 0, 0, 0));
        }

        private static (Vector4 First, Vector4 Second) CurveConstants(SdrRgbToneCurve curve)
        {
            var p = curve.Parameters;
            if (curve.Kind == SdrRgbToneCurveKind.Identity)
            {
                return default;
            }
            if (curve.Kind == SdrRgbToneCurveKind.Table)
            {
                return (new(2, curve.Samples.Count, 0, 0), default);
            }
            if (curve.Kind == SdrRgbToneCurveKind.Gamma || curve.ParametricKind == 0)
            {
                return (new(1, (float)p[0], 0, 0), default);
            }

            var first = new Vector4(3, (float)p[0], (float)p[1], (float)p[2]);
            var second = curve.ParametricKind switch
            {
                1 => new Vector4(0, (float)(-p[2] / p[1]), 0, 0),
                2 => new Vector4(0, (float)(-p[2] / p[1]), (float)p[3], (float)p[3]),
                3 => new Vector4((float)p[3], (float)p[4], 0, 0),
                4 => new Vector4((float)p[3], (float)p[4], (float)p[5], (float)p[6]),
                _ => throw new InvalidOperationException("icc-parametric-kind")
            };
            return (first, second);
        }

        internal sealed record Inspection(IccDecodeProgram? Program, string? Reason);

        [StructLayout(LayoutKind.Sequential)]
        internal readonly record struct DecodeConstants(Vector4 MatrixRed, Vector4 MatrixGreen, Vector4 MatrixBlue,
            Vector4 RedA, Vector4 RedB, Vector4 GreenA, Vector4 GreenB, Vector4 BlueA, Vector4 BlueB, Vector4 Options);
    }
}
