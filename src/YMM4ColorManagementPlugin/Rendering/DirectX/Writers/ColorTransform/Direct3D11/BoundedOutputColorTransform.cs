using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using System.Runtime.InteropServices;
using YMM4ColorManagementPlugin.Rendering.DirectX.Writers.ColorTransform;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Writers.ColorTransform.Direct3D11
{
    /// <summary>D3D11 の色変換シェーダーと、符号化結果および検証結果の出力資源を所有します。</summary>
    internal sealed class BoundedOutputColorTransform : IDisposable
    {
        private readonly int width, height;
        private readonly ID3D11ComputeShader shader;
        private readonly ID3D11Texture2D encoded = null!, validation;
        private readonly ID3D11ShaderResourceView encodedSrv = null!;
        private readonly ID3D11UnorderedAccessView encodedUav = null!, validationUav;
        private int disposed;
        private IResourceMemoryAllocation? memory;
        private bool isolated;
        [StructLayout(LayoutKind.Sequential)]
        private readonly record struct Constants(uint Width, uint Height, uint ToneMode, uint GamutMode, float White, float Peak, float HlgGamma, float GamutStart,
            float TonePeak, float ToneOutput, float ToneKnee, float ToneScale, float ToneCoefficient, float ChannelMix, float Pad0, float Pad1, System.Numerics.Vector4 GamutLuma);
        private readonly Constants constantsValue;
        private readonly ID3D11Buffer constants;
        private ID3D11ShaderResourceView? inspectedSource;
        private nint inspectedContext;
        private readonly nint deviceIdentity;
        private readonly Format inputFormat;
        private readonly bool validationOnly;
        private readonly ID3D11Texture2D? inputTable;
        private readonly ID3D11ShaderResourceView? inputTableView;

        public BoundedOutputColorTransform(ID3D11Device device, int width, int height, BoundedOutputColorDescription transform,
            ColorFrameInfo? actualRgbInput = null, IColorDefinitionView? definitions = null, bool alreadyEncoded = false)
            : this(device, width, height, transform, actualRgbInput, definitions, alreadyEncoded, null) { }
        internal BoundedOutputColorTransform(ID3D11Device device, int width, int height, BoundedOutputColorDescription transform,
            ColorFrameInfo? actualRgbInput, IColorDefinitionView? definitions, bool alreadyEncoded, IGpuResourceMemoryBudget? capacity)
        {
            ArgumentNullException.ThrowIfNull(device);
            ArgumentNullException.ThrowIfNull(transform);
            var maximum = device.FeatureLevel >= FeatureLevel.Level_11_0 ? 16384 : 8192;
            if (width <= 0 || height <= 0 || width > maximum || height > maximum)
            {
                throw new NotSupportedException("writer-device-texture-dimensions:" + width + "x" + height + ":maximum=" + maximum);
            }

            bool pq = transform.Profile == "hdr-bt2100-pq", hlg = transform.Profile == "hdr-bt2100-hlg";
            inputFormat = actualRgbInput is null ? Format.R16G16B16A16_Float : Format.R32G32B32A32_Float;
            validationOnly = alreadyEncoded;
            GpuEncodingProgram? inputDecoder = null;
            if (actualRgbInput is { } actual)
            {
                var resolved = actual.ColorOrNull?.Resolved;
                if (definitions is null || actual.PixelFormat != PixelFormat.Rgba32Float || actual.Precision != DrawPrecision.Float32 || actual.RgbSemantics is null ||
                    (resolved is not null ? !resolved.Plan.HasInverse :
                        !RgbFrameDescriptionResolver.Matches(definitions, actual.PixelEncoding, actual.Encoding, actual.RgbSemantics, requireInverse: true)) ||
                    (alreadyEncoded ? actual.Stage != FrameStage.RequestedRgb : actual.Stage is not (FrameStage.WorkingRgb or FrameStage.RequestedRgb)))
                {
                    throw new ArgumentException("bounded-output-rgb-input-contract");
                }

                if (alreadyEncoded)
                {
                    var expected = DescribeOutput(transform);
                    if (!actual.PixelEncoding.Equals(expected.Encoding) || actual.Encoding != expected.Pixels || actual.RgbSemantics != expected.Semantics)
                    {
                        throw new ArgumentException("bounded-output-rgb-delivery-mismatch");
                    }
                }
                else
                {
                    inputDecoder = GpuEncodingProgram.GenerateRgbDecode(resolved?.Plan ??
                    ColorEncodingCompiler.Compile(definitions, actual.PixelEncoding.Definition!, actual.PixelEncoding.Parameters));
                }
            }
            else if (alreadyEncoded)
            {
                throw new ArgumentException("bounded-output-rgb-receipt-without-input");
            }

            var minimumWhite = 2 * Math.ScaleB(1.0, -126) * (double)Half.MaxValue / (double)Half.Epsilon;
            if (!pq && !hlg && (actualRgbInput is null ? transform.White < minimumWhite : (float)transform.White <= 0))
            {
                throw new NotSupportedException("unrepresentable-sdr-white");
            }

            using (var actualDevice = device.QueryInterface<ID3D11Device1>())
            {
                deviceIdentity = actualDevice.NativePointer;
            }

            var m = transform.Mapping;
            var tone = m.Tone == "clip" ? MobiusToneMappingPlan.CreateRgbClip(m.Automatic ? transform.Peak : m.ClippingNits)
                : MobiusToneMappingPlan.Create(m.InputPeakNits, m.Automatic ? transform.Peak : m.OutputPeakNits,
                    m.Automatic ? transform.Peak * .5 : m.KneeNits, m.Automatic ? 1 : Math.Pow(2, m.ExposureEv), m.Automatic ? 0 : 1 - m.HighlightSaturationPercent / 100);
            // 露出だけを調整する場合も、Writer は配信用の出力範囲を指定する。
            var encoding = Prepare(pq ? "bt2020-d65-pq" : hlg ? "bt2020-d65-hlg" : transform.Profile == "sdr-bt2020" ? "bt2020-d65-gamma-2.4" : transform.Profile == "srgb" ? "bt709-d65-srgb" : "bt709-d65-gamma-2.4",
                hlg ? new(hlgPeakNits: 1000, hlgSystemGamma: (float)transform.HlgGamma) : new(sdrWhiteNits: 100));
            var gamut = GamutMappingPlan.Create(m.Gamut == "clip" ? 1 : 2, m.CompressionStartPercent, (float)(transform.Peak / 100),
                encoding.Plan.CanonicalToRgb.Values.Select(v => (float)v).ToArray(), encoding.Plan.RgbToCanonical.Values.Select(v => (float)v).ToArray());
            constantsValue = new((uint)width, (uint)height, (uint)tone.Mode, (uint)gamut.Mode, (float)transform.White, (float)transform.Peak, (float)transform.HlgGamma, gamut.Start,
                tone.Peak, tone.Output, tone.Knee, tone.Scale, tone.Coefficient, tone.ChannelMix, 0, 0, new(gamut.Weights, 0));
            this.width = width;
            this.height = height;
            try
            {
                var tableBytes = inputDecoder?.TableLayout is { } layout ? checked((long)layout.TextureWidth * layout.TextureHeight * 16) : 0;
                var nativeBytes = checked(Marshal.SizeOf<Constants>() + 4L + (alreadyEncoded ? 0 : (long)width * height * (actualRgbInput is null ? 8 : 16)) + tableBytes);
                var budget = DirectXResourceMemory.For(device, capacity: capacity);
                memory = DirectXResourceMemory.Reserve(budget, nativeBytes, 0, "writer-color-transform");
                // HLG のピークとガンマはこの操作計画で確定する。フレームごとに変更する定数としては扱わない。
                var bytecode = alreadyEncoded ? Compile(EncodedValidationSource) : actualRgbInput is not null ? Compile(CreateSource(pq ? "bt2020-d65-pq" : hlg ? "bt2020-d65-hlg" : transform.Profile == "sdr-bt2020" ? "bt2020-d65-gamma-2.4" : transform.Profile == "srgb" ? "bt709-d65-srgb" : "bt709-d65-gamma-2.4", pq || hlg, hlg, 1000, transform.HlgGamma, inputDecoder, true)) :
                    pq ? PqBytecode.Value : hlg ? HlgBytecode.Value
                    : transform.Profile == "sdr-bt2020" ? Sdr2020Bytecode.Value : transform.Profile == "srgb" ? SrgbBytecode.Value : SdrBytecode.Value;
                constants = device.CreateBuffer(new BufferDescription(Marshal.SizeOf<Constants>(), BindFlags.ConstantBuffer));
                shader = device.CreateComputeShader(bytecode);
                if (!alreadyEncoded)
                {
                    encoded = device.CreateTexture2D(Texture(inputFormat, width, height, BindFlags.ShaderResource | BindFlags.UnorderedAccess));
                    encodedSrv = device.CreateShaderResourceView(encoded);
                    encodedUav = device.CreateUnorderedAccessView(encoded);
                }
                validation = device.CreateTexture2D(Texture(Format.R32_UInt, 1, 1, BindFlags.UnorderedAccess));
                validationUav = device.CreateUnorderedAccessView(validation);
                if (inputDecoder?.TableLayout is { } table)
                {
                    using var upload = budget?.Cpu.Reserve(tableBytes, "writer-color-table-upload");
                    var values = table.Values.ToArray();
                    var pinned = GCHandle.Alloc(values, GCHandleType.Pinned);
                    upload?.Commit();
                    try
                    {
                        inputTable = device.CreateTexture2D(new Texture2DDescription(Format.R32G32B32A32_Float, table.TextureWidth, table.TextureHeight, mipLevels: 1, bindFlags: BindFlags.ShaderResource, usage: ResourceUsage.Immutable), [new SubresourceData(pinned.AddrOfPinnedObject(), table.TextureWidth * 16)]);
                    }
                    finally { pinned.Free(); }
                    inputTableView = device.CreateShaderResourceView(inputTable);
                }
                memory?.Commit();
            }
            catch (Exception failure)
            {
                try
                {
                    Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                throw;
            }
        }

        public ID3D11Texture2D EncodedTexture => !validationOnly ? encoded : throw new InvalidOperationException("Accepted RGB is packed directly; no color output surface exists.");
        public ID3D11ShaderResourceView EncodedView => !validationOnly ? encodedSrv : throw new InvalidOperationException("Accepted RGB is packed directly; no color output surface exists.");
        public ID3D11Texture2D ValidationTexture => validation;

        /// <summary>呼び出し元が直列化する即時コンテキストに送信します。入力は Canonical のアルファ乗算済み FP16、
        /// または設定時に指定した FP32 RGB です。ビューは借用であり、結果の受理や GPU 完了は別に確認します。
        /// 呼び出し元は再利用または破棄の前に GPU 完了を確認し、結果の公開前には ValidationTexture の値が 0 であることも確認します。</summary>
        public void Dispatch(ID3D11DeviceContext context, ID3D11ShaderResourceView source)
        {
            var submitted = false;
            Dispatch(context, source, ref submitted);
        }
        internal static Action? AfterFirstNativeWorkForTests;
        internal void Dispatch(ID3D11DeviceContext context, ID3D11ShaderResourceView source, ref bool submitted)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(source);
            Inspect(context, source);
            submitted = true;
            if (validationOnly)
            {
                context.ClearUnorderedAccessView(validationUav, new Int4());
                AfterFirstNativeWorkForTests?.Invoke();
                context.CSSetShader(shader);
                context.CSSetShaderResource(0, source);
                context.CSSetUnorderedAccessView(0, validationUav);
                context.Dispatch((width + 7) / 8, (height + 7) / 8, 1);
                ClearComputeBindings(context, 1);
                return;
            }
            context.UpdateSubresource(constantsValue, constants);
            AfterFirstNativeWorkForTests?.Invoke();
            context.ClearUnorderedAccessView(validationUav, new Int4(0, 0, 0, 0));
            context.CSSetShader(shader);
            context.CSSetConstantBuffer(0, constants);
            context.CSSetShaderResource(0, source);
            context.CSSetShaderResource(1, inputTableView);
            context.CSSetUnorderedAccessView(0, encodedUav);
            context.CSSetUnorderedAccessView(1, validationUav);
            context.Dispatch((width + 7) / 8, (height + 7) / 8, 1);
            ClearComputeBindings(context, 2);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            var resources = new SharpGen.Runtime.ComObject?[] { inspectedSource, inputTableView, inputTable, validationUav, encodedUav, encodedSrv, validation, encoded, shader, constants };
            if (isolated)
            {
                NativeResourceIsolation.Retain(resources.OfType<SharpGen.Runtime.ComObject>().Where(r => r.NativePointer != 0));
                return;
            }
            try
            {
                DisposeAll(resources);
            }
            catch { IsolateMemory(); NativeResourceIsolation.Retain(resources.OfType<SharpGen.Runtime.ComObject>().Where(r => r.NativePointer != 0)); throw; }
            memory?.Dispose();
            memory = null;
        }
        internal void IsolateMemory()
        {
            isolated = true;
            memory?.Isolate();
        }

        private void Inspect(ID3D11DeviceContext context, ID3D11ShaderResourceView source)
        {
            if (context.NativePointer == 0 || source.NativePointer == 0)
            {
                throw new ObjectDisposedException("GPU color input");
            }

            if (inspectedContext != context.NativePointer)
            {
                using var actual = context.Device.QueryInterface<ID3D11Device1>();
                if (context.ContextType != DeviceContextType.Immediate || actual.NativePointer != deviceIdentity)
                {
                    throw new InvalidOperationException("Delivery context device differs.");
                }

                inspectedContext = context.NativePointer;
            }
            if (inspectedSource is { NativePointer: not 0 } && inspectedSource.NativePointer == source.NativePointer)
            {
                return;
            }

            using var actualDevice = source.Device.QueryInterface<ID3D11Device1>();
            using var resource = source.Resource;
            using var texture = resource.QueryInterface<ID3D11Texture2D>();
            var d = texture.Description;
            var view = source.Description;
            if (actualDevice.NativePointer != deviceIdentity || d.Width != width || d.Height != height || d.MipLevels != 1 || d.ArraySize != 1 || d.SampleDescription.Count != 1
                || d.Format != inputFormat || view.Format != d.Format || view.ViewDimension != ShaderResourceViewDimension.Texture2D
                || view.Texture2D.MostDetailedMip != 0 || view.Texture2D.MipLevels != 1)
            {
                throw new InvalidOperationException("Delivery input storage differs.");
            }

            var held = source.QueryInterface<ID3D11ShaderResourceView>();
            var old = inspectedSource;
            inspectedSource = held;
            old?.Dispose();
        }

        private static Texture2DDescription Texture(Format format, int width, int height, BindFlags bind) => new(format, width, height, mipLevels: 1, bindFlags: bind);
        private static Texture2DDescription Staging(Format format, int width, int height) => new(format, width, height, mipLevels: 1, bindFlags: BindFlags.None, usage: ResourceUsage.Staging, cpuAccessFlags: CpuAccessFlags.Read);
        private static void ClearComputeBindings(ID3D11DeviceContext context, int uavs)
        {
            for (int i = 0; i < uavs; i++)
            {
                context.CSSetUnorderedAccessView(i, null!);
            }

            context.CSSetShaderResource(1, null!);
            context.CSSetShaderResource(0, null!);
            context.CSSetConstantBuffer(0, null!);
            context.CSSetShader(null!);
        }
        private static void DisposeAll(params IDisposable?[] resources)
        {
            Exception? failure = null;
            foreach (var resource in resources)
            {
                try
                {
                    resource?.Dispose();
                }
                catch (Exception ex) { failure ??= ex; }
            }

            if (failure is not null)
            {
                throw failure;
            }
        }
        private static byte[] Compile(string source)
        {
            // Rendering が保持する、コンパイラーの識別情報をキーにした上限付きバイトコードキャッシュを使う。
            // マクロは配信用エントリーの処理を保ったまま、共通コンパイラーが要求する固定名に合わせる。
            return EncodingShaderCompiler.PrepareSource("#define Transform Ymm4EncodingMain\n" + source).Bytecode.ToArray();
        }

        private static GpuEncodingProgram Prepare(string id, EncodingParameters parameters)
        {
            var catalog = SharedColorPresetCatalog.GetBuiltIn();
            var definition = catalog.GetDocument(id);
            return GpuEncodingProgram.GenerateForRuntime(ColorEncodingCompiler.Compile(new ColorDefinitionView(catalog),
                definition.Reference(DefinitionScope.Catalog), parameters, requireInverse: true));
        }

        public static readonly string SdrSource = CreateSource("bt709-d65-gamma-2.4", false, false);
        public static readonly string Sdr2020Source = CreateSource("bt2020-d65-gamma-2.4", false, false);
        public static readonly string SrgbSource = CreateSource("bt709-d65-srgb", false, false);
        public static readonly string PqSource = CreateSource("bt2020-d65-pq", true, false);
        public static readonly string HlgSource = CreateHlgSource(1000, 1.2);
        public static string CreateHlgSource(double peak, double gamma) => CreateSource("bt2020-d65-hlg", true, true, peak, gamma);
        public static (ColorEncoding Encoding, PixelEncoding Pixels, RgbColorSemantics Semantics) DescribeOutput(BoundedOutputColorDescription transform)
        {
            var id = transform.Profile switch
            {
                "hdr-bt2100-pq" => "bt2020-d65-pq",
                "hdr-bt2100-hlg" => "bt2020-d65-hlg",
                "sdr-bt2020" => "bt2020-d65-gamma-2.4",
                "srgb" => "bt709-d65-srgb",
                _ => "bt709-d65-gamma-2.4"
            };
            var parameters = id.EndsWith("hlg", StringComparison.Ordinal) ? new EncodingParameters(hlgPeakNits: 1000, hlgSystemGamma: transform.HlgGamma) : new EncodingParameters(sdrWhiteNits: transform.White);
            var encoding = ColorEncoding.FromProgram(Prepare(id, parameters).Plan);
            var definitions = new ColorDefinitionView(SharedColorPresetCatalog.GetBuiltIn());
            var meaning = RgbFrameDescriptionResolver.Create(definitions, encoding, id.EndsWith("hlg", StringComparison.Ordinal) ? EffectReferenceKind.SceneReferred : EffectReferenceKind.DisplayReferred,
                RgbLuminanceState.Absolute, id.EndsWith("pq", StringComparison.Ordinal) || id.EndsWith("hlg", StringComparison.Ordinal) ? 100 : transform.White, id.EndsWith("hlg", StringComparison.Ordinal) ? 1000 : transform.Peak, requireInverse: true);
            return (encoding, meaning.Pixels, meaning.Semantics);
        }
        private static string CreateSource(string id, bool hdr, bool hlg, double peak = 1000, double gamma = 1.2, GpuEncodingProgram? inputDecoder = null, bool float32 = false, bool alreadyEncoded = false)
        {
            var program = Prepare(id, hlg ? new(hlgPeakNits: (float)peak, hlgSystemGamma: (float)gamma) : new(sdrWhiteNits: 100));
            string primaries = id.StartsWith("bt2020-", StringComparison.Ordinal) ? "bt2020-d65" : "bt709-d65";
            var definition = YMM4ColorManagementPlugin.ColorModel.Definitions.TypedColorDefinition.Read(SharedColorPresetCatalog.GetBuiltIn().Documents.Values.Single(d => d.Id == primaries))
                as YMM4ColorManagementPlugin.ColorModel.Definitions.RgbPrimariesDefinition ?? throw new InvalidOperationException("Output primaries are missing.");
            var weights = program.Plan.Transfer.Hlg is { } vector ? new double[] { vector.RedLuma, vector.GreenLuma, vector.BlueLuma } : definition.RgbToXyz.Skip(3).Take(3).ToArray();
            return BoundedColorEncodingShaderSource.Build(program, hdr, hlg, weights, inputDecoder, float32, alreadyEncoded);
        }
        private static readonly Lazy<byte[]> SdrBytecode = new(() => Compile(SdrSource), LazyThreadSafetyMode.ExecutionAndPublication);
        private static readonly Lazy<byte[]> Sdr2020Bytecode = new(() => Compile(Sdr2020Source), LazyThreadSafetyMode.ExecutionAndPublication);
        private static readonly Lazy<byte[]> SrgbBytecode = new(() => Compile(SrgbSource), LazyThreadSafetyMode.ExecutionAndPublication);
        private static readonly Lazy<byte[]> PqBytecode = new(() => Compile(PqSource), LazyThreadSafetyMode.ExecutionAndPublication);
        private static readonly Lazy<byte[]> HlgBytecode = new(() => Compile(HlgSource), LazyThreadSafetyMode.ExecutionAndPublication);
        // RGBv2 の値は、画像全体の数値検査で拒否せず整数パッキングへ渡す。
        private const string EncodedValidationSource = """
Texture2D<float4> Source : register(t0);
RWTexture2D<uint> Validation : register(u0);
[numthreads(8,8,1)]
void Transform(uint3 id:SV_DispatchThreadID)
{
    uint w,h;Source.GetDimensions(w,h);if(id.x>=w||id.y>=h)return;
    float4 p=Source.Load(int3(id.xy,0));

}
""";
    }
}
