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
        private readonly ID3D11Device device;
        private readonly D3D11DeviceSubmissionOwner submissionOwner;
        private D3D11DecodedInputToSourceRgbShader? shader;
        private D3D11DecodedInputToSourceRgbShader? packedShader;
        private D3D11DecodedInputToSourceRgbShader? rgbShader;
        private readonly object lifecycleGate = new();
        private int disposed;
        private readonly bool reuseOutput;
        private readonly D3D11ColorEncodingDispatch.SharedShaders? sharedShaders;
        private ID3D11Texture2D? reusableOutput;
        private InputMemoryShare? reusableMemory;
        private bool outputBorrowed;
        private static long outputTextureCreations;
        internal static long OutputTextureCreations => Interlocked.Read(ref outputTextureCreations);
        internal static Action<ID3D11Texture2D>? BeforeOutputReturnForTests;

        internal D3D11DecodedInputToSourceRgbConverter(D3D11DeviceSubmissionOwner submissionOwner)
            : this(submissionOwner, false) { }

        internal D3D11DecodedInputToSourceRgbConverter(D3D11DeviceSubmissionOwner submissionOwner, bool reuseResources,
            D3D11ColorEncodingDispatch.SharedShaders? sharedShaders = null)
        {
            reuseOutput = reuseResources;
            this.sharedShaders = sharedShaders;
            this.submissionOwner = submissionOwner ?? throw new ArgumentNullException(nameof(submissionOwner));
            submissionOwner.VerifyAccess();
            device = submissionOwner.Device;
            RequireCapabilities(device);
        }

        internal D3D11SourceRgbFrame ConvertAndWait(
            SourceRgbReconstructionPlan plan,
            D3D11SourceRgbReconstructionOptions options,
            IDecodedGpuInput input,
            DecodedFrameTiming timing,
            D3D11CompletionBudget timeout,
            CancellationToken cancellationToken = default,
            Action<D3D11SubmissionState>? observeSubmissionState = null,
            Action<ID3D11DeviceContext>? beforeDispatchForTests = null,
            Action<ID3D11DeviceContext>? afterDispatchForTests = null,
            Action<ID3D11Texture2D, InputMemoryShare?>? publish = null,
            (ID3D11Texture2D? Texture, InputMemoryShare? Memory, ID3D11UnorderedAccessView? View) publicationOutput = default)
            => ConvertCore(plan, options, input, timing, timeout, cancellationToken, observeSubmissionState,
                beforeDispatchForTests, afterDispatchForTests, publish, publicationOutput, validatedOutput: null)!;

        // 公開面は呼び出し元が借用中なので、完了後にテクスチャの所有参照を作り直す必要はない。
        internal void ConvertIntoPublication(
            SourceRgbReconstructionPlan plan,
            D3D11SourceRgbReconstructionOptions options,
            IDecodedGpuInput input, D3D11CompletionBudget timeout,
            D3D11ColorEncodingDispatch.ValidatedOutput output,
            Action<D3D11SubmissionState> observeSubmissionState,
            Func<D3D11PendingCanonicalCompletion, bool>? enqueuePublication = null, CancellationToken cancellationToken = default)
            => ConvertCore(plan, options, input, default, timeout, cancellationToken, observeSubmissionState,
                beforeDispatchForTests: null, afterDispatchForTests: null, publish: null,
                publicationOutput: (output.Texture, output.Memory, output.View), validatedOutput: output,
                enqueuePublication: enqueuePublication);

        private D3D11SourceRgbFrame? ConvertCore(
            SourceRgbReconstructionPlan plan,
            D3D11SourceRgbReconstructionOptions options,
            IDecodedGpuInput input, DecodedFrameTiming timing, D3D11CompletionBudget timeout, CancellationToken cancellationToken,
            Action<D3D11SubmissionState>? observeSubmissionState,
            Action<ID3D11DeviceContext>? beforeDispatchForTests, Action<ID3D11DeviceContext>? afterDispatchForTests,
            Action<ID3D11Texture2D, InputMemoryShare?>? publish,
            (ID3D11Texture2D? Texture, InputMemoryShare? Memory, ID3D11UnorderedAccessView? View) publicationOutput,
            D3D11ColorEncodingDispatch.ValidatedOutput? validatedOutput,
            Func<D3D11PendingCanonicalCompletion, bool>? enqueuePublication = null)
        {
            ArgumentNullException.ThrowIfNull(input);
            lock (lifecycleGate)
            {
                ObjectDisposedException.ThrowIf(disposed != 0, this);
                submissionOwner.VerifyAccess();
                cancellationToken.ThrowIfCancellationRequested();
                if (options != D3D11SourceRgbReconstructionOptions.Create(plan))
                {
                    throw new ArgumentException("The constants do not match the integer reconstruction plan.", nameof(options));
                }

                var queued = input as IQueuedDecodedGpuInput;
                var queueIdentity = submissionOwner.ImmediateContextIdentity;
                D3D11CompletionBudget? budget = timeout;
                using var ordered = queued?.BorrowForSubmission(device, queueIdentity, ref budget, cancellationToken);
                var actualInput = ordered ?? input;
                if (actualInput.Width != plan.Source.Width || actualInput.Height != plan.Source.Height
                    || actualInput.Subresource != 0)
                {
                    throw new ArgumentException("The copied GPU input does not match the Canonical plan.", nameof(input));
                }

                Func<D3D11PendingCanonicalCompletion, Func<bool>?>? prepareCompletion = null;
                if (queued is not null || enqueuePublication is not null)
                {
                    prepareCompletion = pending =>
                    {
                        // 同期待機、共有公開、途中失敗のどの経路でも、変換が読んだ面に完了値を結び付ける。
                        if (queued is not null)
                        {
                            pending.RetainInputCopy(queued, actualInput.Texture);
                        }

                        return enqueuePublication is null ? null : () => enqueuePublication(pending);
                    };
                }
                var result = ConvertLocked(plan, actualInput, timing, options, budget ?? timeout,
                    cancellationToken, observeSubmissionState,
                    beforeDispatchForTests, afterDispatchForTests,
                    publish, publicationOutput, validatedOutput, prepareCompletion);
                try
                {
                    queued?.ThrowIfCancellationRequested();
                    return result;
                }
                catch { result?.Dispose(); throw; }
            }
        }

        private D3D11SourceRgbFrame? ConvertLocked(
            SourceRgbReconstructionPlan plan,
            IDecodedGpuInput input,
            DecodedFrameTiming timing,
            D3D11SourceRgbReconstructionOptions options,
            D3D11CompletionBudget timeout,
            CancellationToken cancellationToken,
            Action<D3D11SubmissionState>? observeSubmissionState,
            Action<ID3D11DeviceContext>? beforeDispatchForTests,
            Action<ID3D11DeviceContext>? afterDispatchForTests,
            Action<ID3D11Texture2D, InputMemoryShare?>? publish,
            (ID3D11Texture2D? Texture, InputMemoryShare? Memory, ID3D11UnorderedAccessView? View) publicationOutput,
            D3D11ColorEncodingDispatch.ValidatedOutput? validatedOutput,
            Func<D3D11PendingCanonicalCompletion, Func<bool>?>? prepareCompletion)
        {
            var publishAfterProducerCompletion = validatedOutput is not null;
            var surfaceFormat = GetInputFormat(plan.Source.Storage);
            var (lumaFormat, chromaFormat) = DecodedGpuSurfaceViews.GetFormats(surfaceFormat);
            var cachedViews = input.SurfaceViews;
            if (cachedViews is { } cached)
            {
                if (!cached.Matches(device, input.Texture, surfaceFormat, input.Width, input.Height))
                {
                    throw new ArgumentException("The cached shader views do not match the selected GPU input.", nameof(input));
                }
            }
            else
            {
                RequireInputCapabilities(device, surfaceFormat, lumaFormat, chromaFormat);
                DecodedGpuSurfaceViews.ValidateTexture(device, input.Texture, surfaceFormat, input.Width, input.Height);
            }

            using var createdLuma = cachedViews is not null ? null : device.CreateShaderResourceView(input.Texture,
                new ShaderResourceViewDescription(input.Texture,
                    ShaderResourceViewDimension.Texture2D,
                    lumaFormat, mipLevels: 1));
            using var createdChroma = cachedViews is not null || chromaFormat == Format.Unknown ? null
                : device.CreateShaderResourceView(input.Texture,
                    new ShaderResourceViewDescription(input.Texture,
                        ShaderResourceViewDimension.Texture2D,
                        chromaFormat, mipLevels: 1));
            var views = cachedViews ?? DecodedGpuSurfaceViews.Create(device, input.Texture, surfaceFormat,
                input.Width, input.Height, createdLuma!, createdChroma);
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
            if (!ownsOutput && publish is null && !publishAfterProducerCompletion)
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
                // 入力形式が確定してから、その経路で使う定数バッファと変換資源だけを確保する。
                var construction = plan.IntegerConstruction;
                var activeShader = construction.Layout switch
                {
                    IntegerSourceRgbLayout.PackedRgb => rgbShader ??= new(device, construction, reuseOutput,
                        submissionOwner.Capacity, sharedShaders),
                    IntegerSourceRgbLayout.PackedYuv => packedShader ??= new(device, construction, reuseOutput,
                        submissionOwner.Capacity, sharedShaders),
                    IntegerSourceRgbLayout.SemiPlanarYuv => shader ??= new(device, construction, reuseOutput,
                        submissionOwner.Capacity, sharedShaders),
                    _ => throw new NotSupportedException("The integer layout is unavailable for a D3D11VA surface."),
                };
                var validatePixels = D3D11DecodedInputToSourceRgbShader.PixelValidationEnabled
                    || beforeDispatchForTests is not null || afterDispatchForTests is not null;
                var publishBeforeWait = !publishAfterProducerCompletion && publish is not null
                    && !validatePixels;
                // ブリッジの生成側コピーを変換の直後に積み、受け手側のコピーとの順序をフェンスで保証する。
                Action? publishOnProducer = publishBeforeWait ? () => publish!(output, memory) : null;
                activeShader.ConvertAndWait(
                    submissionOwner, input.Texture, views, output, input.Width, input.Height, options,
                    timeout,
                    observeSubmissionState ?? (static _ => { }), beforeDispatchForTests, afterDispatchForTests,
                    publishOnProducer, memory, input.PhysicalMemory,
                    outputView: publicationOutput.View, validatePixels: validatePixels, validatedOutput: validatedOutput,
                    prepareCompletion: prepareCompletion, cancellationToken: cancellationToken);
                if (validatedOutput is not null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return null;
                }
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

        private static void RequireCapabilities(ID3D11Device device)
        {
            if (device.FeatureLevel < Vortice.Direct3D.FeatureLevel.Level_11_0)
            {
                throw new NotSupportedException("Decoded GPU conversion requires feature level 11_0.");
            }

            RequireFormat(device, Format.R32G32B32A32_Float,
                FormatSupport.Texture2D | FormatSupport.ShaderLoad | FormatSupport.TypedUnorderedAccessView,
                FormatSupport2.UnorderedAccessViewTypedStore);
        }

        private static void RequireInputCapabilities(ID3D11Device device, Format surfaceFormat, Format lumaFormat, Format chromaFormat)
        {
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

        private static Format GetInputFormat(DecodedPixelStorage storage) => storage switch
        {
            DecodedPixelStorage.Nv12 => Format.NV12,
            DecodedPixelStorage.P010 => Format.P010,
            DecodedPixelStorage.P012 => Format.P016,
            DecodedPixelStorage.Yuy2 => Format.YUY2,
            DecodedPixelStorage.Y210 => Format.Y210,
            DecodedPixelStorage.Y212 => Format.Y216,
            DecodedPixelStorage.Ayuv => Format.AYUV,
            DecodedPixelStorage.Y410 => Format.Y410,
            DecodedPixelStorage.Y412 => Format.Y416,
            DecodedPixelStorage.Bgra => Format.B8G8R8A8_UNorm,
            DecodedPixelStorage.Rgba => Format.R8G8B8A8_UNorm,
            DecodedPixelStorage.X2Bgr10Le => Format.R10G10B10A2_UNorm,
            _ => throw new NotSupportedException("The decoded GPU YUV storage is unsupported."),
        };

        private static void RequireFormat(ID3D11Device device, Format format,
            FormatSupport required, FormatSupport2 required2)
        {
            var actual = device.CheckFormatSupport(format);
            if ((actual & required) != required)
            {
                throw new NotSupportedException($"Decoded GPU conversion requires {format} support 0x{(int)required:X}; actual 0x{(int)actual:X}.");
            }

            if (required2 != FormatSupport2.None)
            {
                var actual2 = device.CheckFeatureFormatSupport2(format);
                if ((actual2 & required2) != required2)
                {
                    throw new NotSupportedException(
                        $"Decoded GPU conversion requires {format} support2 0x{(int)required2:X}; actual 0x{(int)actual2:X}.");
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
                    () => rgbShader?.Dispose(), () => packedShader?.Dispose(), () => shader?.Dispose());
                }
                finally { reusableMemory?.Dispose(); reusableMemory = null; }
            }
        }
    }
}
