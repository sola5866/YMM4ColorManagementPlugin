using SharpGen.Runtime;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using AlphaMode = Vortice.DCommon.AlphaMode;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.InputFormats;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Retirement;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.VideoOutput
{
    internal sealed partial class StandardSrgbVideoFrame : IDisposable
    {
        private ID2D1Bitmap1? bitmap;
        private InputMemoryShare? memory;
        internal (int Primaries, int Transfer) SourceColor
        {
            get; private init;
        }
        internal static Action<D3D11DeviceSubmissionOwner>? BeforeSrgbDispatchForTests;
        internal static Action<ID2D1DeviceContext>? BeforeEndDrawForTests;
        internal static Action<ID2D1Bitmap1>? BeforeBitmapReturnForTests;
        internal ID2D1Bitmap1 Bitmap => bitmap ?? throw new ObjectDisposedException(nameof(StandardSrgbVideoFrame));
        private StandardSrgbVideoFrame(ID2D1Bitmap1 bitmap, InputMemoryShare? memory)
        {
            this.bitmap = bitmap;
            this.memory = memory;
        }
        internal static StandardSrgbVideoFrame Create(ID2D1DeviceContext context, InputMemoryHost memoryHost, RawVideoFrame raw,
            Action<Task> trackCleanup, bool forBitmapBrush = false, bool keepSourceColor = false)
        {
            IDisposable? owner = raw;
            try
            {
                using var device = context.Device;
                using var render = device.CreateDeviceContext();
                var source = (ID2D1Bitmap1)raw.Pixels;
                if (forBitmapBrush)
                {
                    return PrepareBrushFrame(render, memoryHost, source, raw, trackCleanup, keepSourceColor, ref owner);
                }

                owner = null;
                return QuantizeSourceRgb(render, memoryHost, source, raw, trackCleanup);
            }
            finally { owner?.Dispose(); }
        }

        internal static StandardSrgbVideoFrame QuantizeSourceRgb(ID2D1DeviceContext render, InputMemoryHost memoryHost,
            ID2D1Bitmap1 source, IDisposable sourceOwner, Action<Task> trackCleanup)
        {
            IDisposable? unsubmitted = sourceOwner;
            try
            {
                var size = source.PixelSize;
                using var sourceSurface = source.Surface;
                using var input = sourceSurface.QueryInterface<ID3D11Texture2D>();
                using var device = input.Device.QueryInterface<ID3D11Device>();
                using var submission = new D3D11DeviceSubmissionOwner(device, memoryHost);
                using var memory = InputMemoryShare.Own(InputResourceMemory.Reserve(submission.Capacity,
                    checked((long)size.Width * size.Height * 16), 0, "video-standard-rounded-rgb"));
                using var rounded = device.CreateTexture2D(new Texture2DDescription(Format.R32G32B32A32_Float,
                    size.Width, size.Height, mipLevels: 1, bindFlags: BindFlags.UnorderedAccess | BindFlags.ShaderResource));
                memory?.Commit();
                using var view = device.CreateShaderResourceView(input);
                var program = quantizationShader.Value;
                var submittedOwner = unsubmitted;
                unsubmitted = null;
                D3D11ColorEncodingDispatch.Execute(submission, size.Width, size.Height, rounded, program, [view], [input, view],
                    TimeSpan.FromSeconds(10), static _ => { }, physicalMemory: [memory], ownerLease: submittedOwner,
                    trackCleanup: trackCleanup, constructedPixels: true);

                using var roundedSurface = rounded.QueryInterface<IDXGISurface>();
                using var roundedImage = render.CreateBitmapFromDxgiSurface(roundedSurface,
                    new BitmapProperties1(new PixelFormat(Format.R32G32B32A32_Float, AlphaMode.Premultiplied), 96, 96));
                return CopyRgb(render, submission, roundedImage, rounded, memory?.Share(), Format.B8G8R8A8_UNorm, trackCleanup);
            }
            finally { unsubmitted?.Dispose(); }
        }

        private static StandardSrgbVideoFrame CopyRgb(ID2D1DeviceContext render, D3D11DeviceSubmissionOwner submission,
            ID2D1Bitmap1 source, ID3D11Texture2D input, IDisposable? sourceOwner, Format format, Action<Task> trackCleanup,
            (int Primaries, int Transfer) color = default)
        {
            IDisposable? unsubmitted = sourceOwner;
            InputMemoryShare? claim = null;
            ID2D1Bitmap1? target = null;
            try
            {
                var size = source.PixelSize;
                var bytesPerPixel = format == Format.B8G8R8A8_UNorm ? 4 : 16;
                claim = InputMemoryShare.Own(InputResourceMemory.Reserve(submission.Capacity,
                    checked((long)size.Width * size.Height * bytesPerPixel), 0, "video-output-rgb"));
                target = render.CreateBitmap(size,
                    new BitmapProperties1(new PixelFormat(format, AlphaMode.Premultiplied), 96, 96, BitmapOptions.Target));
                claim?.Commit();
                using var targetSurface = target.Surface;
                using var output = targetSurface.QueryInterface<ID3D11Texture2D>();
                using var pending = new D3D11PendingCanonicalCompletion(submission.CompletionResources, input, output);
                trackCleanup(pending.Completion);
                pending.RetainMemory([claim]);
                if (unsubmitted is not null)
                {
                    pending.RetainOwner(unsubmitted);
                    unsubmitted = null;
                }

                var previousTarget = render.Target;
                try
                {
                    render.Target = target;
                    pending.Begin();
                    render.BeginDraw();
                    try
                    {
                        render.DrawImage(source, Vortice.Direct2D1.InterpolationMode.NearestNeighbor, CompositeMode.SourceCopy);
                        BeforeEndDrawForTests?.Invoke(render);
                    }
                    catch (Exception primary)
                    {
                        try
                        {
                            render.EndDraw().CheckError();
                        }
                        catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                        throw;
                    }
                    render.EndDraw().CheckError();
                    pending.SubmitMarker();
                    pending.Wait(TimeSpan.FromSeconds(10), injectedFailure: null);
                }
                finally { render.Target = previousTarget; }

                var result = new StandardSrgbVideoFrame(target, claim) { SourceColor = color };
                target = null;
                claim = null;
                return result;
            }
            finally
            {
                try
                {
                    unsubmitted?.Dispose();
                }
                finally
                {
                    try
                    {
                        target?.Dispose();
                    }
                    finally { claim?.Dispose(); }
                }
            }
        }

        // 0.5 は出力フォーマットの自動丸めでは 127 になることがあるため、書込み前に 128/255 を作る。
        private static readonly Lazy<byte[]> quantizationShader = new(() =>
        {
            const string hlsl = """
            Texture2D<float4> Input : register(t0);
            RWTexture2D<float4> Output : register(u0);
            [numthreads(8, 8, 1)]
            void Quantize(uint3 id : SV_DispatchThreadID)
            {
                uint width, height;
                Output.GetDimensions(width, height);
                if (id.x >= width || id.y >= height) return;
                Output[id.xy] = floor(saturate(Input.Load(int3(id.xy, 0))) * 255.0 + 0.5) / 255.0;
            }
            """;
            using var compiled = Vortice.D3DCompiler.Compiler.Compile(hlsl, "Quantize", "QuantizeVideoRgb.hlsl", "cs_5_0");
            return compiled.AsBytes();
        });
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int, int), byte[]> shaders = new();
        private static byte[] Shader(ResolvedSourceColor color) => shaders.GetOrAdd(((int)color.Primaries, (int)color.Transfer), _ =>
        {
            var primaries = color.Primaries switch
            {
                YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts.DecodedColorPrimaries.Bt709 => "bt709",
                YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts.DecodedColorPrimaries.Bt2020 => "bt2020",
                YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts.DecodedColorPrimaries.Smpte170M => "smpte170m",
                YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts.DecodedColorPrimaries.Bt470Bg => "bt470bg",
                _ => throw new NotSupportedException("standalone-video-primaries"),
            };
            var transfer = color.Transfer switch
            {
                YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts.DecodedColorTransfer.Bt709 or YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts.DecodedColorTransfer.Smpte170M => "gamma-2.4",
                YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts.DecodedColorTransfer.Srgb => "srgb",
                YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts.DecodedColorTransfer.Pq => "pq",
                YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts.DecodedColorTransfer.Hlg => "hlg",
                _ => throw new NotSupportedException("standalone-video-transfer"),
            };
            var name = "YMM4ColorManagementPlugin.FileSource.FFmpeg.StandaloneShaders." + primaries + "-d65-" + transfer + ".hlsl";
            using var stream = typeof(StandardSrgbVideoFrame).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException("Embedded standalone shader missing: " + name);
            using var reader = new System.IO.StreamReader(stream);
            using var blob = Vortice.D3DCompiler.Compiler.Compile(reader.ReadToEnd(), "Ymm4EncodingMain", "StandaloneVideo.hlsl", "cs_5_0");
            return blob.AsBytes();
        });
        internal void Quarantine()
        {
            memory?.Isolate();
            var native = bitmap;
            if (native is not null && native.NativePointer != 0)
            {
                NativeResourceIsolation.Retain([native.QueryInterface<ID2D1Bitmap1>()]);
            }
        }
        internal StandardSrgbVideoFrame Retain()
        {
            var retainedMemory = memory?.Share();
            try
            {
                return new(Bitmap.QueryInterface<ID2D1Bitmap1>(), retainedMemory)
                {
                    SourceColor = SourceColor
                };
            }
            catch { retainedMemory?.Dispose(); throw; }
        }
        public void Dispose()
        {
            var native = Interlocked.Exchange(ref bitmap, null);
            var claim = Interlocked.Exchange(ref memory, null);
            try
            {
                if (native is not null)
                {
                    BeforeBitmapReturnForTests?.Invoke(native);
                    native.Dispose();
                }
            }
            catch { claim?.Isolate(); if (native is not null && native.NativePointer != 0) { NativeResourceIsolation.Retain([native]); } throw; }
            finally { claim?.Dispose(); }
        }
    }
}
