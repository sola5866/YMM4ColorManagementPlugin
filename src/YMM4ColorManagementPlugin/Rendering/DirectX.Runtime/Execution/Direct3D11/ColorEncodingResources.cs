using System.Numerics;
using YMM4ColorManagementPlugin.PluginApi.Color;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11
{
    /// <summary>
    /// 独立したシェーダー・テーブルの参照と専用の D3D 状態です。セッションが上限付きスロット内に保持し、
    /// 生成側と消費側の両方の完了を確認してから通常の破棄を行います。全体キャッシュ、画素、
    /// 供給側への紐付け、プロジェクト状態、色の処理方針はそれぞれの所有者が管理します。
    /// </summary>
    internal sealed class ColorEncodingResources : IDisposable
    {
        internal readonly record struct ExecutionOptions(
            ColorEncodingDirection Direction,
            bool Identity = false,
            bool ValidationOnly = false,
            bool NormalizeTransparentAlpha = false,
            bool DrawingScan = false,
            NumericPixelPolicy NumericPolicy = NumericPixelPolicy.Strict,
            bool InlineRecovery = false,
            ColorEncodingNumericStorage NumericStorage = ColorEncodingNumericStorage.Legacy16);

        private ColorEncodingKernel? kernel;
        private IDisposable? immutableUse;
        private ID3D11Buffer? constants;
        private ID3D11ShaderResourceView? sourceCurve, targetCurve;
        private IResourceMemoryAllocation? workingMemory;
        private ID3DDeviceContextState? state;
        private ID3DDeviceContextState? previousState;
        private ID3D11DeviceContext1? validatedContext;
        private nint deviceIdentity;
        private bool stateEntered, closed;
        private Action<ComObject> release = value => value.Dispose();
        internal Action? BeforeStateRestoreForTests
        {
            get; set;
        }
        internal int ContextInspectionCountForTests
        {
            get; private set;
        }
        internal ColorEncodingExecutionKey CacheKey { get; private set; } = null!;
        internal bool HasInitialDecode
        {
            get; private set;
        }
        internal bool HasStagedValidation
        {
            get; private set;
        }
        internal bool ValidationOnly
        {
            get; private set;
        }
        internal bool NormalizeTransparentAlpha
        {
            get; private set;
        }
        internal bool DrawingScan
        {
            get; private set;
        }
        internal bool GeneratesFinitePixels
        {
            get; private set;
        }
        internal bool CollectsNumericFlags
        {
            get; private set;
        }
        internal bool UsesDirectDrawing
        {
            get; private set;
        }
        internal bool AcceptsPackedRgb { get; private set; }
        internal NumericPixelPolicy NumericPolicy
        {
            get; private set;
        }
        internal ColorEncodingNumericStorage NumericStorage
        {
            get; private set;
        }
        internal bool HasPrivateStateForTests => state is not null;
        internal nint StatePointerForTests => state?.NativePointer ?? 0;
        internal ID3D11ComputeShader Shader => !closed ? kernel!.Shader : throw new ObjectDisposedException(nameof(ColorEncodingResources));
        internal ID3D11Buffer? Constants => !closed ? constants : throw new ObjectDisposedException(nameof(ColorEncodingResources));
        internal ID3D11ShaderResourceView? TableView => !closed ? sourceCurve ?? kernel?.TableView : throw new ObjectDisposedException(nameof(ColorEncodingResources));
        internal ID3D11ShaderResourceView? TargetCurve => !closed ? targetCurve : throw new ObjectDisposedException(nameof(ColorEncodingResources));
        internal ID3D11ShaderResourceView? ToneLutView => !closed ? kernel?.ToneLutView : throw new ObjectDisposedException(nameof(ColorEncodingResources));
        internal ID3D11SamplerState? ToneLutSampler => !closed ? kernel?.ToneLutSampler : throw new ObjectDisposedException(nameof(ColorEncodingResources));

        internal static ColorEncodingResources Create(ID3D11Device1 device, long deviceGeneration,
            GpuEncodingProgram program, ColorEncodingDirection direction, bool identity = false,
            Action<string>? initializationProbe = null, Action<ComObject>? releaseForTests = null, string? computeSourceForTests = null, bool validationOnly = false, bool normalizeTransparentAlpha = false, bool drawingScan = false, NumericPixelPolicy numericPolicy = NumericPixelPolicy.Strict, bool inlineRecovery = false,
            ColorEncodingNumericStorage numericStorage = ColorEncodingNumericStorage.Legacy16, PreparedExecution? prepared = null, DirectXFrameIdentityOwner? immutableOwner = null)
        {
            ArgumentNullException.ThrowIfNull(device);
            ArgumentNullException.ThrowIfNull(program);
            if (validationOnly && (!identity || program.HasStagedValidation))
            {
                throw new ArgumentException("Validation-only requires an identity program.");
            }

            if (inlineRecovery && (validationOnly || numericPolicy != NumericPixelPolicy.StandardCompatible || computeSourceForTests is not null))
            {
                throw new ArgumentException("Finite construction requires the generated materialized Compatible shader.");
            }

            if (deviceGeneration <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(deviceGeneration));
            }

            if (device.FeatureLevel < FeatureLevel.Level_11_0)
            {
                throw new NotSupportedException("color-encoding-feature-level");
            }

            RequireFormat(device, numericStorage == ColorEncodingNumericStorage.Rgb32 ? Format.R32G32B32A32_Float : Format.R16G16B16A16_Float, FormatSupport.Texture2D | FormatSupport.ShaderLoad | FormatSupport.TypedUnorderedAccessView);
            if (numericStorage != ColorEncodingNumericStorage.Rgb32 || computeSourceForTests is not null)
            {
                RequireFormat(device, Format.R32_UInt, FormatSupport.Texture2D | FormatSupport.TypedUnorderedAccessView);
            }

            if (program.TableLayout is not null)
            {
                RequireFormat(device, Format.R32G32B32A32_Float, FormatSupport.Texture2D | FormatSupport.ShaderLoad);
            }

            var owner = new ColorEncodingResources();
            owner.deviceIdentity = device.NativePointer;
            owner.HasStagedValidation = program.HasStagedValidation;
            owner.HasInitialDecode = program.InitialDecoder is not null;
            owner.ValidationOnly = validationOnly;
            owner.NormalizeTransparentAlpha = normalizeTransparentAlpha;
            owner.DrawingScan = drawingScan;
            owner.NumericPolicy = numericPolicy;
            owner.NumericStorage = numericStorage;
            owner.GeneratesFinitePixels = inlineRecovery && numericStorage != ColorEncodingNumericStorage.Rgb32;
            owner.UsesDirectDrawing = inlineRecovery && drawingScan;
            owner.AcceptsPackedRgb = program.PublicPixels is not null;
            owner.CollectsNumericFlags = !inlineRecovery && (numericStorage != ColorEncodingNumericStorage.Rgb32 || computeSourceForTests is not null);
            var rgbDrawing = drawingScan && inlineRecovery && numericStorage == ColorEncodingNumericStorage.Rgb32 && ColorEncodingConversionProgram.CanDraw(program);
            if (drawingScan && !rgbDrawing && (!normalizeTransparentAlpha || validationOnly || program.TableLayout is not null || program.HasStagedValidation))
            {
                throw new ArgumentException("Invalid drawing scan contract.");
            }

            if (releaseForTests is not null)
            {
                owner.release = releaseForTests;
            }

            try
            {
                var options = new ExecutionOptions(direction, identity, validationOnly, normalizeTransparentAlpha, drawingScan, numericPolicy, inlineRecovery, numericStorage);
                prepared ??= PrepareExecution(device, deviceGeneration, program, options, computeSourceForTests);
                if (!ReferenceEquals(prepared.Program, program) || prepared.Key.Device != device.NativePointer || prepared.Key.Generation != deviceGeneration
                    || prepared.Key.Options != options || computeSourceForTests is not null && prepared.Key.Source != computeSourceForTests)
                {
                    throw new ArgumentException("Encoding preparation belongs to another execution.");
                }

                if (!inlineRecovery || !drawingScan)
                {
                    owner.kernel = immutableOwner is null ? ColorEncodingKernel.Create(device, prepared, initializationProbe, releaseForTests)
                        : immutableOwner.AcquireEncodingKernel(device, deviceGeneration, prepared, out owner.immutableUse, releaseForTests);
                    if (immutableOwner is not null)
                    {
                        initializationProbe?.Invoke("shader");
                    }
                    owner.CreateWorkingInputs(device, immutableOwner, prepared.Key, initializationProbe);
                }
                else
                {
                    initializationProbe?.Invoke("shader");
                }

                if (!(inlineRecovery && drawingScan))
                {
                    var flags = device.CreationFlags.HasFlag(DeviceCreationFlags.Singlethreaded)
                        ? CreateDeviceContextStateFlags.Singlethreaded : CreateDeviceContextStateFlags.None;
                    owner.state = device.CreateDeviceContextState<ID3D11Device1>(flags, [FeatureLevel.Level_11_0], out _);
                    initializationProbe?.Invoke("state");
                }
                owner.CacheKey = prepared.Key;
                return owner;
            }
            catch (Exception initializationFailure)
            {
                // GPU コマンドはまだ送信していない。一つの解放に失敗しても取得済み資源すべての解放を試み、
                // 元の失敗と解放の失敗を保持し、解放されていないラッパーを既存の隔離先に引き渡す。
                try
                {
                    owner.Dispose();
                }
                catch (Exception cleanupFailure)
                {
                    var live = owner.GetNativeForIsolation();
                    if (live.Length != 0)
                    {
                        NativeResourceIsolation.Retain(live);
                    }

                    owner.DetachAfterIsolation();
                    throw new AggregateException(initializationFailure, cleanupFailure);
                }
                throw;
            }
        }

        // 同じ計算シェーダーを使う複数のスロットが、それぞれ異なる係数と区間表を同時に保持できる。
        private void CreateWorkingInputs(ID3D11Device1 device, DirectXFrameIdentityOwner? identity,
            ColorEncodingExecutionKey key, Action<string>? probe)
        {
            var source = key.Curves?.Source;
            var target = key.Curves?.Target;
            var constantBytes = checked(key.Constants.Length * 16);
            var bytes = checked(constantBytes + (source?.Texels.Length ?? 0) + (target?.Texels.Length ?? 0));
            if (bytes == 0)
            {
                return;
            }

            workingMemory = DirectXResourceMemory.Reserve(DirectXResourceMemory.For(device, identity), bytes, 0, "working-color-inputs");
            if (constantBytes != 0)
            {
                constants = device.CreateBuffer<Vector4>(key.Constants,
                    new BufferDescription(constantBytes, BindFlags.ConstantBuffer, ResourceUsage.Immutable));
                probe?.Invoke("working-constants");
            }
            if (source is not null)
            {
                sourceCurve = CreateCurveView(device, source);
                probe?.Invoke("working-source-curve");
            }
            if (target is not null)
            {
                targetCurve = CreateCurveView(device, target);
                probe?.Invoke("working-target-curve");
            }
            workingMemory?.Commit();
        }

        private static unsafe ID3D11ShaderResourceView CreateCurveView(ID3D11Device device, FixedGraphCurveTable curve)
        {
            if (curve.Count <= 0 || curve.Texels.Length != checked(curve.Count * 16))
            {
                throw new ArgumentException("Invalid working curve texture.", nameof(curve));
            }
            fixed (byte* texels = curve.Texels)
            {
                // ビューがテクスチャへの参照を保持する。区間ごとに 1 画素を Load で参照する。
                using var texture = device.CreateTexture2D(new Texture2DDescription(Format.R32G32B32A32_Float,
                    curve.Count, 1, mipLevels: 1, bindFlags: BindFlags.ShaderResource, usage: ResourceUsage.Immutable),
                    [new SubresourceData((nint)texels, curve.Texels.Length)]);
                return device.CreateShaderResourceView(texture);
            }
        }

        private static void RequireFormat(ID3D11Device device, Format format, FormatSupport required)
        {
            if ((device.CheckFormatSupport(format) & required) != required)
            {
                throw new NotSupportedException("color-encoding-format-" + format);
            }
        }

        internal sealed class PreparedExecution(GpuEncodingProgram program, ColorEncodingExecutionKey key, CompiledComputeShader? compute)
        {
            internal GpuEncodingProgram Program { get; } = program;
            internal ColorEncodingExecutionKey Key { get; } = key;
            internal CompiledComputeShader? Compute { get; } = compute;
        }
        internal static PreparedExecution PrepareExecution(ID3D11Device1 device, long generation, GpuEncodingProgram program,
            ExecutionOptions options, string? sourceOverride = null)
        {
            if (options.ValidationOnly && (!options.Identity || program.HasStagedValidation))
            {
                throw new ArgumentException("Validation-only requires an identity program.");
            }

            if (options.InlineRecovery && (options.ValidationOnly || options.NumericPolicy != NumericPixelPolicy.StandardCompatible))
            {
                throw new ArgumentException("Invalid finite construction strategy.");
            }
            // 再構築したプログラムが同じ数値シェーダーの資源を再利用する場合も、
            // ソースの生成で変換方向と逆変換の対応状況を検証する。
            var working = sourceOverride is null ? PrepareWorkingTransfer(program, options) : null;
            var drawing = options.DrawingScan ? DrawingSource(program, options, working) : null;
            var source = sourceOverride ?? (options.DrawingScan ? null : working?.ComputeSource) ?? Source(program, options, drawing);
            CompiledComputeShader? compute = null;
            if (options.InlineRecovery && options.DrawingScan)
            {
                EncodingShaderCompiler.PrepareDrawingSource(drawing!, true);
            }
            else
            {
                compute = EncodingShaderCompiler.PrepareSource(source);
            }

            return new(program, new(program, source, drawing, options, device.NativePointer, generation, working), compute);
        }

        private static WorkingTransfer? PrepareWorkingTransfer(GpuEncodingProgram program, ExecutionOptions options)
        {
            if (options is not { Direction: ColorEncodingDirection.Encode, NumericStorage: ColorEncodingNumericStorage.Rgb32,
                NumericPolicy: NumericPixelPolicy.StandardCompatible, Identity: false, ValidationOnly: false,
                NormalizeTransparentAlpha: false } || options.DrawingScan && !options.InlineRecovery || !WorkingTransfer.CanConvert(program))
            {
                return null;
            }

            return WorkingTransfer.ForConversion(program);
        }

        private static string DrawingSource(GpuEncodingProgram program, ExecutionOptions options, WorkingTransfer? working)
            => working?.PixelSource ?? ColorEncodingGpuProgramBuilder.BuildOrdinaryPixelStage(
                program, options.Direction, options.InlineRecovery, options.NumericStorage);

        // CPU 上の準備と実行時で同じソースの種類を共有する。デバイスとフレームは呼び出し側が管理する。
        internal static void PrepareBytecode(GpuEncodingProgram program, ColorEncodingDirection direction, bool identity = false,
            bool validationOnly = false, bool normalizeTransparentAlpha = false, bool drawingScan = false,
            NumericPixelPolicy numericPolicy = NumericPixelPolicy.Strict, bool inlineRecovery = false, CancellationToken cancellation = default,
            ColorEncodingNumericStorage numericStorage = ColorEncodingNumericStorage.Legacy16)
        {
            var options = new ExecutionOptions(direction, identity, validationOnly, normalizeTransparentAlpha,
                drawingScan, numericPolicy, inlineRecovery, numericStorage);
            var working = PrepareWorkingTransfer(program, options);
            if (drawingScan)
            {
                EncodingShaderCompiler.PrepareDrawingSource(DrawingSource(program, options, working), inlineRecovery, cancellation);
            }

            if (!inlineRecovery || !drawingScan)
            {
                var source = working?.ComputeSource ?? Source(program, options);
                EncodingShaderCompiler.PrepareSource(source, cancellation);
            }
        }

        private static string Source(GpuEncodingProgram program, ExecutionOptions options, string? drawingSource = null)
        {
            var (direction, identity, validationOnly, normalizeTransparentAlpha, drawingScan, policy, inlineRecovery, numericStorage) = options;
            if (!Enum.IsDefined(numericStorage))
            {
                throw new ArgumentOutOfRangeException(nameof(numericStorage));
            }

            // 全成分をそのまま運ぶ FP32 コピーは、入力色や Strict / StandardCompatible の選択に依存しない。
            if (numericStorage == ColorEncodingNumericStorage.Rgb32 && identity && !validationOnly && !normalizeTransparentAlpha &&
                !drawingScan && !program.HasStagedValidation && program.TableLayout is null && !program.Plan.Transfer.RejectOutsideDomain)
            {
                return FixedComputeSources.CanonicalRgbCopy;
            }

            if (numericStorage != ColorEncodingNumericStorage.Legacy16)
            {
                if (drawingScan && inlineRecovery && policy == NumericPixelPolicy.StandardCompatible && !identity && !validationOnly && !normalizeTransparentAlpha
                    && numericStorage == ColorEncodingNumericStorage.Rgb32 && ColorEncodingConversionProgram.CanDraw(program))
                {
                    return (drawingSource ?? ColorEncodingGpuProgramBuilder.BuildOrdinaryPixelStage(program, direction, true, numericStorage)) + "\n// finite-rgb-drawing-direct-v1";
                }

                if (drawingScan || normalizeTransparentAlpha || inlineRecovery && numericStorage != ColorEncodingNumericStorage.Rgb32)
                {
                    throw new NotSupportedException("rgb-storage-drawing-strategy");
                }

                if (inlineRecovery)
                {
                    return ColorEncodingGpuProgramBuilder.BuildFiniteComputeShader(program, direction, identity, false, numericStorage);
                }

                return (validationOnly ? ColorEncodingGpuProgramBuilder.BuildValidationShader(program, policy, numericStorage)
                    : ColorEncodingGpuProgramBuilder.BuildComputeShader(program, direction, identity, policy, numericStorage)) + "\n// rgb-storage:" + numericStorage;
            }
            return inlineRecovery
                ? drawingScan ? (drawingSource ?? ColorEncodingGpuProgramBuilder.BuildOrdinaryPixelStage(program, direction, true)) + "\n// finite-drawing-direct-v1"
                    : ColorEncodingGpuProgramBuilder.BuildFiniteComputeShader(program, direction, identity, normalizeTransparentAlpha)
                : drawingScan ? FixedComputeSources.DrawingScanShader
                    : normalizeTransparentAlpha ? ColorEncodingGpuProgramBuilder.BuildOrdinaryShader(program, direction, identity, validationOnly, policy)
                    : validationOnly ? ColorEncodingGpuProgramBuilder.BuildValidationShader(program, policy)
                    : ColorEncodingGpuProgramBuilder.BuildComputeShader(program, direction, identity, policy);
        }

        internal void RequireReusable()
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (stateEntered)
            {
                throw new InvalidOperationException("color-encoding-state-completion-unknown");
            }
        }

        // 呼び出し側はネイティブファクトリーとセッションのロックを保持する。このスコープは D2D の出力バインドを
        // 含む D3D 状態を変更し、準備やディスパッチに失敗した場合も復元する。
        internal IDisposable EnterState(ID3D11DeviceContext1 context)
        {
            if (closed)
            {
                throw new ObjectDisposedException(nameof(ColorEncodingResources));
            }

            if (UsesDirectDrawing)
            {
                throw new InvalidOperationException("finite-drawing-does-not-use-compute-state");
            }

            if (stateEntered)
            {
                throw new InvalidOperationException("color-encoding-state-already-entered");
            }

            if (context.NativePointer == 0)
            {
                throw new ObjectDisposedException(nameof(context));
            }

            if (validatedContext is null || validatedContext.NativePointer != context.NativePointer)
            {
                // 最初のコンテキストを独立した参照で保持し、ポインターの再利用を防ぐ。
                // 別のコンテキストについてもデバイスを検証するが、最初の参照は置き換えない。
                ContextInspectionCountForTests++;
                // DeviceChild は getter のラッパーをキャッシュする。このコードが破棄するのは独立した QueryInterface 参照だけ。
                using var contextDevice1 = context.Device.QueryInterface<ID3D11Device1>();
                if (contextDevice1.NativePointer != deviceIdentity)
                {
                    throw new InvalidOperationException("color-encoding-device-mismatch");
                }

                validatedContext ??= context.QueryInterface<ID3D11DeviceContext1>();
            }
            var scope = new StateScope(this, context);
            stateEntered = true;
            previousState = context.SwapDeviceContextState(state!);
            return scope;
        }
        private sealed class StateScope(ColorEncodingResources owner, ID3D11DeviceContext1 context) : IDisposable
        {
            private bool disposed;
            public void Dispose()
            {
                if (disposed)
                {
                    return;
                }
                // 失敗した場合に既存の状態と所有者の全フィールドを保持し、セッションがネイティブ資源を隔離できるようにする。
                owner.BeforeStateRestoreForTests?.Invoke();
                using var displaced = context.SwapDeviceContextState(owner.previousState!);
                owner.previousState!.Dispose();
                owner.previousState = null;
                owner.stateEntered = false;
                disposed = true;
            }
        }

        internal ComObject[] GetNativeForIsolation() => new ComObject?[] { state, previousState, validatedContext, targetCurve, sourceCurve, constants }
            .Where(value => value is { NativePointer: not 0 }).Cast<ComObject>().Concat(kernel?.NativeReferences() ?? []).ToArray();
        internal void IsolateMemory()
        {
            workingMemory?.Isolate();
            kernel?.IsolateMemory();
        }
        internal void DetachAfterIsolation()
        {
            workingMemory?.Isolate();
            workingMemory = null;
            constants = null;
            sourceCurve = null;
            targetCurve = null;
            kernel?.DetachAfterIsolation();
            kernel = null;
            closed = true;
            state = null;
            previousState = null;
            validatedContext = null;
            immutableUse?.Dispose();
            immutableUse = null;
        }
        public void Dispose()
        {
            if (closed)
            {
                return;
            }

            if (stateEntered)
            {
                throw new InvalidOperationException("color-encoding-state-completion-unknown");
            }

            List<Exception>? failures = null;
            foreach (var value in new ComObject?[] { state, validatedContext, targetCurve, sourceCurve, constants })
            {
                if (value is null || value.NativePointer == 0)
                {
                    continue;
                }

                try
                {
                    release(value);
                }
                catch (Exception failure) { (failures ??= []).Add(failure); }
            }
            if (constants is not { NativePointer: not 0 } && sourceCurve is not { NativePointer: not 0 }
                && targetCurve is not { NativePointer: not 0 })
            {
                try
                {
                    workingMemory?.Dispose();
                    workingMemory = null;
                }
                catch (Exception failure) { (failures ??= []).Add(failure); }
            }
            try
            {
                kernel?.Dispose();
            }
            catch (Exception failure) { (failures ??= []).Add(failure); }
            if (failures is not null)
            {
                throw new AggregateException("color-encoding-native-cleanup", failures);
            }

            kernel = null;
            constants = null;
            sourceCurve = null;
            targetCurve = null;
            state = null;
            validatedContext = null;
            immutableUse?.Dispose();
            immutableUse = null;
            closed = true;
        }

    }
}
