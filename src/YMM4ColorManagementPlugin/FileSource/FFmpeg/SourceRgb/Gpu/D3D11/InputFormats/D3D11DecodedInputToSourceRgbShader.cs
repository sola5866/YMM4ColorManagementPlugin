// 入力形式に応じた計算シェーダーとGPU資源を使って画素変換を実行する。
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;

using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Shaders;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.InputFormats
{
    // 復号済み GPU 入力に対し、セミプレーナー、パック YUV、RGB に応じたシェーダーを選ぶ。
    // セミプレーナー用は CPU からアップロードした面も受け取る。
    internal sealed class D3D11DecodedInputToSourceRgbShader : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private readonly record struct ShaderConstants(
            float LumaCodeOffset, float LumaCodeRange,
            float ChromaCodeOffset, float ChromaCodeRange,
            float Kr, float Kb, float Kg, float Padding0,
            uint OutputWidth, uint OutputHeight, float SampleCodeScale, float SampleCodeDivisor,
            uint HorizontalSubsampling, uint VerticalSubsampling,
            float BottomSited, float Padding);

        private const int EncodingCount = D3D11CpuPackedRgbToSourceRgbConverter.ProgramCount;
        private static readonly Lazy<byte[]>[] Bytecode = Enumerable.Range(0, 3 * EncodingCount)
            .Select(index => new Lazy<byte[]>(() => Compile(index / EncodingCount, index % EncodingCount))).ToArray();
        private static readonly Lazy<byte[]> ConstructedNv12Bytecode = new(() => Compile(0, 0, true));
        internal static bool ForcePixelValidationForTests;
        private static readonly bool diagnosticPixels = Environment.GetEnvironmentVariable("YMM4_VIDEO_VALIDATE_PIXELS") == "1";
        // NV12 の UNorm から読むコード値は 0～255。
        // 固定のレンジ・行列定数で中間値と出力の絶対値を 4 未満に抑え、アルファは 1 を指定する。
        internal bool CanConstructNv12(ID3D11Texture2D input, ID3D11ShaderResourceView luma, ID3D11ShaderResourceView? chroma,
            D3D11SourceRgbReconstructionOptions o, float packingKind = 0)
            => !ForcePixelValidationForTests && !diagnosticPixels && sampling == 0 && packingKind == 0
                && input.Description.Format == Vortice.DXGI.Format.NV12
                && luma.Description.Format == Vortice.DXGI.Format.R8_UNorm && chroma?.Description.Format == Vortice.DXGI.Format.R8G8_UNorm
                && HasBoundedNv12Constants(o);
        internal static bool HasBoundedNv12Constants(D3D11SourceRgbReconstructionOptions o)
            => o.SampleCodeScale == 255 && o.SampleCodeDivisor == 1 && o.HorizontalSubsampling == 2 && o.VerticalSubsampling == 2
                && o.Kr == .2126f && o.Kb == .0722f && o.Kg == .7152f
                && (o.LumaCodeOffset == 0 && o.LumaCodeRange == 255 && o.ChromaCodeOffset == 128 && o.ChromaCodeRange == 255
                    || o.LumaCodeOffset == 16 && o.LumaCodeRange == 219 && o.ChromaCodeOffset == 128 && o.ChromaCodeRange == 224);
        internal static byte[] GetBytecode(int sampling, int encoding, bool preparation = false, CancellationToken cancellation = default)
            => CanonicalShaderBytecodePreparation.Get(Bytecode, sampling * EncodingCount + encoding,
                i => Compile(i / EncodingCount, i % EncodingCount), preparation, cancellation);
        private readonly ID3D11Buffer constants;
        private InputMemoryShare? memory;
        private readonly int sampling;
        private int disposed;
        private readonly bool reuseResources;
        private D3D11ColorEncodingDispatch.Resources? workspace;

        private static byte[] Compile(int sampling, int encoding, bool constructed = false)
        {
            var template = sampling switch
            {
                0 => "SemiPlanarYuv420",
                1 => "PackedYuv",
                _ => "PackedRgb"
            };
            var conversion = sampling == 2
                ? D3D11CanonicalShaderBytecode.LoadSource("Range.RangeExpansion.hlsli")
                : SourceRgbShaderSource.YuvToRgb + D3D11CanonicalShaderBytecode.LoadSource("Matrix.ReconstructDecodedYuv.hlsli");
            var source = D3D11CanonicalShaderBytecode.LoadSource("ShaderConstants.hlsli")
                + conversion
                + D3D11CanonicalShaderBytecode.LoadSource("Sampling." + template + ".hlsl");
            var hlsl = constructed ? source + """
RWTexture2D<float4> Ymm4EncodingOutput : register(u0);
[numthreads(8,8,1)]
void Ymm4EncodingMain(uint3 id:SV_DispatchThreadID)
{
    uint width,height;Ymm4EncodingOutput.GetDimensions(width,height);
    if(id.x>=width||id.y>=height)return;
    precise float4 value=Ymm4LoadDecodedSurface(id.xy);
    Ymm4EncodingOutput[id.xy]=value;
}
""" : SourceRgbShaderSource.Opaque(source, "Ymm4LoadDecodedSurface(id.xy)");
            // 非 ASCII のコメントも含め、ソース全体の UTF-8 バイト数を渡す。
            var result = Vortice.D3DCompiler.Compiler.Compile(System.Text.Encoding.UTF8.GetBytes(hlsl), null!, null!,
                "Ymm4EncodingMain", "DecodedVideo.hlsl", "cs_5_0", out var blob, out var error);
            using (blob)
            using (error)
            {
                if (result.Failure)
                {
                    throw new System.IO.InvalidDataException("decoded-video-shader-invalid:"
                    + (error is null ? result.ToString() : System.Text.Encoding.UTF8.GetString(error.AsBytes()).TrimEnd('\0')));
                }

                return blob.AsBytes();
            }
        }
        internal D3D11DecodedInputToSourceRgbShader(ID3D11Device device,
            bool packedYuv = false, bool packedRgb = false, bool reuseResources = false, InputGpuMemoryBudget? capacity = null)
        {
            this.reuseResources = reuseResources;
            sampling = packedRgb ? 2 : packedYuv ? 1 : 0;
            memory = InputMemoryShare.Own(InputResourceMemory.Reserve(capacity, Marshal.SizeOf<ShaderConstants>(), 0, "video-decoder-constants"));
            try
            {
                constants = device.CreateBuffer(new BufferDescription(Marshal.SizeOf<ShaderConstants>(), BindFlags.ConstantBuffer));
                memory?.Commit();
            }
            catch { memory?.Dispose(); throw; }
        }

        internal void ConvertAndWait(D3D11DeviceSubmissionOwner owner,
            ID3D11Texture2D input, ID3D11ShaderResourceView luma, ID3D11ShaderResourceView? chroma,
            ID3D11Texture2D output, int width, int height, D3D11SourceRgbReconstructionOptions options,
            int encoding, TimeSpan timeout, Action<D3D11SubmissionState> observe, float packingKind = 0,
            Action<ID3D11DeviceContext>? beforeDispatchForTests = null,
            Action<ID3D11DeviceContext>? afterDispatchForTests = null, Action? beforeCompletionWait = null, InputMemoryShare? outputMemory = null, InputMemoryShare? inputMemory = null,
            ID3D11UnorderedAccessView? outputView = null)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            var values = new ShaderConstants(
                options.LumaCodeOffset, options.LumaCodeRange, options.ChromaCodeOffset, options.ChromaCodeRange,
                options.Kr, options.Kb, options.Kg, 0,
                checked((uint)width), checked((uint)height), options.SampleCodeScale, options.SampleCodeDivisor,
                checked((uint)options.HorizontalSubsampling), checked((uint)options.VerticalSubsampling),
                options.BottomSited ? 1 : 0, packingKind);
            ID3D11ShaderResourceView[] sources = chroma is null ? [luma] : [luma, chroma];
            ID3D11DeviceChild[] resources = chroma is null ? [input, luma] : [input, luma, chroma];
            var constructed = beforeDispatchForTests is null && afterDispatchForTests is null && CanConstructNv12(input, luma, chroma, options, packingKind);
            var bytecode = constructed ? ConstructedNv12Bytecode.Value : GetBytecode(sampling, encoding);
            if (reuseResources && (workspace is null || !workspace.Matches(owner.Device, output, bytecode)))
            {
                workspace?.Dispose();
                workspace = null;
                workspace = new D3D11ColorEncodingDispatch.Resources(owner.Device, output, bytecode, owner.Capacity, outputView);
            }
            D3D11ColorEncodingDispatch.Execute(owner, width, height, output, bytecode,
                sources, resources, timeout, observe, constants,
                context => { context.UpdateSubresource(in values, constants); beforeDispatchForTests?.Invoke(context); },
                afterDispatchForTests, workspace, beforeCompletionWait, [memory, outputMemory, inputMemory], constructedPixels: constructed, outputView: outputView);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                try
                {
                    try
                    {
                        workspace?.Dispose();
                    }
                    finally { constants.Dispose(); }
                }
                catch { memory?.Isolate(); throw; }
                finally { memory?.Dispose(); memory = null; }
            }
        }
    }
}
