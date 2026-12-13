using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;
using YMM4ColorManagementPlugin.PluginApi;
using PixelStorageFormat = YMM4ColorManagementPlugin.PluginApi.Frames.PixelFormat;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11
{
    /// <summary>
    /// 未公開の実体化出力（FP16 または FP32）と、その生成の完了証明を保持します。親セッションは
    /// 管理対象の入力と供給元を保持し、消費側の後片付けを担当します。RGB は CPU へ読み戻しません。
    /// 生成側の完了が不明な場合は通常の破棄を行わず、ネイティブ資源を隔離します。
    /// </summary>
    internal sealed class ColorEncodingCandidate : IDisposable
    {
        private ID3D11Texture2D? output, validation, readback;
        private IResourceMemoryAllocation? memoryClaim, validationMemoryClaim;
        private IGpuResourceMemoryBudget? memoryBudget;
        private bool validationResourcesReady;
        private ID3D11UnorderedAccessView? outputView, validationView;
        private ID3D11ShaderResourceView? inputView, pendingInputView, validatedReadView;
        private ID3D11Query? completion;
        private DirectXProducerCompletion? fenceCompletion;
        private bool completionPrepared, useFence, nativeCompletionProof;
        private ColorEncodingInputCapture? queuedCapture;
        private ColorEncodingInputCapture? drawingCapture;
        private ColorEncodingExecutionKey? finiteDrawingKey;
        private long captureEpoch;
        internal bool UsesFenceForTests => fenceCompletion is not null;
        internal bool HasValidationResourcesForTests => validationResourcesReady;
        internal bool HasOutputViewForTests => outputView is not null;
        internal Action<string>? ValidationAllocationProbeForTests
        {
            get; set;
        }
        internal void BindQueuedCapture(ID3D11DeviceContext1 context, ColorEncodingInputCapture capture)
        {
            if (submitted || attempted || executing || closed)
            {
                throw new InvalidOperationException("color-encoding-capture-binding-late");
            }

            if (drawingCapture is not null && !ReferenceEquals(drawingCapture, capture))
            {
                throw new InvalidOperationException("color-encoding-drawing-capture-mismatch");
            }

            capture.InputViewForQueuedExecution(context);
            queuedCapture = capture;
            captureEpoch = capture.SubmissionEpoch;
        }
        internal bool ProvesCapture(ID3D11DeviceContext1 context, ColorEncodingInputCapture capture)
            => !closed && ProducerCompleted && nativeCompletionProof && ReferenceEquals(queuedCapture, capture) && captureEpoch == capture.SubmissionEpoch
                && validatedQueue?.NativePointer == context.NativePointer;
        // この完了証明を借用する前に、呼び出し側がキューの識別情報を確定する。
        // CPU 上の完了、テスト用の完了、再利用済みのキャプチャや候補は、今回の完了の証明に使えない。
        internal bool ProvesAcceptedSubmission(nint queue, long epoch, ColorEncodingInputCapture capture, long submittedCapture)
            => !closed && !executing && Accepted && nativeCompletionProof && ProducerCompleted
                && CompletionProbeForTests is null && capture.CompletionProbeForTests is null
                && ValidationEpoch == epoch && capture.SubmissionEpoch == submittedCapture
                && validatedQueue?.NativePointer == queue && ProvesCapture(validatedQueue, capture)
                && capture.ProvesRetiredSubmission(queue, submittedCapture, this);
        internal void ProveCoveredValidation(ID3D11DeviceContext1 context, ColorEncodingValidationBatch batch, long epoch, ColorEncodingCandidate tail)
        {
            RequireBatch(context, batch, epoch);
            if (!batch.Covers(tail, this) || !tail.ProducerCompleted || !tail.nativeCompletionProof)
            {
                throw new InvalidOperationException("color-encoding-batch-completion-not-covered");
            }

            if (useFence)
            {
                fenceCompletion!.Wait(DrainTimeoutForTests);
            }

            ProducerCompleted = nativeCompletionProof = true;
        }
        private ID2D1Bitmap1? image;
        private ID3D11Device1? retainedDevice;
        private ID3D11DeviceContext1? validatedQueue;
        private readonly nint deviceIdentity;
        private readonly int width, height;
        internal PixelStorageFormat PixelFormat { get; private set; } = PixelStorageFormat.Rgba16Float;
        internal ColorEncodingNumericStorage NumericStorage
        {
            get; private set;
        }
        private bool submitted, queryIssued, closed, executing, attempted;
        private object? pendingBatch;
        private ColorEncodingResources? pendingRgbResources;
        private nint pendingQueue;
        internal int SourceInspectionCountForTests
        {
            get; private set;
        }
        internal static Action? BeforeStorageAllocationForTests;
        internal bool ProducerCompleted
        {
            get; private set;
        }
        internal bool Accepted
        {
            get; private set;
        }
        internal bool ValidationOnly
        {
            get; private set;
        }
        internal uint ValidationFlags
        {
            get; private set;
        }
        internal uint RecoveredPixelFlags
        {
            get; private set;
        }
        internal bool RequiresNumericMaterialization
        {
            get; private set;
        }
        internal bool NumericFlagsCollected
        {
            get; private set;
        }
        private bool generatesFinitePixels, collectsNumericFlags;
        private NumericPixelPolicy numericPolicy;
        private bool drawingScan;
        internal bool TransparentAlphaNormalized
        {
            get; private set;
        }
        internal long ValidationEpoch
        {
            get; private set;
        }
        internal bool IsValidationCurrent(long epoch) => NumericFlagsCollected && IsNumericalGuaranteeCurrent(epoch);
        internal bool IsCompletedImageCurrent(long epoch) => !closed && !executing && !ValidationOnly && Accepted && ProducerCompleted && ValidationEpoch == epoch;
        internal bool IsNumericalGuaranteeCurrent(long epoch) => NumericStorage != ColorEncodingNumericStorage.Rgb32 && IsCompletedImageCurrent(epoch)
            && (NumericFlagsCollected || generatesFinitePixels);
        internal bool IsMaterializedSourceCurrent(long epoch) => IsCompletedImageCurrent(epoch)
            && (NumericStorage == ColorEncodingNumericStorage.Rgb32 || IsNumericalGuaranteeCurrent(epoch));
        internal bool IsGraphValidationCurrent(long epoch) => !closed && ValidationOnly && Accepted && ProducerCompleted
            && !TransparentAlphaNormalized && RecoveredPixelFlags == 0 && ValidationEpoch == epoch;
        // 初回に必要になった時点で候補が所有し、出力テクスチャと同じ条件で後片付けまたは隔離する。
        internal ID3D11ShaderResourceView ValidatedReadView => IsMaterializedSourceCurrent(ValidationEpoch)
            ? validatedReadView ??= retainedDevice!.CreateShaderResourceView(output!)
            : throw new InvalidOperationException("color-encoding-candidate-not-accepted");
        internal ID2D1Bitmap1 Image => !closed && !ValidationOnly && Accepted && ProducerCompleted ? image!
            : throw new InvalidOperationException("color-encoding-candidate-not-accepted");
        internal long ResourceIdentity => output?.NativePointer.ToInt64() ?? 0;
        internal bool IsDrawingTarget
        {
            get; private set;
        }
        internal ID2D1Bitmap1 DrawingTarget => IsDrawingTarget && !closed && !submitted && !attempted ? image!
            : throw new InvalidOperationException("color-encoding-drawing-target-not-ready");
        internal ID3D11ShaderResourceView DrawingReadView => IsDrawingTarget && !closed && !submitted && !attempted
            ? validatedReadView ??= retainedDevice!.CreateShaderResourceView(output!)
            : throw new InvalidOperationException("color-encoding-drawing-target-not-ready");
        internal void BindDrawingCapture(ID3D11DeviceContext1 context, ColorEncodingInputCapture capture, ColorEncodingDrawing? drawing = null)
        {
            _ = DrawingTarget;
            ValidateQueue(context);
            capture.RequireRetired();
            if (drawingCapture is not null || capture.Width != width || capture.Height != height)
            {
                throw new InvalidOperationException("color-encoding-drawing-capture-mismatch");
            }
            // コンピュートの送信前に描画で失敗する場合がある。このときキャプチャが対象を保持し、
            // 描画の生成側の完了が不明なまま解放されるのを防ぐ。
            drawingCapture = capture;
            finiteDrawingKey = drawing is { GeneratesFinitePixels: true } ? drawing.ExecutionKey : null;
        }
        internal Action<string>? ExecutionProbeForTests
        {
            get; set;
        }
        internal Func<bool>? CompletionProbeForTests
        {
            get; set;
        }
        internal TimeSpan DrainTimeoutForTests { get; set; } = TimeSpan.FromSeconds(10);
        private ColorEncodingCandidate(nint deviceIdentity, int width, int height)
        {
            this.deviceIdentity = deviceIdentity;
            this.width = width;
            this.height = height;
        }

        internal static ColorEncodingCandidate Create(ID3D11Device1 device, ID2D1DeviceContext context,
            int width, int height, bool drawingTarget = false, DirectXFrameIdentityOwner? knownIdentity = null,
            PixelStorageFormat pixelFormat = PixelStorageFormat.Rgba16Float, bool opaque = false,
            float dpiX = 96, float dpiY = 96)
        {
            ArgumentNullException.ThrowIfNull(device);
            ArgumentNullException.ThrowIfNull(context);
            if (pixelFormat is not (PixelStorageFormat.Rgba16Float or PixelStorageFormat.Rgba32Float))
            {
                throw new ArgumentException("color-encoding-output-format");
            }

            if (width is < 1 or > 16384 || height is < 1 or > 16384)
            {
                throw new ArgumentOutOfRangeException(nameof(width));
            }
            // 別デバイスのビットマップを作れない条件は、候補の資源を割り当てる前に検出する。
            if (knownIdentity is not null)
            {
                knownIdentity.RequireNativeChain(device, context);
            }
            else
            {
                using var d2dDevice = context.Device;
                using var d2dDevice2 = d2dDevice.QueryInterface<ID2D1Device2>();
                using var dxgiDevice = d2dDevice2.DxgiDevice;
                using var actualDevice = dxgiDevice.QueryInterface<ID3D11Device1>();
                if (actualDevice.NativePointer != device.NativePointer)
                {
                    throw new InvalidOperationException("color-encoding-device-mismatch");
                }
            }
            var owner = new ColorEncodingCandidate(device.NativePointer, width, height);
            owner.IsDrawingTarget = drawingTarget;
            owner.PixelFormat = pixelFormat;
            var format = pixelFormat == PixelStorageFormat.Rgba32Float ? Format.R32G32B32A32_Float : Format.R16G16B16A16_Float;
            try
            {
                BeforeStorageAllocationForTests?.Invoke();
                owner.memoryBudget = DirectXResourceMemory.For(device, knownIdentity);
                owner.memoryClaim = DirectXResourceMemory.Reserve(owner.memoryBudget,
                    checked((long)width * height * (pixelFormat == PixelStorageFormat.Rgba32Float ? 16 : 8)), 0, "encoding-candidate");
                owner.retainedDevice = device.QueryInterface<ID3D11Device1>();

                {
                    owner.output = device.CreateTexture2D(new Texture2DDescription(format,
                        width, height, mipLevels: 1, bindFlags: BindFlags.ShaderResource | BindFlags.UnorderedAccess
                            | (drawingTarget ? BindFlags.RenderTarget : BindFlags.None)));
                }
                owner.completion = device.CreateQuery(QueryType.Event);

                {
                    using var surface = owner.output!.QueryInterface<IDXGISurface>();
                    owner.image = context.CreateBitmapFromDxgiSurface(surface, new BitmapProperties1(
                        new Vortice.DCommon.PixelFormat(format,
                            opaque ? Vortice.DCommon.AlphaMode.Ignore : Vortice.DCommon.AlphaMode.Premultiplied),
                        dpiX, dpiY, drawingTarget ? BitmapOptions.Target : BitmapOptions.None));
                }
                owner.memoryClaim?.Commit();
                return owner;
            }
            catch (Exception initializationFailure)
            {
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

        // 実際に使う変更不可の実行資源から解決する。方針名や前回の状態は参照しない。
        // 必要なビューをすべて取得してからコマンドを発行する。
        private void PrepareExecutionStorage(ColorEncodingResources resources)
        {
            if (resources.CollectsNumericFlags)
            {
                if (!validationResourcesReady)
                {
                    validationMemoryClaim ??= DirectXResourceMemory.Reserve(memoryBudget, 4, 4, "encoding-candidate-validation");
                    ValidationAllocationProbeForTests?.Invoke("before-validation-texture");
                    validation ??= retainedDevice!.CreateTexture2D(new Texture2DDescription(Format.R32_UInt,
                        1, 1, mipLevels: 1, bindFlags: BindFlags.UnorderedAccess));
                    validationView ??= retainedDevice!.CreateUnorderedAccessView(validation);
                    ValidationAllocationProbeForTests?.Invoke("before-validation-readback");
                    readback ??= retainedDevice!.CreateTexture2D(new Texture2DDescription(Format.R32_UInt,
                        1, 1, mipLevels: 1, bindFlags: BindFlags.None, usage: ResourceUsage.Staging, cpuAccessFlags: CpuAccessFlags.Read));
                    validationMemoryClaim?.Commit();
                    validationResourcesReady = true;
                }
            }
            if (!resources.ValidationOnly && !resources.UsesDirectDrawing)
            {
                outputView ??= retainedDevice!.CreateUnorderedAccessView(output!);
            }
        }

        // 呼び出し側は既存のネイティブファクトリーとセッションのロックを保持する。
        // 候補は使い切りで、管理対象の入力リースを保持する間は元画像の意味を変えない。
        internal void Execute(ID3D11DeviceContext1 context, ColorEncodingResources resources,
            ID3D11ShaderResourceView source, CancellationToken cancellationToken = default)
            => ExecuteCore(context, resources, source, cancellationToken, inspectSource: true);

        internal void ExecutePlacement(ID3D11DeviceContext1 context, ColorEncodingResources resources,
            ID3D11ShaderResourceView source, Action<Action> waitOutsideProtection)
            => ExecuteCore(context, resources, source, CancellationToken.None, inspectSource: true, waitForCompletion: waitOutsideProtection);

        // 完了待ちの候補は専用のバッチが所有し、出力リースはまだ作らない。
        internal void SubmitValidation(ID3D11DeviceContext1 context, ColorEncodingResources resources,
            ID3D11ShaderResourceView source, ColorEncodingValidationBatch batch)
        {
            if (!resources.ValidationOnly || resources.NormalizeTransparentAlpha || resources.HasStagedValidation || pendingBatch is not null)
            {
                throw new InvalidOperationException("color-encoding-batch-requires-strict-validation");
            }

            pendingBatch = batch;
            pendingQueue = context.NativePointer;
            ExecuteCore(context, resources, source, CancellationToken.None, inspectSource: true, queued: true);
        }
        // 厳密な検証とは別に、通常のアルファ正規化は後続エフェクト自身の Update トランザクションだけが受理する。
        // CST のスコープでは、この受理を行わない。
        internal void SubmitFollowingEncoding(ID3D11DeviceContext1 context, ColorEncodingResources resources,
            ID3D11ShaderResourceView source, ColorEncodingValidationBatch batch)
        {
            if (resources.ValidationOnly || !resources.NormalizeTransparentAlpha || resources.HasStagedValidation || pendingBatch is not null)
            {
                throw new InvalidOperationException("color-encoding-following-contract");
            }

            pendingBatch = batch;
            pendingQueue = context.NativePointer;
            ExecuteCore(context, resources, source, CancellationToken.None, inspectSource: true, queued: true);
        }
        internal void AcceptFollowingEncoding(ID3D11DeviceContext1 context, ColorEncodingValidationBatch batch, long epoch, CancellationToken cancellation)
        {
            RequireBatch(context, batch, epoch);
            if (ValidationOnly || !ProducerCompleted)
            {
                throw new InvalidOperationException("color-encoding-following-producer-pending");
            }

            ExecutionProbeForTests?.Invoke("before-validation-read");
            if (collectsNumericFlags)
            {
                ReadFlags(context, normalizeTransparentAlpha: true, reinterpret: false);
            }

            cancellation.ThrowIfCancellationRequested();
            if (ValidationFlags != 0)
            {
                throw new InvalidOperationException("color-encoding-invalid-pixels-" + ValidationFlags);
            }

            Accepted = true;
            pendingBatch = null;
            pendingQueue = 0;
        }
        internal void ProveQueuedValidation(ID3D11DeviceContext1 context, ColorEncodingValidationBatch batch, long epoch)
        {
            RequireBatch(context, batch, epoch);
            Drain(context);
        }
        internal uint AcceptQueuedValidation(ID3D11DeviceContext1 context, ColorEncodingValidationBatch batch, long epoch)
        {
            RequireBatch(context, batch, epoch);
            if (!ValidationOnly || !ProducerCompleted)
            {
                throw new InvalidOperationException("color-encoding-batch-producer-pending");
            }

            ExecutionProbeForTests?.Invoke("before-validation-read");
            ReadFlags(context, normalizeTransparentAlpha: false, reinterpret: false);
            Accepted = ValidationFlags == 0;
            pendingBatch = null;
            pendingQueue = 0;
            return ValidationFlags;
        }
        private void RequireBatch(ID3D11DeviceContext1 context, object batch, long epoch)
        {
            if (closed || executing || !submitted || !queryIssued || !ReferenceEquals(pendingBatch, batch)
                || pendingQueue == 0 || context.NativePointer != pendingQueue || ValidationEpoch != epoch)
            {
                throw new InvalidOperationException("color-encoding-batch-identity-mismatch");
            }
        }
        internal bool IsPendingStrictValidation(ID3D11DeviceContext1 queue, ColorEncodingValidationBatch batch, long epoch, ColorEncodingInputCapture capture, long submittedCapture)
            => !closed && !executing && submitted && queryIssued && ValidationOnly
                && ReferenceEquals(pendingBatch, batch) && pendingQueue == queue.NativePointer && ValidationEpoch == epoch
                && ReferenceEquals(queuedCapture, capture) && captureEpoch == submittedCapture;

        // 実体化する RGB の連続処理内だけで使う。完了待ちの入力は受理済みフレームとして公開せず、
        // 同じバッチでのみ、対応する直前段の出力を読み取る。
        internal void SubmitRgb(ID3D11DeviceContext1 context, ColorEncodingResources resources,
            ColorEncodingCandidate source, long sourceEpoch, ColorEncodingRgbBatch batch, bool pendingSource)
        {
            if (ReferenceEquals(this, source) || source.deviceIdentity != deviceIdentity
                || source.width != width || source.height != height || source.PixelFormat != PixelStorageFormat.Rgba32Float
                || source.ResourceIdentity == ResourceIdentity)
            {
                throw new InvalidOperationException("rgb-batch-storage-or-program-mismatch");
            }

            ValidateRgbBatchSubmission(context, resources);
            var view = pendingSource ? source.PendingRgbReadView(context, batch, sourceEpoch) :
                source.IsMaterializedSourceCurrent(sourceEpoch) ? source.ValidatedReadView :
                throw new InvalidOperationException("rgb-batch-source-not-accepted");
            SubmitRgbCore(context, resources, view, batch);
        }
        internal void SubmitRgb(ID3D11DeviceContext1 context, ColorEncodingResources resources,
            ColorEncodingInputCapture source, long epoch, ColorEncodingRgbBatch batch)
        {
            ValidateRgbBatchSubmission(context, resources);
            var view = source.RequireCompletedRgbSource(context, epoch, width, height, ResourceIdentity);
            SubmitRgbCore(context, resources, view, batch);
        }
        private void ValidateRgbBatchSubmission(ID3D11DeviceContext1 context, ColorEncodingResources resources)
        {
            if (resources.ValidationOnly || resources.DrawingScan || resources.NumericStorage != ColorEncodingNumericStorage.Rgb32
                || pendingBatch is not null || PixelFormat != PixelStorageFormat.Rgba32Float)
            {
                throw new InvalidOperationException("rgb-batch-storage-or-program-mismatch");
            }

            ValidateQueue(context);
        }
        private void SubmitRgbCore(ID3D11DeviceContext1 context, ColorEncodingResources resources,
            ID3D11ShaderResourceView view, ColorEncodingRgbBatch batch)
        {
            pendingBatch = batch;
            pendingQueue = context.NativePointer;
            pendingRgbResources = resources;
            ExecuteCore(context, resources, view, CancellationToken.None, inspectSource: false, queued: true);
        }
        private ID3D11ShaderResourceView PendingRgbReadView(ID3D11DeviceContext1 context, ColorEncodingRgbBatch batch, long epoch)
        {
            RequireBatch(context, batch, epoch);
            if (ValidationOnly || NumericStorage != ColorEncodingNumericStorage.Rgb32 || !batch.IsPendingTail(this, epoch))
            {
                throw new InvalidOperationException("rgb-batch-source-not-immediate-predecessor");
            }

            return validatedReadView ??= retainedDevice!.CreateShaderResourceView(output!);
        }
        internal void ProveQueuedRgb(ID3D11DeviceContext1 context, ColorEncodingRgbBatch batch, long epoch)
        {
            RequireBatch(context, batch, epoch);
            Drain(context);
        }
        internal void ProveCoveredRgb(ID3D11DeviceContext1 context, ColorEncodingRgbBatch batch, long epoch, ColorEncodingCandidate tail)
        {
            RequireBatch(context, batch, epoch);
            if (!batch.Covers(tail, this) || !tail.ProducerCompleted || !tail.nativeCompletionProof)
            {
                throw new InvalidOperationException("rgb-batch-completion-not-covered");
            }

            if (useFence)
            {
                fenceCompletion!.Wait(DrainTimeoutForTests);
            }

            ProducerCompleted = nativeCompletionProof = true;
        }
        internal void AcceptQueuedRgb(ID3D11DeviceContext1 context, ColorEncodingRgbBatch batch, long epoch, ColorEncodingResources resources, CancellationToken cancellation)
        {
            RequireBatch(context, batch, epoch);
            if (ValidationOnly || !ProducerCompleted || !ReferenceEquals(pendingRgbResources, resources))
            {
                throw new InvalidOperationException("rgb-batch-acceptance-mismatch");
            }

            ExecutionProbeForTests?.Invoke("before-validation-read");
            if (collectsNumericFlags)
            {
                ReadFlags(context, resources.NormalizeTransparentAlpha, resources.HasStagedValidation, resources.HasInitialDecode);
            }

            cancellation.ThrowIfCancellationRequested();
            if (ValidationFlags != 0)
            {
                throw new InvalidOperationException("color-encoding-invalid-pixels-" + ValidationFlags);
            }

            Accepted = true;
            pendingBatch = null;
            pendingQueue = 0;
            pendingRgbResources = null;
        }

        // ここで使える供給元は受理済みの候補だけ。外部の SRV や記述子を受け入れない。
        // 評価の権限と素材の寿命は引き続き入力リースと消費側のコールバックが管理する。
        internal void Execute(ID3D11DeviceContext1 context, ColorEncodingResources resources,
            ColorEncodingCandidate source, long epoch, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(resources);
            ArgumentNullException.ThrowIfNull(source);
            if (closed || submitted || executing || attempted || pendingInputView is not null)
            {
                throw new InvalidOperationException("color-encoding-candidate-already-used");
            }

            if (ReferenceEquals(this, source) || !source.IsMaterializedSourceCurrent(epoch) || source.deviceIdentity != deviceIdentity
                || source.width != width || source.height != height || source.ResourceIdentity == ResourceIdentity)
            {
                throw new InvalidOperationException("color-encoding-validated-source-mismatch");
            }

            cancellationToken.ThrowIfCancellationRequested();
            ValidateQueue(context);
            ExecuteCore(context, resources, source.ValidatedReadView, cancellationToken, inspectSource: false);
        }
        internal void Execute(ID3D11DeviceContext1 context, ColorEncodingResources resources,
            ColorEncodingInputCapture source, long epoch, CancellationToken cancellationToken)
        {
            ValidateQueue(context);
            var view = source.RequireCompletedRgbSource(context, epoch, width, height, ResourceIdentity);
            ExecuteCore(context, resources, view, cancellationToken, inspectSource: false);
        }
        private void ValidateQueue(ID3D11DeviceContext1 context)
        {
            if (context.NativePointer == 0)
            {
                throw new ObjectDisposedException(nameof(context));
            }

            if (context.ContextType != DeviceContextType.Immediate)
            {
                throw new InvalidOperationException("color-encoding-immediate-context-required");
            }

            if (retainedDevice!.DeviceRemovedReason.Failure)
            {
                throw new InvalidOperationException("color-encoding-device-removed");
            }

            if (validatedQueue is null || validatedQueue.NativePointer != context.NativePointer)
            {
                // Vortice は DeviceChild.Device をキャッシュするため、独立した QueryInterface 参照だけを破棄する。
                using var actualDevice = context.Device.QueryInterface<ID3D11Device1>();
                if (actualDevice.NativePointer != deviceIdentity)
                {
                    throw new InvalidOperationException("color-encoding-device-mismatch");
                }

                var queue = context.QueryInterface<ID3D11DeviceContext1>();
                try
                {
                    validatedQueue?.Dispose();
                }
                catch { queue.Dispose(); throw; }
                validatedQueue = queue;
            }
        }
        internal static long ValidationOnlyDispatchesForTests;
        internal static long ComputeDispatchesForTests;
        internal static long ValidationReadbacksForTests;
        internal static long FiniteDrawAcceptancesForTests;
        private void ExecuteCore(ID3D11DeviceContext1 context, ColorEncodingResources resources,
            ID3D11ShaderResourceView source, CancellationToken cancellationToken, bool inspectSource, bool queued = false, Action<Action>? waitForCompletion = null)
        {
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(resources);
            ArgumentNullException.ThrowIfNull(source);
            if (closed || submitted || executing || attempted || pendingInputView is not null)
            {
                throw new InvalidOperationException("color-encoding-candidate-already-used");
            }

            if (context.ContextType != DeviceContextType.Immediate)
            {
                throw new InvalidOperationException("color-encoding-immediate-context-required");
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (inspectSource)
            {
                ValidateQueue(context);
            }

            if (resources.DrawingScan && (!IsDrawingTarget || source.NativePointer != DrawingReadView.NativePointer))
            {
                throw new InvalidOperationException("color-encoding-drawing-source-mismatch");
            }

            if (!completionPrepared)
            {
                if (CompletionProbeForTests is null)
                {
                    fenceCompletion = DirectXProducerCompletion.TryCreate(retainedDevice!, context);
                }

                completionPrepared = true;
            }
            useFence = fenceCompletion is not null && CompletionProbeForTests is null
                && !DirectXProducerCompletion.ForceQueryForTests && !DirectXProducerCompletion.WriterUpdate.PreferQuery;
            if (queuedCapture is not null && (captureEpoch != queuedCapture.SubmissionEpoch
                || source.NativePointer != queuedCapture.InputViewForQueuedExecution(context).NativePointer))
            {
                throw new InvalidOperationException("color-encoding-capture-binding-changed");
            }
            // 独立した参照でビューと、記述子・デバイス・資源の対応を保持する。
            // 画素と今回の完了証明はキャッシュしない。発行するたびに
            // シェーダーを送信して結果を検証する。
            var sameSource = source.NativePointer != 0 && inputView is { NativePointer: not 0 } && inputView.NativePointer == source.NativePointer;
            if (inspectSource && !sameSource)
            {
                SourceInspectionCountForTests++;
                using var sourceDevice = source.Device.QueryInterface<ID3D11Device1>();
                if (sourceDevice.NativePointer != deviceIdentity)
                {
                    throw new InvalidOperationException("color-encoding-device-mismatch");
                }

                using var resource = source.Resource; // 実際の Vortice の getter は、新しい独立したラッパーを返す。
                using var texture = resource.QueryInterface<ID3D11Texture2D>();
                var description = texture.Description;
                var view = source.Description;
                if (description.Width != width || description.Height != height || description.MipLevels != 1
                    || description.ArraySize != 1 || description.SampleDescription.Count != 1
                    || view.ViewDimension != ShaderResourceViewDimension.Texture2D || view.Texture2D.MostDetailedMip != 0
                    || view.Texture2D.MipLevels != 1 || view.Format != description.Format
                    || (view.Format is not (Format.R16G16B16A16_Float or Format.R32G32B32A32_Float) &&
                        !(resources.AcceptsPackedRgb && view.Format == Format.B8G8R8A8_UNorm)))
                {
                    throw new InvalidOperationException("color-encoding-input-storage-contract");
                }
            }
            if (!sameSource)
            {
                // 古いビューの解放に失敗した場合に備え、既存の隔離を管理する側が
                // 両方の参照を回収できる形にする。
                pendingInputView = source.QueryInterface<ID3D11ShaderResourceView>();
                attempted = true;
                inputView?.Dispose();
                inputView = pendingInputView;
                pendingInputView = null;
            }
            else
            {
                attempted = true;
            }

            if (!resources.ValidationOnly && (PixelFormat != (resources.NumericStorage == ColorEncodingNumericStorage.Rgb32 ? PixelStorageFormat.Rgba32Float : PixelStorageFormat.Rgba16Float)))
            {
                throw new InvalidOperationException("color-encoding-output-storage-mismatch");
            }

            ValidationOnly = resources.ValidationOnly;
            numericPolicy = resources.NumericPolicy;
            drawingScan = resources.DrawingScan;
            NumericStorage = resources.NumericStorage;
            generatesFinitePixels = resources.GeneratesFinitePixels;
            collectsNumericFlags = resources.CollectsNumericFlags;
            executing = true;
            try
            {
                PrepareExecutionStorage(resources);
                if (resources.UsesDirectDrawing)
                {
                    if (finiteDrawingKey != resources.CacheKey)
                    {
                        throw new InvalidOperationException("finite-drawing-shader-proof-mismatch");
                    }

                    submitted = true;
                    queryIssued = true;
                    IssueCompletion(context);
                    context.Flush();
                    ExecutionProbeForTests?.Invoke("before-completion-wait");
                    Drain(context);
                    cancellationToken.ThrowIfCancellationRequested();
                    Accepted = true;
                    Interlocked.Increment(ref FiniteDrawAcceptancesForTests);
                    return;
                }
                using (resources.EnterState(context))
                {
                    try
                    {
                        context.CSSetShader(resources.Shader);
                        if (resources.Constants is { } constants)
                        {
                            context.CSSetConstantBuffer(0, constants);
                        }
                        // 検査は同じ専用 UAV を読み書きするため、同じ資源の SRV は同時にバインドしない。
                        context.CSSetShaderResource(0, resources.DrawingScan ? null! : inputView);
                        context.CSSetShaderResource(1, resources.TableView!);
                        if (resources.TargetCurve is { } targetCurve)
                        {
                            context.CSSetShaderResource(3, targetCurve);
                        }
                        if (resources.ToneLutView is { } toneLut)
                        {
                            context.CSSetShaderResource(2, toneLut);
                            context.CSSetSampler(0, resources.ToneLutSampler!);
                        }
                        context.CSSetUnorderedAccessView(0, ValidationOnly ? null! : outputView!);
                        context.CSSetUnorderedAccessView(1, collectsNumericFlags ? validationView! : null!);
                        cancellationToken.ThrowIfCancellationRequested();
                        submitted = true; // Clear も候補が所有する資源を使うため、キューに積まれる作業として扱う。
                        if (collectsNumericFlags)
                        {
                            context.ClearUnorderedAccessView(validationView!, new Int4(0, 0, 0, 0));
                        }

                        Interlocked.Increment(ref ComputeDispatchesForTests);
                        if (ValidationOnly)
                        {
                            Interlocked.Increment(ref ValidationOnlyDispatchesForTests);
                        }

                        context.Dispatch((width + 7) / 8, (height + 7) / 8, 1);
                        ExecutionProbeForTests?.Invoke("after-dispatch");
                        context.CSSetUnorderedAccessView(0, null!);
                        context.CSSetUnorderedAccessView(1, null!);
                        if (collectsNumericFlags)
                        {
                            context.CopyResource(readback!, validation!);
                        }

                        if (queued)
                        {
                            queryIssued = true;
                            IssueCompletion(context);
                            return;
                        }
                        // 呼び出し側のバインドを復元する前に送信し、GPU 実行と CPU の後片付けを並行できるようにする。
                        // 受理前に対応する作業の完了を確認する。
                        queryIssued = true;
                        IssueCompletion(context);
                        context.Flush();
                    }
                    finally
                    {
                        // 専用の状態から以前の入力や出力候補へのバインドを外す。
                        context.CSSetUnorderedAccessView(0, null!);
                        context.CSSetUnorderedAccessView(1, null!);
                        context.CSSetShaderResource(0, null!);
                        context.CSSetShaderResource(1, null!);
                        if (resources.TargetCurve is not null)
                        {
                            context.CSSetShaderResource(3, null!);
                        }
                        if (resources.Constants is not null)
                        {
                            context.CSSetConstantBuffer(0, null!);
                        }
                        if (resources.ToneLutView is not null)
                        {
                            context.CSSetShaderResource(2, null!);
                            context.CSSetSampler(0, null!);
                        }
                        context.CSSetShader(null!);
                    }
                }
                ExecutionProbeForTests?.Invoke("before-completion-wait");
                if (waitForCompletion is null)
                {
                    Drain(context);
                }
                else
                {
                    waitForCompletion(() => Drain(context));
                }

                if (collectsNumericFlags)
                {
                    ReadFlags(context, resources.NormalizeTransparentAlpha, resources.HasStagedValidation, resources.HasInitialDecode);
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (drawingScan && numericPolicy == NumericPixelPolicy.StandardCompatible && ValidationFlags != 0)
                {
                    RequiresNumericMaterialization = true;
                    return;
                }
                if (ValidationFlags != 0)
                {
                    throw new InvalidOperationException("color-encoding-invalid-pixels-" + ValidationFlags);
                }

                Accepted = true;
            }
            catch (Exception executionFailure)
            {
                Accepted = false;
                // 通常の待機より前に、状態の復元や送信後のコールバックで失敗する場合がある。
                // この場合も送信済みの処理を完了扱いにできるよう、後片付けを続ける。
                if (submitted && !ProducerCompleted)
                {
                    try
                    {
                        Drain(context);
                    }
                    catch (Exception drainFailure) { throw new AggregateException(executionFailure, drainFailure); }
                }
                throw;
            }
            finally { executing = false; }
        }

        private void ReadFlags(ID3D11DeviceContext1 context, bool normalizeTransparentAlpha, bool reinterpret, bool initialDecode = false)
        {
            ExecutionProbeForTests?.Invoke("before-flags-map");
            var map = context.Map(readback!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            Interlocked.Increment(ref ValidationReadbacksForTests);
            try
            {
                var flags = unchecked((uint)Marshal.ReadInt32(map.DataPointer));
                RecoveredPixelFlags = 0;
                if (numericPolicy == NumericPixelPolicy.StandardCompatible && !drawingScan)
                {
                    uint failures = 0;
                    for (int shift = 0; shift < 24; shift += 8)
                    {
                        uint stage = (flags >> shift) & 255u;
                        if ((stage & 128u) != 0)
                        {
                            RecoveredPixelFlags |= stage & 127u;
                        }
                        else
                        {
                            failures |= stage << shift;
                        }
                    }
                    flags = failures;
                }
                TransparentAlphaNormalized = normalizeTransparentAlpha && (flags & 64u) != 0;
                if (normalizeTransparentAlpha)
                {
                    flags &= ~64u;
                }

                if (initialDecode)
                {
                    flags = (flags & 255u) != 0u ? flags & 255u : (flags >> 8 & 255u) != 0u ? flags >> 8 & 255u : flags >> 16;
                }

                ValidationFlags = initialDecode ? flags : reinterpret ? (flags & 255u) != 0u ? flags & 255u : flags >> 8 : flags;
                NumericFlagsCollected = true;
            }
            finally { context.Unmap(readback!, 0); }
        }
        private void Drain(ID3D11DeviceContext1 context)
        {
            if (!queryIssued)
            {
                queryIssued = true;
                IssueCompletion(context);
                context.Flush();
            }
            if (useFence)
            {
                fenceCompletion!.Wait(DrainTimeoutForTests);
                ProducerCompleted = nativeCompletionProof = true;
                return;
            }
            // 送信済みの命令は完了を確認してからキャンセルを扱う。
            // 書き出しの並列更新で長く待つ場合は、照会の間だけ短く CPU を譲る。
            bool writerUpdate = DirectXProducerCompletion.WriterUpdate.PreferQuery;
            using var delay = new QueryPollDelay();
            var timer = Stopwatch.StartNew();
            while (true)
            {
                var complete = CompletionProbeForTests is { } probe ? probe()
                    : context.GetData(completion!, AsyncGetDataFlags.DoNotFlush, out int value) && value != 0;
                if (complete)
                {
                    ProducerCompleted = true;
                    nativeCompletionProof = CompletionProbeForTests is null;
                    return;
                }
                if (retainedDevice!.DeviceRemovedReason.Failure)
                {
                    throw new InvalidOperationException("color-encoding-device-removed");
                }

                if (timer.Elapsed >= DrainTimeoutForTests)
                {
                    throw new TimeoutException("color-encoding-producer-completion-unknown");
                }

                if (writerUpdate && timer.Elapsed >= TimeSpan.FromMicroseconds(250))
                {
                    delay.Pause(allowSleep: false);
                }
                else
                {
                    Thread.Yield();
                }
            }
        }

        private void IssueCompletion(ID3D11DeviceContext1 context)
        {
            if (useFence)
            {
                fenceCompletion!.Signal(context);
            }
            else
            {
                context.End(completion!);
            }
        }

        internal ComObject[] GetNativeForIsolation() => new ComObject?[]
            { image, completion, inputView, pendingInputView, validatedReadView, validatedQueue, readback, validationView, validation, outputView, output, retainedDevice }
            .Where(value => value is not null && value.NativePointer != 0).Cast<ComObject>()
            .Concat(fenceCompletion?.GetNativeForIsolation() ?? []).ToArray();
        internal void IsolateMemory()
        {
            if (memoryClaim is null && validationMemoryClaim is null)
            {
                return;
            }

            List<Exception>? failures = null;
            foreach (var claim in new[] { memoryClaim, validationMemoryClaim })
            {
                try
                {
                    claim?.Isolate();
                }
                catch (Exception error) { (failures ??= []).Add(error); }
            }

            if (failures is not null)
            {
                throw new AggregateException("color-encoding-candidate-memory-isolation", failures);
            }
        }
        internal void DetachAfterIsolation()
        {
            IsolateMemory();
            memoryClaim = null;
            validationMemoryClaim = null;
            memoryBudget = null;
            fenceCompletion?.Isolate();
            fenceCompletion = null;
            queuedCapture = null;
            drawingCapture = null;
            closed = true;
            Accepted = false;
            validationResourcesReady = false;
            pendingBatch = null;
            pendingQueue = 0;
            pendingRgbResources = null;
            image = null;
            completion = null;
            inputView = null;
            pendingInputView = null;
            validatedReadView = null;
            validatedQueue = null;
            readback = null;
            validationView = null;
            validation = null;
            outputView = null;
            output = null;
            retainedDevice = null;
        }
        // すべてのネイティブ消費側の後片付けが済んだ後、格納領域の所有者だけが呼ぶ。
        internal void ResetAfterRetirement()
        {
            RequireRetired();
            drawingCapture = null;
            finiteDrawingKey = null;
            generatesFinitePixels = collectsNumericFlags = false;
            NumericFlagsCollected = false;
            fenceCompletion?.ResetAfterRetirement();
            queuedCapture = null;
            captureEpoch = 0;
            useFence = nativeCompletionProof = false;
            ValidationEpoch = checked(ValidationEpoch + 1);
            pendingInputView?.Dispose();
            pendingInputView = null;
            pendingBatch = null;
            pendingQueue = 0;
            pendingRgbResources = null;
            submitted = queryIssued = Accepted = ProducerCompleted = attempted = ValidationOnly = TransparentAlphaNormalized = false;
            ValidationFlags = RecoveredPixelFlags = 0;
            RequiresNumericMaterialization = false;
            ExecutionProbeForTests = null;
            CompletionProbeForTests = null;
            ValidationAllocationProbeForTests = null;
            DrainTimeoutForTests = TimeSpan.FromSeconds(10);
        }
        internal void RequireRetired()
        {
            drawingCapture?.RequireRetired();
            if (closed || executing || (submitted && !ProducerCompleted))
            {
                throw new InvalidOperationException("color-encoding-candidate-not-retired");
            }
        }
        internal long RgbRetainedBytes => (output is null ? 0 : (long)width * height * (PixelFormat == PixelStorageFormat.Rgba32Float ? 16 : 8))
            + (validation is null ? 0 : 4) + (readback is null ? 0 : 4);
        internal void ClearRgbRetiredSource()
        {
            RequireRetired();
            inputView?.Dispose();
            inputView = null;
        }
        public void Dispose()
        {
            if (closed)
            {
                return;
            }

            drawingCapture?.RequireRetired();
            if (executing || (submitted && !ProducerCompleted))
            {
                throw new InvalidOperationException("color-encoding-producer-completion-unknown");
            }

            List<Exception>? failures = null;
            try
            {
                fenceCompletion?.Dispose();
                fenceCompletion = null;
            }
            catch (Exception error) { (failures ??= []).Add(error); }
            foreach (var value in GetNativeForIsolation())
            {
                try
                {
                    value.Dispose();
                }
                catch (Exception failure) { (failures ??= []).Add(failure); }
            }
            if (failures is not null)
            {
                throw new AggregateException("color-encoding-candidate-cleanup", failures);
            }

            try
            {
                memoryClaim?.Dispose();
                memoryClaim = null;
            }
            catch (Exception error) { (failures ??= []).Add(error); }
            try
            {
                validationMemoryClaim?.Dispose();
                validationMemoryClaim = null;
            }
            catch (Exception error) { (failures ??= []).Add(error); }
            if (failures is not null)
            {
                throw new AggregateException("color-encoding-candidate-memory-cleanup", failures);
            }

            DetachAfterIsolation();
        }
    }

}
