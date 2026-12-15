// 入力形式に応じた計算シェーダーとGPU資源を使って画素変換を実行する。
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Shaders;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.InputFormats
{
    internal sealed class D3D11DecodedInputToSourceRgbShader : IDisposable
    {
        internal static bool ForcePixelValidationForTests;
        private static readonly bool diagnosticPixels = Environment.GetEnvironmentVariable("YMM4_VIDEO_VALIDATE_PIXELS") == "1";
        internal static bool PixelValidationEnabled => diagnosticPixels || ForcePixelValidationForTests;
        private readonly D3D11SourceRgbConstantBuffer constants;
        private readonly string shaderKey;
        private int disposed;
        private readonly bool reuseResources;
        private readonly D3D11ColorEncodingDispatch.SharedShaders? sharedShaders;
        private D3D11ColorEncodingDispatch.Resources? workspace;

        internal D3D11DecodedInputToSourceRgbShader(ID3D11Device device, IntegerSourceRgbConstruction construction,
            bool reuseResources = false,
            InputGpuMemoryBudget? capacity = null, D3D11ColorEncodingDispatch.SharedShaders? sharedShaders = null)
        {
            this.reuseResources = reuseResources;
            this.sharedShaders = sharedShaders;
            shaderKey = D3D11SourceRgbBindings.GetShaderKey(construction);
            constants = new(device, capacity);
        }

        internal void ConvertAndWait(D3D11DeviceSubmissionOwner owner,
            ID3D11Texture2D input, DecodedGpuSurfaceViews views,
            ID3D11Texture2D output, int width, int height, D3D11SourceRgbReconstructionOptions options,
            D3D11CompletionBudget timeout, Action<D3D11SubmissionState> observe,
            Action<ID3D11DeviceContext>? beforeDispatchForTests = null,
            Action<ID3D11DeviceContext>? afterDispatchForTests = null, Action? beforeCompletionWait = null, InputMemoryShare? outputMemory = null, InputMemoryShare? inputMemory = null,
            ID3D11UnorderedAccessView? outputView = null, bool validatePixels = false,
            D3D11ColorEncodingDispatch.ValidatedOutput? validatedOutput = null,
            Func<D3D11PendingCanonicalCompletion, Func<bool>?>? prepareCompletion = null,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (options.OutputWidth != width || options.OutputHeight != height)
            {
                throw new ArgumentException("The output size does not match the reconstruction plan.", nameof(options));
            }

            var luma = views.Luma;
            var chroma = views.Chroma;
            ID3D11ShaderResourceView[] sources = chroma is null ? [luma] : [luma, chroma];
            ID3D11DeviceChild[] resources = chroma is null ? [input, luma] : [input, luma, chroma];
            var bytecode = D3D11VideoInputShaderBytecode.Get(shaderKey);
            if (reuseResources && (workspace is null
                || !workspace.Matches(owner.Device, output, bytecode, outputView is not null, validatePixels)))
            {
                workspace?.Dispose();
                workspace = null;
                workspace = new D3D11ColorEncodingDispatch.Resources(
                    owner.Device, output, bytecode, owner.Capacity, outputView, validatePixels, sharedShaders);
            }

            var shaderOptions = options.WithPixelValidation(validatePixels);
            D3D11ColorEncodingDispatch.Execute(owner, width, height, output, bytecode,
                sources, resources, timeout, observe, constants.Buffer,
                context => { constants.Update(context, in shaderOptions); beforeDispatchForTests?.Invoke(context); },
                afterDispatchForTests, workspace, beforeCompletionWait, [constants.Memory, outputMemory, inputMemory],
                validatePixels: validatePixels, outputView: outputView, validatedOutput: validatedOutput, prepareCompletion: prepareCompletion,
                cancellationToken: cancellationToken);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                D3D11ColorEncodingDispatch.DisposeAll(() => workspace?.Dispose(), constants.Dispose);
            }
        }
    }
}
