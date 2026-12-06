// 復号済みD3D11表面をCanonical形式へ変換する経路を構成する。
using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Retirement;
using Vortice.Direct3D;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;

using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.InputFormats
{
    // 一回の GPU コマンド発行にコピー済みの復号入力を借りる。コピーが処理中なら、同じキューで順序を保証する。
    // 入力の借用は呼び出し側がこの処理中に保持し、変換後の RGBA32F だけを引き渡す。
    internal sealed class D3D11DecodedInputToSourceRgbConverter : IDisposable
    {
        internal static void PrepareBytecode(SourceRgbReconstructionPlan plan, CancellationToken cancellation)
        {
            if (!D3D11SourceRgbReconstructionOptions.TryCreateDecodedGpuInput(plan, out _, out var reason))
            {
                throw new NotSupportedException(reason);
            }

            var (_, _, chromaFormat, packingKind) = GetInputFormats(plan.Source.Storage);
            D3D11DecodedInputToSourceRgbShader.GetBytecode(packingKind == 4 ? 2 : chromaFormat == Format.Unknown ? 1 : 0,
                D3D11CpuPackedRgbToSourceRgbConverter.GetProgramIndex(plan), true, cancellation);
        }
        private readonly ID3D11Device device;
        private readonly D3D11DeviceSubmissionOwner submissionOwner;
        private readonly D3D11DecodedInputToSourceRgbShader shader;
        private readonly D3D11DecodedInputToSourceRgbShader packedShader;
        private readonly D3D11DecodedInputToSourceRgbShader rgbShader;
        private readonly object lifecycleGate = new();
        private int disposed;
        private readonly bool reuseOutput;
        private ID3D11Texture2D? reusableOutput;
        private InputMemoryShare? reusableMemory;
        private bool outputBorrowed;
        private static long outputTextureCreations;
        internal static long OutputTextureCreations => Interlocked.Read(ref outputTextureCreations);
        internal static Action<ID3D11Texture2D>? BeforeOutputReturnForTests;

        internal D3D11DecodedInputToSourceRgbConverter(D3D11DeviceSubmissionOwner submissionOwner)
            : this(submissionOwner, false) { }

        internal D3D11DecodedInputToSourceRgbConverter(D3D11DeviceSubmissionOwner submissionOwner, bool reuseResources)
        {
            reuseOutput = reuseResources;
            this.submissionOwner = submissionOwner ?? throw new ArgumentNullException(nameof(submissionOwner));
            submissionOwner.VerifyAccess();
            device = submissionOwner.Device;
            RequireCapabilities(device);
            shader = new D3D11DecodedInputToSourceRgbShader(device, reuseResources: reuseResources, capacity: submissionOwner.Capacity);
            try
            {
                packedShader = new D3D11DecodedInputToSourceRgbShader(device, packedYuv: true, reuseResources: reuseResources, capacity: submissionOwner.Capacity);
                try
                {
                    rgbShader = new D3D11DecodedInputToSourceRgbShader(device, packedRgb: true, reuseResources: reuseResources, capacity: submissionOwner.Capacity);
                }
                catch { packedShader.Dispose(); throw; }
            }
            catch { shader.Dispose(); throw; }
        }

        internal D3D11SourceRgbFrame ConvertAndWait(
            SourceRgbReconstructionPlan plan,
            IDecodedGpuInput input,
            DecodedFrameTiming timing,
            TimeSpan timeout,
            CancellationToken cancellationToken = default,
            Action<D3D11SubmissionState>? observeSubmissionState = null,
            Action<ID3D11DeviceContext>? beforeDispatchForTests = null,
            Action<ID3D11DeviceContext>? afterDispatchForTests = null,
            Action<ID3D11Texture2D, InputMemoryShare?>? publish = null,
            (ID3D11Texture2D? Texture, InputMemoryShare? Memory, ID3D11UnorderedAccessView? View) publicationOutput = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            if (!D3D11SourceRgbReconstructionOptions.TryCreateDecodedGpuInput(plan,
                    out var options, out var reason))
            {
                throw new NotSupportedException($"The H1 GPU converter cannot execute this plan: {reason}.");
            }

            lock (lifecycleGate)
            {
                ObjectDisposedException.ThrowIf(disposed != 0, this);
                submissionOwner.VerifyAccess();
                cancellationToken.ThrowIfCancellationRequested();
                var queued = input as IQueuedDecodedGpuInput;
                using var ordered = queued?.BorrowForSubmission(device, submissionOwner.ImmediateContextIdentity);
                var actualInput = ordered ?? input;
                ValidateInput(plan, actualInput);
                RequireInputCapabilities(device, plan.Source.Storage);
                var result = ConvertLocked(plan, actualInput, timing, options, timeout,
                    cancellationToken, observeSubmissionState,
                    beforeDispatchForTests, afterDispatchForTests,
                    queued is null ? null : queued.ConfirmCopyCompletion, publish, publicationOutput);
                try
                {
                    queued?.ThrowIfCancellationRequested();
                    return result;
                }
                catch { result.Dispose(); throw; }
            }
        }

        private D3D11SourceRgbFrame ConvertLocked(
            SourceRgbReconstructionPlan plan,
            IDecodedGpuInput input,
            DecodedFrameTiming timing,
            D3D11SourceRgbReconstructionOptions options,
            TimeSpan timeout,
            CancellationToken cancellationToken,
            Action<D3D11SubmissionState>? observeSubmissionState,
            Action<ID3D11DeviceContext>? beforeDispatchForTests,
            Action<ID3D11DeviceContext>? afterDispatchForTests, Action? beforeCompletionWait,
            Action<ID3D11Texture2D, InputMemoryShare?>? publish,
            (ID3D11Texture2D? Texture, InputMemoryShare? Memory, ID3D11UnorderedAccessView? View) publicationOutput)
        {
            RequireFormat(device, Format.R32G32B32A32_Float,
                FormatSupport.Texture2D | FormatSupport.ShaderLoad | FormatSupport.TypedUnorderedAccessView, FormatSupport2.UnorderedAccessViewTypedStore);
            var (surfaceFormat, lumaFormat, chromaFormat, packingKind) = GetInputFormats(plan.Source.Storage);
            using var luma = device.CreateShaderResourceView(input.Texture,
                new ShaderResourceViewDescription(input.Texture,
                    ShaderResourceViewDimension.Texture2D,
                    lumaFormat, mipLevels: 1));
            using var chroma = chromaFormat == Format.Unknown ? null
                : device.CreateShaderResourceView(input.Texture,
                    new ShaderResourceViewDescription(input.Texture,
                        ShaderResourceViewDimension.Texture2D,
                        chromaFormat, mipLevels: 1));
            if (reuseOutput && outputBorrowed)
            {
                throw new InvalidOperationException("The previous cached Canonical frame is still borrowed.");
            }

            if (reuseOutput && reusableOutput is not null
                && (reusableOutput.Description.Width != input.Width || reusableOutput.Description.Height != input.Height || reusableOutput.Description.Format != (Format.R32G32B32A32_Float)))
            {
                reusableOutput.Dispose();
                reusableMemory?.Dispose();
                reusableMemory = null;
                reusableOutput = null;
            }
            var ownsOutput = publicationOutput.Texture is null;
            if (!ownsOutput && publish is null)
            {
                throw new ArgumentException("A shared output requires synchronous publication.", nameof(publish));
            }

            var memory = ownsOutput ? (reuseOutput ? reusableMemory : null) : publicationOutput.Memory;
            ID3D11Texture2D CreateOutput()
            {
                memory = InputMemoryShare.Own(InputResourceMemory.Reserve(submissionOwner.Capacity, checked((long)input.Width * input.Height * (16)), 0, "video-decoded-rgb-output"));
                ID3D11Texture2D created;
                try
                {
                    created = device.CreateTexture2D(new Texture2DDescription(
                    Format.R32G32B32A32_Float, input.Width, input.Height, mipLevels: 1,
                    bindFlags: BindFlags.ShaderResource | BindFlags.UnorderedAccess));
                    memory?.Commit();
                }
                catch { memory?.Dispose(); memory = null; throw; }
                Interlocked.Increment(ref outputTextureCreations);
                return created;
            }
            var output = publicationOutput.Texture ?? (reuseOutput ? reusableOutput ??= CreateOutput() : CreateOutput());
            if (reuseOutput && ownsOutput)
            {
                reusableMemory = memory;
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var activeShader = packingKind == 4 ? rgbShader : chroma is null ? packedShader : shader;
                var publishBeforeWait = publish is not null && beforeDispatchForTests is null && afterDispatchForTests is null
                    && activeShader.CanConstructNv12(input.Texture, luma, chroma, options, packingKind);
                void CompletePredecessors()
                {
                    // ブリッジの生成側コピーは、変換と同じデバイスキューに続けて積む。
                    // そのフェンスで受け手側のコピーとの順序を保証する。
                    if (publishBeforeWait)
                    {
                        publish!(output, memory);
                    }

                    beforeCompletionWait?.Invoke();
                }
                activeShader.ConvertAndWait(
                    submissionOwner, input.Texture, luma, chroma, output, input.Width, input.Height, options,
                    D3D11CpuPackedRgbToSourceRgbConverter.GetProgramIndex(plan), timeout,
                    observeSubmissionState ?? (static _ => { }), packingKind, beforeDispatchForTests, afterDispatchForTests, CompletePredecessors, memory, input.PhysicalMemory,
                    outputView: publicationOutput.View);
                cancellationToken.ThrowIfCancellationRequested();
                if (!publishBeforeWait)
                {
                    publish?.Invoke(output, memory);
                }

                if (!ownsOutput)
                {
                    return new D3D11SourceRgbFrame(output.QueryInterface<ID3D11Texture2D>(), input.Width, input.Height,
                        timing, memory: memory?.Share());
                }

                if (reuseOutput)
                {
                    // フレームは独立した COM 参照を所有する。
                    // 呼び出し側が公開を完了して借用を返すまで再使用しない。
                    var borrowed = output.QueryInterface<ID3D11Texture2D>();
                    outputBorrowed = true;
                    return new D3D11SourceRgbFrame(borrowed, input.Width, input.Height,
                        timing, () => { lock (lifecycleGate) { outputBorrowed = false; } }, memory?.Share());
                }
                return new D3D11SourceRgbFrame(output, input.Width, input.Height,
                    timing, memory: memory);
            }
            catch
            {
                if (ownsOutput)
                {
                    output.Dispose();
                    memory?.Dispose();
                    if (reuseOutput)
                    {
                        reusableMemory = null;
                    }

                    if (reuseOutput)
                    {
                        reusableOutput = null;
                    }
                }
                throw;
            }
        }

        private void ValidateInput(SourceRgbReconstructionPlan plan, IDecodedGpuInput input)
        {
            if (input.Width != plan.Source.Width || input.Height != plan.Source.Height
                || input.Subresource != 0)
            {
                throw new ArgumentException("The copied GPU input does not match the Canonical plan.", nameof(input));
            }

            var texture = input.Texture;
            var description = texture.Description;
            var (expectedFormat, _, _, _) = GetInputFormats(plan.Source.Storage);
            if (description.Format != expectedFormat
                || description.Width != input.Width || description.Height != input.Height
                || description.ArraySize != 1 || description.MipLevels != 1
                || description.SampleDescription.Count != 1
                || (description.BindFlags & BindFlags.ShaderResource) == 0)
            {
                throw new ArgumentException("The GPU input must be one shader-readable YUV subresource.", nameof(input));
            }

            using var dxgiResource = texture.QueryInterface<IDXGIResource>();
            using var dxgiDevice = dxgiResource.GetDevice<IDXGIDevice>();
            using var inputDevice = dxgiDevice.QueryInterface<ID3D11Device>();
            if (inputDevice.NativePointer != device.NativePointer)
            {
                throw new NotSupportedException("The H1 GPU input belongs to another D3D11 device.");
            }
        }

        private static void RequireCapabilities(ID3D11Device device)
        {
            if (device.FeatureLevel < Vortice.Direct3D.FeatureLevel.Level_11_0)
            {
                throw new NotSupportedException("H1 GPU conversion requires feature level 11_0.");
            }

            RequireFormat(device, Format.R32G32B32A32_Float,
                FormatSupport.Texture2D | FormatSupport.ShaderLoad | FormatSupport.TypedUnorderedAccessView,
                FormatSupport2.UnorderedAccessViewTypedStore);
        }

        private static void RequireInputCapabilities(ID3D11Device device, DecodedPixelStorage storage)
        {
            var (surfaceFormat, lumaFormat, chromaFormat, _) = GetInputFormats(storage);
            RequireFormat(device, surfaceFormat,
                FormatSupport.Texture2D, FormatSupport2.None);
            RequireFormat(device, lumaFormat,
                FormatSupport.Texture2D | FormatSupport.ShaderLoad, FormatSupport2.None);
            if (chromaFormat != Format.Unknown)
            {
                RequireFormat(device, chromaFormat,
                    FormatSupport.Texture2D | FormatSupport.ShaderLoad, FormatSupport2.None);
            }
        }

        private static (Format Surface, Format Luma, Format Chroma, float PackingKind)
            GetInputFormats(DecodedPixelStorage storage) => storage switch
            {
                DecodedPixelStorage.Nv12 => (Format.NV12, Format.R8_UNorm, Format.R8G8_UNorm, 0),
                DecodedPixelStorage.P010 => (Format.P010, Format.R16_UNorm, Format.R16G16_UNorm, 0),
                DecodedPixelStorage.P012 => (Format.P016, Format.R16_UNorm, Format.R16G16_UNorm, 0),
                DecodedPixelStorage.Yuy2 => (Format.YUY2, Format.R8G8B8A8_UNorm, Format.Unknown, 1),
                DecodedPixelStorage.Y210 => (Format.Y210, Format.R16G16B16A16_UNorm, Format.Unknown, 1),
                DecodedPixelStorage.Y212 => (Format.Y216, Format.R16G16B16A16_UNorm, Format.Unknown, 1),
                DecodedPixelStorage.Ayuv => (Format.AYUV, Format.R8G8B8A8_UNorm, Format.Unknown, 2),
                DecodedPixelStorage.Y410 => (Format.Y410, Format.R10G10B10A2_UNorm, Format.Unknown, 3),
                DecodedPixelStorage.Y412 => (Format.Y416, Format.R16G16B16A16_UNorm, Format.Unknown, 3),
                DecodedPixelStorage.Bgra => (Format.B8G8R8A8_UNorm, Format.B8G8R8A8_UNorm, Format.Unknown, 4),
                DecodedPixelStorage.Rgba => (Format.R8G8B8A8_UNorm, Format.R8G8B8A8_UNorm, Format.Unknown, 4),
                DecodedPixelStorage.X2Bgr10Le => (Format.R10G10B10A2_UNorm,
                    Format.R10G10B10A2_UNorm, Format.Unknown, 4),
                _ => throw new NotSupportedException("The decoded GPU YUV storage is unsupported."),
            };

        private static void RequireFormat(ID3D11Device device, Format format,
            FormatSupport required, FormatSupport2 required2)
        {
            var actual = device.CheckFormatSupport(format);
            if ((actual & required) != required)
            {
                throw new NotSupportedException($"H1 requires {format} support 0x{(int)required:X}; actual 0x{(int)actual:X}.");
            }

            if (required2 != FormatSupport2.None)
            {
                var actual2 = device.CheckFeatureFormatSupport2(format);
                if ((actual2 & required2) != required2)
                {
                    throw new NotSupportedException(
                        $"H1 requires {format} support2 0x{(int)required2:X}; actual 0x{(int)actual2:X}.");
                }
            }
        }

        public void Dispose()
        {
            lock (lifecycleGate)
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                {
                    return;
                }

                var output = reusableOutput;
                reusableOutput = null;
                try
                {
                    D3D11ColorEncodingDispatch.DisposeAll(() => { try { if (output is not null) { BeforeOutputReturnForTests?.Invoke(output); output.Dispose(); } } catch { reusableMemory?.Isolate(); if (output is { NativePointer: not 0 }) { NativeResourceIsolation.Retain([output]); } throw; } },
                    rgbShader.Dispose, packedShader.Dispose, shader.Dispose);
                }
                finally { reusableMemory?.Dispose(); reusableMemory = null; }
            }
        }
    }
}
