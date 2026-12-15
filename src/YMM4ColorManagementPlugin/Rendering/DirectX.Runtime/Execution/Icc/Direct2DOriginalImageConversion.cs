using System.Numerics;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using Vortice.DXGI;
using Vortice.Mathematics;
#if YMM4_IMAGE_INPUT
using YMM4ColorManagementPlugin.FileSource.WIC.Execution.Retirement;
using YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.WIC.Planning.Icc;
using AlphaMode = YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Contracts.AlphaMode;
#else
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.ColorModel.Icc;
using AlphaMode = YMM4ColorManagementPlugin.PluginApi.Frames.AlphaMode;
#endif
using NativeAlpha = Vortice.DCommon.AlphaMode;
using PixelFormat = Vortice.DCommon.PixelFormat;

#if YMM4_IMAGE_INPUT

namespace YMM4ColorManagementPlugin.FileSource.WIC.Execution.Icc
#else
namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Icc
#endif
{

    internal enum OriginalImageRenderFailure
    {
        Capability, NativeConversion, CompletionUnknown, ResourceCleanup
    }
    internal enum OriginalImageRenderTarget
    {
        OriginalRgb, StandardBgra, BrushSrgb, ProfiledRgb, BoundedSrgbFloat
    }
    internal sealed class OriginalImageRenderException(OriginalImageRenderFailure failure, string message, Exception? inner = null)
        : NotSupportedException(message, inner)
    {
        internal OriginalImageRenderFailure Failure { get; } = failure;
    }

    // 一回の変換が、既存のデバイスとキュー上に独立した D2D コンテキストを所有する。
    // ファクトリーが実際のキューマーカーで完了を確認するまで、すべての中間資源を保持する。
    internal sealed class Direct2DOriginalImageConversion : IDisposable
    {
        private readonly List<ComObject> owned = [];
        private Vortice.Direct3D11.ID3D11Device? retainedDevice;
        private nint deviceIdentity;
        private static readonly object admissionGate = new();
        private static readonly HashSet<nint> isolatedDevices = [];
        private static void RequireDeviceAdmission(nint identity)
        {
            lock (admissionGate)
            {
                if (isolatedDevices.Contains(identity))
                {
                    throw new InvalidOperationException("image-gpu-device-isolated");
                }
            }
        }
        private bool isolated;
        internal bool MayHaveSubmitted
        {
            get; private set;
        }
        internal ID2D1Bitmap1? Output
        {
            get; private set;
        }
#if !YMM4_IMAGE_INPUT
        private ID2D1Bitmap1? standardRgbInput;
#endif
        internal static Action<string>? ProbeForTests;
        internal static Action<string>? BeforeNativeBitmapAllocationForTests;
        internal static Action<string, ID2D1Bitmap1>? BitmapForTests;
        internal static Action<ID2D1DeviceContext>? BeforeEndDrawForTests;
        private T Own<T>(T value) where T : ComObject
        {
            owned.Add(value);
            return value;
        }
        internal static void RequireCapabilities(ID2D1DeviceContext context)
        {
            using var factory = context.Factory;
            using var d2dProtection = factory.QueryInterface<ID2D1Multithread>();
            using var device = context.Device;
            using var modernDevice = device.QueryInterface<ID2D1Device2>();
            using var dxgi = modernDevice.DxgiDevice;
            using var d3d = dxgi.QueryInterface<Vortice.Direct3D11.ID3D11Device>();
            using var queue = d3d.ImmediateContext;
            using var d3dProtection = queue.QueryInterface<Vortice.Direct3D11.ID3D11Multithread>();
            if (!d2dProtection.MultithreadProtected || !d3dProtection.GetMultithreadProtected()
                || !context.IsBufferPrecisionSupported(BufferPrecision.PerChannel32Float))
            {
                throw new OriginalImageRenderException(OriginalImageRenderFailure.Capability, "original-image-fp32-or-protection-unavailable");
            }

            RequireDeviceAdmission(d3d.NativePointer);
        }
#if !YMM4_IMAGE_INPUT
        internal void ExecuteAccepted(ID2D1DeviceContext borrowed, OriginalImageDescription d, ReadOnlyMemory<ushort> samples,
            ReadOnlyMemory<ushort> separateAlpha, CancellationToken cancellation, OriginalImageRenderTarget target)
            => ExecuteAccepted(borrowed, new OriginalImageRenderData(d.Width, d.Height, d.Model, d.SampleAlpha, d.SourceColor.CopyIccBytes()), samples, separateAlpha, cancellation, target);
#endif
        internal void ExecuteAccepted(ID2D1DeviceContext borrowed, OriginalImageRenderData d, ReadOnlyMemory<ushort> samples,
            ReadOnlyMemory<ushort> separateAlpha, CancellationToken cancellation, bool standardSrgb)
            => ExecuteAccepted(borrowed, d, samples, separateAlpha, cancellation,
                standardSrgb ? OriginalImageRenderTarget.StandardBgra : OriginalImageRenderTarget.OriginalRgb);

        // 呼出元が、この原画の ICC と画像モデルを受付済み。
        private void ExecuteAccepted(ID2D1DeviceContext borrowed, OriginalImageRenderData d, ReadOnlyMemory<ushort> samples,
            ReadOnlyMemory<ushort> separateAlpha, CancellationToken cancellation, OriginalImageRenderTarget mode)
        {
            cancellation.ThrowIfCancellationRequested();
            var standardSrgb = mode == OriginalImageRenderTarget.StandardBgra;
            var brushSrgb = mode == OriginalImageRenderTarget.BrushSrgb;
            var icc = d.Profile.Length > 0;
            var boundedSrgb = standardSrgb || mode == OriginalImageRenderTarget.BoundedSrgbFloat;
            var applyIcc = icc && mode != OriginalImageRenderTarget.ProfiledRgb;
            if (d.Width < 1 || d.Height < 1 || samples.Length != checked(d.Width * d.Height * 4) || !Enum.IsDefined(d.Model)
                || !Enum.IsDefined(d.SampleAlpha) || d.Model == ImageDeviceColorModel.Cmyk &&
                    (!icc || d.SampleAlpha == AlphaMode.Premultiplied || !separateAlpha.IsEmpty && separateAlpha.Length != checked(d.Width * d.Height)
                        || (separateAlpha.IsEmpty ? d.SampleAlpha != AlphaMode.Opaque : d.SampleAlpha != AlphaMode.Straight))
                || d.Model == ImageDeviceColorModel.Rgb && !separateAlpha.IsEmpty)
            {
                throw new ArgumentException("original-image-render-storage");
            }

            using var device = borrowed.Device;
            using (var modernDevice = device.QueryInterface<ID2D1Device2>())
            using (var dxgi = modernDevice.DxgiDevice)
            {
                retainedDevice = dxgi.QueryInterface<Vortice.Direct3D11.ID3D11Device>();
                deviceIdentity = retainedDevice.NativePointer;
                RequireDeviceAdmission(deviceIdentity);
            }
            var dc = Own(device.CreateDeviceContext());
            if (!dc.IsBufferPrecisionSupported(BufferPrecision.PerChannel32Float))
            {
                throw new OriginalImageRenderException(OriginalImageRenderFailure.Capability, "original-image-fp32-unavailable");
            }

            var controls = dc.RenderingControls;
            controls.BufferPrecision = BufferPrecision.PerChannel32Float;
            dc.RenderingControls = controls;
            var count = checked(d.Width * d.Height);
            var color = new float[checked(count * 4)];
            var matrix = applyIcc && d.Model == ImageDeviceColorModel.Rgb && !IccInputProfileValidator.HasDeviceToPcsLookup(d.Profile)
                ? SdrMatrixTrcIccReader.Read(d.Profile, requireRelativeWhite: false)
                : null;
            var useLookup = applyIcc && matrix is null;
            var mask = useLookup ? new float[color.Length] : null;
            var input = samples.Span;
            var alpha = separateAlpha.Span;
            if (matrix is not null)
            {
                ExpandMatrixRgb(input, color, d.SampleAlpha, matrix, boundedSrgb || brushSrgb, cancellation);
            }
            else if (!applyIcc && d.Model == ImageDeviceColorModel.Rgb && d.SampleAlpha is AlphaMode.Straight or AlphaMode.Opaque)
            {
                ExpandUnprofiledRgb(input, color, d.SampleAlpha, cancellation);
            }
            else
            {
                for (var p = 0; p < count; p++)
                {
                    if ((p & 4095) == 0)
                    {
                        cancellation.ThrowIfCancellationRequested();
                    }

                    var a = d.Model == ImageDeviceColorModel.Cmyk ? (alpha.IsEmpty ? 1 : alpha[p] / 65535f) :
                    d.SampleAlpha == AlphaMode.Opaque ? 1 : input[p * 4 + 3] / 65535f;
                    if (d.Model == ImageDeviceColorModel.Cmyk)
                    {
                        for (var c = 0; c < 4; c++)
                        {
                            color[p * 4 + c] = input[p * 4 + c] / 65535f; // CMYK の K 成分と画像のアルファは別に扱う。
                        }
                    }
                    else
                    {
                        var denominator = d.SampleAlpha == AlphaMode.Premultiplied ? input[p * 4 + 3] : 65535f;
                        for (var c = 0; c < 3; c++)
                        {
                            var value = a == 0 ? 0 : input[p * 4 + c] / denominator;
                            color[p * 4 + c] = boundedSrgb && !applyIcc ? Math.Clamp(value, 0, 1) * a : value * (applyIcc ? 1 : a);
                        }
                        color[p * 4 + 3] = applyIcc ? 1 : a;
                    }
                    if (mask is not null)
                    {
                        for (var c = 0; c < 4; c++)
                        {
                            mask[p * 4 + c] = a;
                        }
                    }
                }
            }

            ProbeForTests?.Invoke("normalized");
            cancellation.ThrowIfCancellationRequested();
            var format = new PixelFormat(Format.R32G32B32A32_Float, NativeAlpha.Premultiplied);
            ID2D1Bitmap1 Upload(float[] values)
            {
                BeforeNativeBitmapAllocationForTests?.Invoke("upload");
                var pin = GCHandle.Alloc(values, GCHandleType.Pinned);
                try
                {
                    MayHaveSubmitted = true;
                    var result = Own(dc.CreateBitmap(new SizeI(d.Width, d.Height), pin.AddrOfPinnedObject(), checked(d.Width * 16), new BitmapProperties1(format, 96, 96, BitmapOptions.None)));
                    BitmapForTests?.Invoke("upload", result);
                    return result;
                }
                finally { pin.Free(); }
            }
            void Draw(ID2D1Bitmap1 target, ID2D1Image image, string stage)
            {
                cancellation.ThrowIfCancellationRequested();
                dc.Target = target;
                dc.BeginDraw();
                try
                {
                    dc.Clear(new Color4());
                    dc.DrawImage(image, InterpolationMode.NearestNeighbor, CompositeMode.SourceCopy);
                    ProbeForTests?.Invoke("before-enddraw");
                    BeforeEndDrawForTests?.Invoke(dc);
                }
                finally { var status = dc.EndDraw(); dc.Target = null; status.CheckError(); }
                ProbeForTests?.Invoke(stage);
            }
            ID2D1Bitmap1 Target(bool bgra = false)
            {
                BeforeNativeBitmapAllocationForTests?.Invoke("target");
                var target = Own(dc.CreateBitmap(new SizeI(d.Width, d.Height), new BitmapProperties1(bgra ? new PixelFormat(Format.B8G8R8A8_UNorm, NativeAlpha.Premultiplied) : format, 96, 96, BitmapOptions.Target)));
                BitmapForTests?.Invoke("target", target);
                return target;
            }
            if (!useLookup)
            {
                var uploaded = Upload(color);
                ProbeForTests?.Invoke("uploaded");
                if (standardSrgb)
                {
                    var target = Target(true);
                    Draw(target, uploaded, "standard-drawn");
                    Output = target;
#if !YMM4_IMAGE_INPUT
                    if (!icc && d.Model == ImageDeviceColorModel.Rgb && d.SampleAlpha is AlphaMode.Straight or AlphaMode.Opaque)
                    {
                        standardRgbInput = uploaded;
                    }
#endif
                }
                else
                {
                    Output = uploaded;
                }

                return;
            }

            var profile = d.Profile;
            var source = Own(dc.CreateColorContext(ColorSpace.Custom, profile));
            using var modern = dc.QueryInterface<ID2D1DeviceContext5>();
            var destinationProfile = new SimpleColorProfile
            {
                RedPrimary = new(.708f, .292f),
                GreenPrimary = new(.170f, .797f),
                BluePrimary = new(.131f, .046f),
                WhitePointXZ = new((float)(.3127 / .3290), (float)((1 - .3127 - .3290) / .3290)),
                Gamma = Gamma1.G10
            };
            var destination = boundedSrgb || brushSrgb ? Own(dc.CreateColorContext(ColorSpace.Srgb, [])) : Own(modern.CreateColorContextFromSimpleColorProfile(ref destinationProfile));
            var inputBitmap = Upload(color);
            var alphaBitmap = Upload(mask!);
            var transform = Own(new Vortice.Direct2D1.Effects.ColorManagement(dc));
            transform.SourceColorContext = source;
            transform.DestinationColorContext = destination;
            transform.SourceRenderingIntent = ColorManagementRenderingIntent.RelativeColorimetric;
            transform.DestinationRenderingIntent = ColorManagementRenderingIntent.RelativeColorimetric;
            transform.AlphaMode = ColorManagementAlphaMode.Straight;
            transform.Quality = ColormanagementQuality.Best;
            transform.SetValue((int)Property.Precision, BufferPrecision.PerChannel32Float);
            transform.SetInput(0, inputBitmap, true);
            var multiply = Own(new ArithmeticComposite(dc));
            multiply.Coefficients = new Vector4(1, 0, 0, 0);
            multiply.ClampOutput = false;
            multiply.SetValue((int)Property.Precision, BufferPrecision.PerChannel32Float);
            using var transformed = transform.Output;
            if (brushSrgb)
            {
                // ICCとアルファを同じグラフで評価し、ブラシが保持するFP32面へ直接描く。
                multiply.SetInput(0, transformed, true);
            }
            else
            {
                var middle = Target();
                Draw(middle, transformed, "color-drawn");
                if (boundedSrgb)
                {
                    var clamp = Own(new Vortice.Direct2D1.Effects.ColorMatrix(dc) { AlphaMode = ColorMatrixAlphaMode.Premultiplied, Matrix = new Matrix5x4 { M11 = 1, M22 = 1, M33 = 1, M44 = 1 } });
                    clamp.SetValue((int)ColorMatrixProperties.ClampOutput, true);
                    clamp.SetValue((int)Property.Precision, BufferPrecision.PerChannel32Float);
                    clamp.SetInput(0, middle, true);
                    using var clamped = clamp.Output;
                    multiply.SetInput(0, clamped, true);
                }
                else
                {
                    multiply.SetInput(0, middle, true);
                }
            }
            multiply.SetInput(1, alphaBitmap, true);
            var output = Target(standardSrgb);
            using (var image = multiply.Output)
            {
                Draw(output, image, "alpha-drawn");
            }

            Output = output;
            cancellation.ThrowIfCancellationRequested();
        }

        private static void ExpandMatrixRgb(ReadOnlySpan<ushort> input, Span<float> output, AlphaMode sampleAlpha,
            SdrRgbColorTransform transform, bool toSrgb, CancellationToken cancellation)
        {
            // 原画の展開時にグラフと同じ曲線と行列を評価し、別のマスク面や中間描画を作らない。
            var matrix = transform.GetLinearMatrix(toSrgb);
            var red = transform.Curves[0];
            var green = transform.Curves[1];
            var blue = transform.Curves[2];
            for (var offset = 0; offset < input.Length; offset += 4)
            {
                if ((offset & 16383) == 0)
                {
                    cancellation.ThrowIfCancellationRequested();
                }

                var alpha = sampleAlpha == AlphaMode.Opaque ? 1 : input[offset + 3] / 65535d;
                if (alpha == 0)
                {
                    continue;
                }

                double denominator = sampleAlpha == AlphaMode.Premultiplied ? input[offset + 3] : 65535d;
                var rgb = matrix.Transform(red.Evaluate(Math.Min(1, input[offset] / denominator)),
                    green.Evaluate(Math.Min(1, input[offset + 1] / denominator)),
                    blue.Evaluate(Math.Min(1, input[offset + 2] / denominator)));
                if (toSrgb)
                {
                    rgb = (EncodeSrgb(rgb.X), EncodeSrgb(rgb.Y), EncodeSrgb(rgb.Z));
                }

                output[offset] = (float)(rgb.X * alpha);
                output[offset + 1] = (float)(rgb.Y * alpha);
                output[offset + 2] = (float)(rgb.Z * alpha);
                output[offset + 3] = (float)alpha;
            }

            static double EncodeSrgb(double linear)
            {
                linear = Math.Clamp(linear, 0, 1);
                return linear <= .0031308 ? 12.92 * linear : 1.055 * Math.Pow(linear, 1.0 / 2.4) - .055;
            }
        }

        // ゼロ初期化済みの FP32 配列は引き続き呼び出し元が所有する。
        internal static void ExpandUnprofiledRgb(ReadOnlySpan<ushort> input, Span<float> output, AlphaMode alpha, CancellationToken cancellation)
        {
            if (input.Length % 4 != 0 || output.Length != input.Length || alpha is not (AlphaMode.Straight or AlphaMode.Opaque))
            {
                throw new ArgumentException("original-rgb-expansion-shape-or-alpha");
            }

            cancellation.ThrowIfCancellationRequested();
            var pixels = MemoryMarshal.Cast<float, Vector4>(output);
            if (alpha == AlphaMode.Opaque)
            {
                for (var p = 0; p < pixels.Length; p++)
                {
                    if ((p & 4095) == 0)
                    {
                        cancellation.ThrowIfCancellationRequested();
                    }

                    var value = new Vector4(input[p * 4], input[p * 4 + 1], input[p * 4 + 2], 0) / 65535f;
                    value.W = 1;
                    pixels[p] = value;
                }
            }
            else
            {
                for (var p = 0; p < pixels.Length; p++)
                {
                    if ((p & 4095) == 0)
                    {
                        cancellation.ThrowIfCancellationRequested();
                    }

                    var a = input[p * 4 + 3] / 65535f;
                    var value = a == 0 ? Vector4.Zero : (new Vector4(input[p * 4], input[p * 4 + 1], input[p * 4 + 2], 0) / 65535f) * a;
                    value.W = a;
                    pixels[p] = value;
                }
            }
        }
        internal ID2D1Bitmap1 DetachOutput()
        {
            var result = Output ?? throw new InvalidOperationException("original-image-no-output");
            owned.Remove(result);
            Output = null;
            return result;
        }
#if !YMM4_IMAGE_INPUT
        // ファクトリーは実際のキューマーカーで完了を確認した後にだけ呼び出す。
        internal ID2D1Bitmap1 DetachStandardRgbInput()
        {
            var bitmap = standardRgbInput ?? throw new InvalidOperationException("standard-rgb-input-not-available");
            owned.Remove(bitmap);
            standardRgbInput = null;
            return bitmap;
        }
#endif
        internal void Isolate()
        {
            if (isolated)
            {
                return;
            }

            isolated = true;
            // このデバイスへの後続の画像処理の送信を拒否する間も、ネイティブのデバイス識別情報を保持する。
            lock (admissionGate)
            {
                if (deviceIdentity != 0)
                {
                    isolatedDevices.Add(deviceIdentity);
                }
            }

            var values = owned.Append(retainedDevice).OfType<ComObject>().Where(x => x.NativePointer != 0).ToArray();
            if (values.Length > 0)
            {
                NativeResourceIsolation.Retain(values);
            }

            owned.Clear();
            retainedDevice = null;
            Output = null;
        }
        public void Dispose()
        {
            if (isolated)
            {
                return;
            }

            var failures = new List<Exception>();
            for (var i = owned.Count - 1; i >= 0; i--)
            {
                try
                {
                    ProbeForTests?.Invoke("release");
                    owned[i].Dispose();
                }
                catch (Exception e) { failures.Add(e); }
            }

            if (failures.Count > 0)
            {
                Isolate();
                throw new AggregateException("original-image-cleanup-failed", failures);
            }
            try
            {
                retainedDevice?.Dispose();
                retainedDevice = null;
            }
            catch { Isolate(); throw; }
            owned.Clear();
            Output = null;
        }
    }

    internal sealed record OriginalImageRenderData(int Width, int Height, ImageDeviceColorModel Model, AlphaMode SampleAlpha, byte[] Profile);
}
