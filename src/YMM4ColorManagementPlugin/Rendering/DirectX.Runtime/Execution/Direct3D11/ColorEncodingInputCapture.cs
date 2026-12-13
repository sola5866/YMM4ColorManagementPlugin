using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.ExceptionServices;
using SharpGen.Runtime;
using Vortice;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11
{
    /// <summary>
    /// 一フレームの FP32 キャプチャと、配置済みで変更不可の出力グラフを所有します。セッションは
    /// ルート評価の排他、管理対象入力の寿命、ネイティブファクトリーとセッションのロックを管理します。
    /// 色変換や RGB の CPU への読み戻しは行いません。生成側の完了や状態復元が不明な場合は、
    /// 既存のセッション隔離のためにネイティブ参照をすべて保持し、プールへ返却しません。
    /// </summary>
    internal sealed class ColorEncodingInputCapture : IDisposable
    {
        private ID3D11Texture2D? texture;
        private IGpuResourceMemoryBudget? memoryBudget;
        private IResourceMemoryAllocation? textureClaim;
        private ID3D11ShaderResourceView? view;
        private ID3D11ShaderResourceView? drawingView;
        private ID3D11Query? completion;
        private ID2D1Bitmap1? target, validationSnapshot;
        private AffineTransform2D? validationPosition;
        private ID2D1Image? validationPositionGraph;
        private ID2D1Image? source, previousTarget;
        private ID2D1Image? positioned;
        private ID2D1Image? directPosition;
        private nint directPositionSource;
        private ID3D11Device1? retainedDevice;
        private ID2D1DeviceContext? validatedContext;
        private ID3D11DeviceContext1? validatedQueue;
        private readonly nint deviceIdentity;
        private DirectXFrameIdentityOwner? validationOwner;
        private nint submittedQueue;
        private bool submitted, queryIssued, closed, executing, stateDirty, captured, positionedAccepted;
        private bool positionOnly, positionAttempted;
        private Vortice.Mathematics.SizeI captureTileSize;
        internal nint PositionedInputIdentity
        {
            get; private set;
        }
        internal FrameRasterGeometry Geometry
        {
            get;
        }
        internal FrameRasterGeometry OutputGeometry
        {
            get;
        }
        internal FrameBounds Bounds => Geometry.SemanticBounds;
        internal int Width
        {
            get;
        }
        internal int Height
        {
            get;
        }
        internal long ResourceIdentity => texture?.NativePointer.ToInt64() ?? 0;
        internal long RgbRetainedBytes => texture is null ? 0 : (long)Width * Height * 16;
        internal void ClearRgbRetiredReferences()
        {
            RequireRetired();
            directPosition?.Dispose();
            directPosition = null;
            directPositionSource = 0;
            validationPositionGraph?.Dispose();
            validationPositionGraph = null;
            validationPosition?.Dispose();
            validationPosition = null;
            validationSnapshot?.Dispose();
            validationSnapshot = null;
        }
        internal bool ProducerCompleted
        {
            get; private set;
        }
        internal long SubmissionEpoch
        {
            get; private set;
        }
        internal ID3D11ShaderResourceView InputView => !closed && captured && ProducerCompleted && !stateDirty ? (drawingView ?? view)!
            : throw new InvalidOperationException("color-encoding-capture-not-accepted");
        internal ID2D1Image PositionedImage => !closed && positionedAccepted && (positioned ?? directPosition) is not null && (ProducerCompleted || positionOnly) && !stateDirty ? (positioned ?? directPosition)!
            : throw new InvalidOperationException("color-encoding-positioned-output-not-accepted");
        internal Action<string>? ExecutionProbeForTests
        {
            get; set;
        }
        internal bool DisableDirectPositionForTests
        {
            get; set;
        }
        internal bool UsedDirectPositionForTests
        {
            get; private set;
        }
        internal nint CaptureTextureIdentityForTests => texture?.NativePointer ?? 0;
        internal bool RetainsSourceGraph => source is not null;
        internal bool RetainsSourceGraphForTests => RetainsSourceGraph;
        internal Action? BeforeStateRestoreForTests
        {
            get; set;
        }
        internal Func<bool>? CompletionProbeForTests
        {
            get; set;
        }
        internal TimeSpan DrainTimeoutForTests { get; set; } = TimeSpan.FromSeconds(10);

        private ColorEncodingInputCapture(nint deviceIdentity, FrameRasterGeometry geometry)
        {
            this.deviceIdentity = deviceIdentity;
            Geometry = geometry;
            OutputGeometry = new(geometry.SemanticBounds, geometry.RasterBounds, geometry.LayoutBounds);
            Width = geometry.StorageWidth;
            Height = geometry.StorageHeight;
        }

        internal static ColorEncodingInputCapture Create(ID3D11Device1 device, ID2D1DeviceContext context,
            FrameBounds bounds)
            => Create(device, context, new FrameRasterGeometry(bounds, bounds));

        internal static ColorEncodingInputCapture Create(ID3D11Device1 device, ID2D1DeviceContext context,
            FrameRasterGeometry geometry, DirectXFrameIdentityOwner? knownIdentity = null)
        {
            ArgumentNullException.ThrowIfNull(device);
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(geometry);
            if (knownIdentity is not null)
            {
                knownIdentity.RequireNativeChain(device, context);
            }
            else
            {
                ValidateDevice(device.NativePointer, context);
            }

            var owner = new ColorEncodingInputCapture(device.NativePointer, geometry);
            owner.validationOwner = knownIdentity;
            owner.memoryBudget = DirectXResourceMemory.For(device, knownIdentity);
            try
            {
                owner.retainedDevice = device.QueryInterface<ID3D11Device1>();
                owner.completion = device.CreateQuery(QueryType.Event);
                return owner;
            }
            catch (Exception failure)
            {
                try
                {
                    owner.Dispose();
                }
                catch (Exception cleanup)
                {
                    var live = owner.GetNativeForIsolation();
                    if (live.Length != 0)
                    {
                        NativeResourceIsolation.Retain(live);
                    }

                    owner.DetachAfterIsolation();
                    throw new AggregateException(failure, cleanup);
                }
                throw;
            }
        }

        internal bool IsCompletedRgbSource(long epoch)
            => drawingView is null && validatedContext is not null && validatedQueue is not null
                && ProvesCompletedSubmission(validatedContext.NativePointer, validatedQueue.NativePointer, epoch);

        internal bool IsCompletedRgbPlacement(ID2D1Bitmap1 bitmap, long epoch)
            => IsCompletedRgbSource(epoch) && bitmap.NativePointer != 0
                && validationSnapshot?.NativePointer == bitmap.NativePointer && PositionedInputIdentity == bitmap.NativePointer;

        internal ID3D11ShaderResourceView RequireCompletedRgbSource(ID3D11DeviceContext1 queue, long epoch, int width, int height, long output)
        {
            if (!IsCompletedRgbSource(epoch) || validatedQueue!.NativePointer != queue.NativePointer || Width != width || Height != height || ResourceIdentity == output)
            {
                throw new InvalidOperationException("rgb-capture-source-mismatch");
            }

            return InputView;
        }

        internal bool IsValidatedBy(ColorEncodingCandidate candidate)
            => !closed && validatedQueue is not null && candidate.ProvesCapture(validatedQueue, this);
        // 数値の検証とは独立して、元のキャプチャ自体の完了を確認する。
        internal bool ProvesCompletedSubmission(nint context, nint queue, long epoch)
            => !closed && !executing && !stateDirty && captured && ProducerCompleted && !positionOnly
                && CompletionProbeForTests is null && SubmissionEpoch == epoch && submittedQueue == queue
                && validatedContext?.NativePointer == context && validatedQueue?.NativePointer == queue
                && texture is { NativePointer: not 0 } && retainedDevice is not null && !retainedDevice.DeviceRemovedReason.Failure;
        internal bool ProvesRetiredSubmission(nint queue, long epoch, ColorEncodingCandidate candidate)
            => !closed && !executing && !stateDirty && captured && ProducerCompleted
                && CompletionProbeForTests is null && SubmissionEpoch == epoch && submittedQueue == queue
                && IsValidatedBy(candidate);
        // 所有フレームのネイティブ読取り権限が有効な間だけ借用する。
        // 既存の FP32 テクスチャを共有し、完了や画素に関する証明は発行しない。
        // 完了した R32 キャプチャのビューを借用する。所有権は格納領域に残る。
        internal ID2D1Bitmap1? TryBorrowCompletedValidationBitmap(ID2D1DeviceContext context, long epoch)
            => BorrowValidationSnapshot(context, epoch, privateQueued: false, positioned: false) as ID2D1Bitmap1;
        internal ID2D1Image? TryBorrowValidationSnapshot(ID2D1DeviceContext context, long epoch)
            => BorrowValidationSnapshot(context, epoch, privateQueued: false);
        // ColorEncodingValidationBatch だけが、対応する未完了の最終段をこの専用キューの消費先に渡せる。
        // 外部へ公開する数値やフレームの証明には使わない。
        internal ID2D1Image? BorrowQueuedValidationSnapshot(ID2D1DeviceContext context, ID3D11DeviceContext1 queue,
            long epoch, ColorEncodingCandidate candidate, ColorEncodingValidationBatch batch)
            => batch.CoversPendingSnapshot(queue, this, candidate, epoch)
                ? BorrowValidationSnapshot(context, epoch, privateQueued: true) : null;
        internal ID2D1Image? BorrowQueuedRootSnapshot(ID2D1DeviceContext context, ID3D11DeviceContext1 queue)
        {
            RequireQueuedCapture(queue);
            return BorrowValidationSnapshot(context, SubmissionEpoch, privateQueued: true);
        }
        internal bool HasPendingRootSnapshot => captured && queryIssued && !ProducerCompleted;
        private ID2D1Image? BorrowValidationSnapshot(ID2D1DeviceContext context, long epoch, bool privateQueued, bool positioned = true)
        {
            if (closed || !captured || !privateQueued && !ProducerCompleted || stateDirty || executing || epoch != SubmissionEpoch
                || drawingView is not null || texture is null || validatedContext is null || validatedQueue is null
                || context.NativePointer == 0 || context.NativePointer != validatedContext.NativePointer
                || retainedDevice!.DeviceRemovedReason.Failure
                || Geometry.RasterBounds.Left != MathF.Truncate(Geometry.RasterBounds.Left)
                || Geometry.RasterBounds.Top != MathF.Truncate(Geometry.RasterBounds.Top))
            {
                return null;
            }

            if (validationSnapshot is null)
            {
                using var surface = texture.QueryInterface<IDXGISurface>();
                validationSnapshot = context.CreateBitmapFromDxgiSurface(surface, new BitmapProperties1(
                    new Vortice.DCommon.PixelFormat(Format.R32G32B32A32_Float, Vortice.DCommon.AlphaMode.Premultiplied), 96, 96, BitmapOptions.None));
            }
            if (!positioned || Geometry.RasterBounds.Left == 0 && Geometry.RasterBounds.Top == 0)
            {
                return validationSnapshot;
            }

            if (validationPosition is null)
            {
                validationPosition = new AffineTransform2D(context);
                validationPosition.SetValue((int)Property.Precision, BufferPrecision.PerChannel32Float);
                validationPosition.InterPolationMode = AffineTransform2DInterpolationMode.NearestNeighbor;
                validationPosition.BorderMode = BorderMode.Hard;
                validationPosition.TransformMatrix = Matrix3x2.CreateTranslation(Geometry.RasterBounds.Left, Geometry.RasterBounds.Top);
                validationPosition.SetInput(0, validationSnapshot, true);
                validationPositionGraph = validationPosition.Output;
            }
            var bounds = context.GetImageLocalBounds(validationPositionGraph!);
            return bounds.Left == Geometry.RasterBounds.Left && bounds.Top == Geometry.RasterBounds.Top
                && bounds.Right == Geometry.RasterBounds.Right && bounds.Bottom == Geometry.RasterBounds.Bottom
                    ? validationPositionGraph : null;
        }
        internal void Capture(ID2D1DeviceContext context, ID3D11DeviceContext1 immediate, ID2D1Image input,
            CancellationToken cancellationToken = default)
            => CaptureCore(context, immediate, input, cancellationToken, false, false);
        // 同じ即時キューは、CPU が完了を確認する前でもこのキャプチャを使用できる。
        // 通常の InputView の公開は、このキャプチャのクエリで完了を確認するまで待つ。
        internal void CaptureQueued(ID2D1DeviceContext context, ID3D11DeviceContext1 immediate, ID2D1Image input)
            => CaptureCore(context, immediate, input, CancellationToken.None, false, true);

        internal void CaptureDrawingQueued(ID2D1DeviceContext context, ID3D11DeviceContext1 immediate,
            ID2D1Image input, ID2D1Bitmap1 destination, ID3D11ShaderResourceView destinationView)
        {
            ArgumentNullException.ThrowIfNull(destination);
            ArgumentNullException.ThrowIfNull(destinationView);
            if (closed || submitted || executing || source is not null || drawingView is not null)
            {
                throw new InvalidOperationException("color-encoding-capture-already-used");
            }

            ValidateContexts(context, immediate);
            drawingView = destinationView.QueryInterface<ID3D11ShaderResourceView>();
            CaptureCore(context, immediate, input, CancellationToken.None, false, true, destination);
        }
        internal ID3D11ShaderResourceView InputViewForQueuedExecution(ID3D11DeviceContext1 immediate)
        {
            RequireQueuedCapture(immediate);
            return (drawingView ?? view)!;
        }
        internal void CompleteQueuedCapture(ID3D11DeviceContext1 immediate, bool submitPending = false, ColorEncodingCandidate? completedCandidate = null)
        {
            RequireQueuedCapture(immediate);
            if (ProducerCompleted)
            {
                return;
            }

            if (completedCandidate is not null && CompletionProbeForTests is null && completedCandidate.CompletionProbeForTests is null)
            {
                if (!completedCandidate.ProvesCapture(immediate, this))
                {
                    throw new InvalidOperationException("color-encoding-capture-proof-mismatch");
                }

                ProducerCompleted = true;
                return;
            }
            // 通常の呼び出し元は、後続候補のクエリでキューの完了をすでに確認している。
            // その送信より前に失敗した場合は、キューが停止したまま待たず、未送信のキャプチャを明示的に送信する。
            if (submitPending)
            {
                immediate.Flush();
            }

            Drain(immediate);
        }
        internal void CompleteQueuedRootCapture(ID3D11DeviceContext1 immediate)
        {
            RequireQueuedCapture(immediate);
            if (ProducerCompleted)
            {
                return;
            }
            // 同梱プレビューが先に同じキューを Flush した場合は、Flush と反復待機を増やさない。
            if (CompletionProbeForTests is null
                && immediate.GetData(completion!, AsyncGetDataFlags.DoNotFlush, out int complete) && complete != 0)
            {
                ProducerCompleted = true;
                return;
            }
            CompleteQueuedCapture(immediate, submitPending: true);
        }
        private void RequireQueuedCapture(ID3D11DeviceContext1 immediate)
        {
            ArgumentNullException.ThrowIfNull(immediate);
            if (closed || !captured || !queryIssued || executing || stateDirty
                || immediate.NativePointer == 0 || submittedQueue != immediate.NativePointer)
            {
                throw new InvalidOperationException("color-encoding-queued-capture-not-ready");
            }
            // BindContextsForReuse が、検証済みの同じ即時キューを所有する。
            // その場合も上のキャプチャ固有の送信と完了の確認を行う。
            if (validatedQueue is not null && validatedQueue.NativePointer == immediate.NativePointer)
            {
                if (retainedDevice!.DeviceRemovedReason.Failure)
                {
                    throw new InvalidOperationException("color-encoding-device-removed");
                }

                return;
            }
            QueuedDeviceInspectionCountForTests++;
            using var device = immediate.Device.QueryInterface<ID3D11Device1>();
            if (immediate.ContextType != DeviceContextType.Immediate || device.NativePointer != deviceIdentity)
            {
                throw new InvalidOperationException("color-encoding-device-mismatch");
            }
        }
        internal int QueuedDeviceInspectionCountForTests
        {
            get; private set;
        }
        // 空であることを確認したタイムラインも、論理キャンバスの寸法は正の値を持つ。
        // ネイティブの範囲が空であることを再確認し、透明な画素だけを実体化する。
        internal void CaptureTransparentCanvas(ID2D1DeviceContext context, ID3D11DeviceContext1 immediate, ID2D1Image input, CancellationToken cancellationToken)
            => CaptureCore(context, immediate, input, cancellationToken, true, false);
        // 範囲を広げて入力を参照する空間エフェクトのため、元のグラフはそのまま保持する。
        // クロップするのは出力先の割り当てとラスタライズだけ。
        internal void CaptureRegion(ID2D1DeviceContext context, ID3D11DeviceContext1 immediate, ID2D1Image input, FrameBounds sourceDrawingBounds, FrameBounds sourceRasterBounds)
        {
            var roi = Geometry.DrawingBounds;
            if (!sourceDrawingBounds.IsValid || !sourceRasterBounds.IsValid
                || sourceRasterBounds.Left > sourceDrawingBounds.Left || sourceRasterBounds.Top > sourceDrawingBounds.Top || sourceRasterBounds.Right < sourceDrawingBounds.Right || sourceRasterBounds.Bottom < sourceDrawingBounds.Bottom
                || roi.Left < sourceRasterBounds.Left || roi.Top < sourceRasterBounds.Top || roi.Right > sourceRasterBounds.Right || roi.Bottom > sourceRasterBounds.Bottom)
            {
                throw new ArgumentException("color-encoding-crop-outside-source");
            }

            CaptureCore(context, immediate, input, CancellationToken.None, false, false, expectedSourceBounds: sourceDrawingBounds);
        }
        private void CaptureCore(ID2D1DeviceContext context, ID3D11DeviceContext1 immediate, ID2D1Image input, CancellationToken cancellationToken, bool transparentCanvas, bool queueOnly, ID2D1Bitmap1? drawingTarget = null, FrameBounds? expectedSourceBounds = null)
        {
            ArgumentNullException.ThrowIfNull(input);
            if (closed || submitted || executing || source is not null)
            {
                throw new InvalidOperationException("color-encoding-capture-already-used");
            }

            ValidateContexts(context, immediate);
            cancellationToken.ThrowIfCancellationRequested();
            if (drawingTarget is null)
            {
                EnsureCaptureSurface(context);
            }

            captureTileSize = context.RenderingControls.TileSize;
            submittedQueue = immediate.NativePointer;
            source = input.QueryInterface<ID2D1Image>();
            Execute(context, immediate, drawingTarget ?? target!, () =>
            {
                var actual = context.GetImageLocalBounds(source);
                var actualBounds = new FrameBounds(actual.Left, actual.Top, actual.Right, actual.Bottom);
                if (transparentCanvas ? !FrameRasterGeometry.IsEmpty(actualBounds) : actualBounds != (expectedSourceBounds ?? Geometry.DrawingBounds))
                {
                    throw new InvalidOperationException("color-encoding-input-drawing-bounds-mismatch");
                }

                context.Clear(new Color4(0, 0, 0, 0));
                // 元の整数画素グリッドでネイティブグラフを一回だけ評価する。
                // 整数分の平行移動で変えるのは格納座標だけで、元の画素の小数部分の被覆率は維持する。
                context.Transform = Matrix3x2.CreateTranslation(-Geometry.RasterBounds.Left, -Geometry.RasterBounds.Top);
                if (!transparentCanvas)
                {
                    context.DrawImage(source, null, null, InterpolationMode.NearestNeighbor, CompositeMode.SourceCopy);
                }

                ExecutionProbeForTests?.Invoke("after-capture");
            }, cancellationToken, queueOnly);
            captured = true;
        }

        internal void PrepareCaptureSurface(ID2D1DeviceContext context)
        {
            RequireRetired();
            EnsureCaptureSurface(context);
        }

        private void EnsureCaptureSurface(ID2D1DeviceContext context)
        {
            // 検証済み面を再利用する場合は FP16 の候補を配置するだけ。
            // ラスタライズが必要なグラフに限って FP32 キャプチャを割り当て、その後の再利用のために保持する。
            // 作成に失敗しても再試行・破棄できるよう、途中まで割り当てた資源も保持する。
            if (texture is null)
            {
                var claim = DirectXResourceMemory.Reserve(memoryBudget, checked((long)Width * Height * 16), 0, "encoding-capture");
                try
                {
                    texture = retainedDevice!.CreateTexture2D(new Texture2DDescription(Format.R32G32B32A32_Float,
                        Width, Height, mipLevels: 1, bindFlags: BindFlags.ShaderResource | BindFlags.RenderTarget));
                    claim?.Commit();
                    textureClaim = claim;
                }
                catch { claim?.Dispose(); throw; }
            }
            view ??= retainedDevice!.CreateShaderResourceView(texture);
            if (target is not null)
            {
                return;
            }

            using var surface = texture.QueryInterface<IDXGISurface>();
            target = context.CreateBitmapFromDxgiSurface(surface, new BitmapProperties1(
                new Vortice.DCommon.PixelFormat(Format.R32G32B32A32_Float, Vortice.DCommon.AlphaMode.Premultiplied),
                96, 96, BitmapOptions.Target | BitmapOptions.CannotDraw));
        }

        // 候補のビットマップは変更不可で、消費側の後片付けが済むまで親スロットが保持する。
        // すでに被覆率が反映された境界画素もすべて保持する。ジオメトリは別に渡し、ここでは小数座標の範囲を再適用しない。
        // 再適用すると、被覆率を二重に掛けたり、部分的に覆われた画素を失ったりする。
        internal void PreparePositionOnly(ID2D1DeviceContext context, ID3D11DeviceContext1 immediate)
        {
            if (closed || submitted || captured || executing || stateDirty || positionAttempted || positioned is not null)
            {
                throw new InvalidOperationException("color-encoding-position-not-ready");
            }

            ValidateContexts(context, immediate);
            positionOnly = true;
        }
        internal void PositionOutput(ID2D1DeviceContext context, ID3D11DeviceContext1 immediate, ID2D1Bitmap1 output,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(output);
            if (closed || (!positionOnly && (!captured || !ProducerCompleted)) || stateDirty || executing || positionAttempted || positionedAccepted || positioned is not null)
            {
                throw new InvalidOperationException("color-encoding-position-not-ready");
            }

            ValidateContexts(context, immediate);
            cancellationToken.ThrowIfCancellationRequested();
            var size = output.PixelSize;
            if (size.Width != Width || size.Height != Height)
            {
                throw new InvalidOperationException("color-encoding-position-storage-mismatch");
            }

            output.GetDpi(out var dpiX, out var dpiY);
            if (!DisableDirectPositionForTests && dpiX == 96 && dpiY == 96 && Geometry.RasterBounds == new FrameBounds(0, 0, Width, Height)
                && Geometry.SemanticBounds == Geometry.RasterBounds && Geometry.DrawingBounds == Geometry.RasterBounds)
            {
                if (directPosition is null || directPosition.NativePointer == 0 || directPositionSource != output.NativePointer)
                {
                    // 古いキャッシュの解放に失敗しても、新しい参照を回収できるように保持する。
                    positioned = output.QueryInterface<ID2D1Image>();
                    positionAttempted = true;
                    directPosition?.Dispose();
                    directPosition = positioned;
                    positioned = null;
                    directPositionSource = output.NativePointer;
                }
                positionAttempted = true;
                PositionedInputIdentity = output.NativePointer;
                UsedDirectPositionForTests = true;
                ExecutionProbeForTests?.Invoke("after-position");
                cancellationToken.ThrowIfCancellationRequested();
                positionedAccepted = true;
                return;
            }
            var command = context.CreateCommandList();
            positioned = command;
            positionAttempted = true;
            WithState(context, positioned, () =>
            {
                context.PrimitiveBlend = PrimitiveBlend.SourceOver;
                context.BeginDraw();
                context.PushAxisAlignedClip(Rectangle(Geometry.RasterBounds), AntialiasMode.Aliased);
                try
                {
                    context.DrawImage(output, new Vector2(Geometry.RasterBounds.Left, Geometry.RasterBounds.Top),
                        InterpolationMode.NearestNeighbor, CompositeMode.SourceOver);
                }
                finally { context.PopAxisAlignedClip(); context.EndDraw().CheckError(); }
                ExecutionProbeForTests?.Invoke("after-position");
            });
            command.Close().CheckError();
            // グラフを作成するだけでは Draw は送信されない。最初の評価は消費側の FrameUse が担当する。
            cancellationToken.ThrowIfCancellationRequested();
            PositionedInputIdentity = output.NativePointer;
            positionedAccepted = true;
        }

        internal void RecordIndependentLayout(ID2D1DeviceContext context, ID2D1CommandList destination, ID2D1Image image, FrameBounds bounds)
            => RecordIndependentLayoutCore(context, destination, image, bounds, null);
        internal void RecordQueuedRootLayout(ID2D1DeviceContext context, ID3D11DeviceContext1 queue, ID2D1CommandList destination, ID2D1Image image, FrameBounds bounds)
            => RecordIndependentLayoutCore(context, destination, image, bounds, queue);
        private void RecordIndependentLayoutCore(ID2D1DeviceContext context, ID2D1CommandList destination, ID2D1Image image, FrameBounds bounds, ID3D11DeviceContext1? queue)
        {
            if (queue is null)
            {
                RequireRetired();
            }
            else
            {
                // 画像を読み出さず、同じコンテキストで後段が評価する配置だけを記録する。
                if ((validationPositionGraph ?? validationSnapshot)?.NativePointer != image.NativePointer
                    || context.NativePointer != validatedContext?.NativePointer)
                {
                    throw new InvalidOperationException("Queued root layout does not match its FP32 snapshot.");
                }
                RequireQueuedCapture(queue);
            }
            WithState(context, destination, () =>
            {
                context.BeginDraw();
                try
                {
                    context.DrawImage(image, new Vector2(bounds.Left, bounds.Top), Rectangle(bounds), InterpolationMode.NearestNeighbor, CompositeMode.SourceCopy);
                }
                finally { context.EndDraw().CheckError(); }
            });
            destination.Close().CheckError();
        }
        private void Execute(ID2D1DeviceContext context, ID3D11DeviceContext1 immediate, ID2D1Image destination,
            Action draw, CancellationToken cancellationToken, bool queueOnly)
        {
            executing = true;
            try
            {
                try
                {
                    WithState(context, destination, () =>
                    {
                        SubmissionEpoch = checked(SubmissionEpoch + 1);
                        submitted = true;
                        queryIssued = false;
                        ProducerCompleted = false;
                        context.BeginDraw();
                        Exception? failure = null;
                        try
                        {
                            draw();
                        }
                        catch (Exception error) { failure = error; }
                        try
                        {
                            context.EndDraw().CheckError();
                        }
                        catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
                        if (failure is not null)
                        {
                            ExceptionDispatchInfo.Capture(failure).Throw();
                        }
                    });
                    if (queueOnly)
                    {
                        // 同じキュー上で、候補の前にこのキャプチャの進行位置を記録する。
                        // 候補の既存の Flush と完了待ちで両方を送信するが、このキャプチャの証明は自身の GetData で得る。
                        queryIssued = true;
                        immediate.End(completion!);
                        ExecutionProbeForTests?.Invoke("capture-query-queued");
                    }
                    else
                    {
                        Drain(immediate);
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                }
                catch (Exception failure)
                {
                    if (submitted && !ProducerCompleted)
                    {
                        try
                        {
                            if (queueOnly && queryIssued)
                            {
                                immediate.Flush();
                            }

                            Drain(immediate);
                        }
                        catch (Exception drainFailure) { throw new AggregateException(failure, drainFailure); }
                    }
                    throw;
                }
            }
            finally { executing = false; }
        }

        private void WithState(ID2D1DeviceContext context, ID2D1Image destination, Action draw)
        {
            var transform = context.Transform;
            var units = context.UnitMode;
            var controls = context.RenderingControls;
            var blend = context.PrimitiveBlend;
            context.GetDpi(out var dpiX, out var dpiY);
            previousTarget = context.Target;
            stateDirty = true;
            Exception? failure = null;
            try
            {
                context.Target = destination;
                context.Transform = Matrix3x2.Identity;
                context.UnitMode = UnitMode.Pixels;
                context.SetDpi(96, 96);
                context.RenderingControls = new RenderingControls { BufferPrecision = BufferPrecision.PerChannel32Float, TileSize = controls.TileSize };
                context.PrimitiveBlend = PrimitiveBlend.Copy;
                draw();
            }
            catch (Exception error) { failure = error; }
            var restoreErrors = new List<Exception>();
            Restore(() => BeforeStateRestoreForTests?.Invoke());
            Restore(() => context.Target = previousTarget);
            Restore(() => context.Transform = transform);
            Restore(() => context.UnitMode = units);
            Restore(() => context.SetDpi(dpiX, dpiY));
            Restore(() => context.RenderingControls = controls);
            Restore(() => context.PrimitiveBlend = blend);
            if (restoreErrors.Count == 0)
            {
                try
                {
                    previousTarget?.Dispose();
                    previousTarget = null;
                    stateDirty = false;
                }
                catch (Exception error) { restoreErrors.Add(error); }
            }
            if (restoreErrors.Count != 0)
            {
                if (failure is not null)
                {
                    restoreErrors.Insert(0, failure);
                }

                throw new AggregateException("color-encoding-capture-state-restoration", restoreErrors);
            }
            if (failure is not null)
            {
                ExceptionDispatchInfo.Capture(failure).Throw();
            }

            void Restore(Action action)
            {
                try
                {
                    action();
                }
                catch (Exception error) { restoreErrors.Add(error); }
            }
        }

        private void Drain(ID3D11DeviceContext1 context)
        {
            if (!queryIssued)
            {
                queryIssued = true;
                context.End(completion!);
                context.Flush();
            }
            var timer = Stopwatch.StartNew();
            while (true)
            {
                var complete = CompletionProbeForTests is { } probe ? probe()
                    : context.GetData(completion!, AsyncGetDataFlags.DoNotFlush, out int value) && value != 0;
                if (complete)
                {
                    ProducerCompleted = true;
                    return;
                }
                if (retainedDevice!.DeviceRemovedReason.Failure)
                {
                    throw new InvalidOperationException("color-encoding-device-removed");
                }

                if (timer.Elapsed >= DrainTimeoutForTests)
                {
                    throw new TimeoutException("color-encoding-capture-completion-unknown");
                }

                Thread.Yield();
            }
        }
        private static RawRectF Rectangle(FrameBounds bounds) => new(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
        private static void ValidateDevice(nint deviceIdentity, ID2D1DeviceContext context)
        {
            using var device = context.Device;
            using var device2 = device.QueryInterface<ID2D1Device2>();
            using var dxgi = device2.DxgiDevice;
            using var actual = dxgi.QueryInterface<ID3D11Device1>();
            if (actual.NativePointer != deviceIdentity)
            {
                throw new InvalidOperationException("color-encoding-device-mismatch");
            }
        }
        // 再利用可能な作業領域だけで有効にする。独立した参照を保持してネイティブポインターの再利用を防ぐ。
        internal void BindContextsForReuse(ID2D1DeviceContext context, ID3D11DeviceContext1 immediate)
        {
            RequireRetired();
            if (validatedContext is not null || validatedQueue is not null)
            {
                throw new InvalidOperationException("capture-context-already-bound");
            }

            ValidateContexts(context, immediate);
            validatedContext = context.QueryInterface<ID2D1DeviceContext>();
            validatedQueue = immediate.QueryInterface<ID3D11DeviceContext1>();
        }
        private void ValidateContexts(ID2D1DeviceContext context, ID3D11DeviceContext1 immediate)
        {
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(immediate);
            if (validationOwner is not null)
            {
                validationOwner.RequireNativeChain(retainedDevice!, context, immediate);
                return;
            }
            if (validatedContext is not null && validatedQueue is not null &&
                context.NativePointer != 0 && context.NativePointer == validatedContext.NativePointer &&
                immediate.NativePointer != 0 && immediate.NativePointer == validatedQueue.NativePointer)
            {
                if (retainedDevice!.DeviceRemovedReason.Failure)
                {
                    throw new InvalidOperationException("color-encoding-device-removed");
                }

                return;
            }
            ValidateDevice(deviceIdentity, context);
            using var device = immediate.Device.QueryInterface<ID3D11Device1>();
            if (immediate.ContextType != DeviceContextType.Immediate || device.NativePointer != deviceIdentity)
            {
                throw new InvalidOperationException("color-encoding-device-mismatch");
            }
        }
        internal ComObject[] GetNativeForIsolation() => new ComObject?[]
            { positioned, directPosition, previousTarget, source, target, validationSnapshot, validationPositionGraph, validationPosition, completion, drawingView, view, texture, retainedDevice, validatedContext, validatedQueue }
            .Where(value => value is not null && value.NativePointer != 0).Cast<ComObject>().ToArray();
        internal void IsolateMemory() => textureClaim?.Isolate();
        internal void DetachAfterIsolation()
        {
            textureClaim?.Isolate();
            textureClaim = null;
            DetachNativeFields();
        }
        private void DetachNativeFields()
        {
            closed = true;
            positioned = null;
            directPosition = null;
            directPositionSource = 0;
            previousTarget = null;
            source = null;
            target = null;
            validationSnapshot = null;
            validationPositionGraph = null;
            validationPosition = null;
            completion = null;
            drawingView = null;
            view = null;
            texture = null;
            retainedDevice = null;
            validatedContext = null;
            validatedQueue = null;
        }
        internal void ResetAfterRetirement()
        {
            RequireRetired();
            positioned?.Dispose();
            positioned = null;
            source?.Dispose();
            source = null;
            drawingView?.Dispose();
            drawingView = null;
            submitted = queryIssued = captured = positionedAccepted = ProducerCompleted = false;
            submittedQueue = 0;
            positionOnly = positionAttempted = false;
            PositionedInputIdentity = 0;
            UsedDirectPositionForTests = false;
            ExecutionProbeForTests = null;
            BeforeStateRestoreForTests = null;
            CompletionProbeForTests = null;
            DrainTimeoutForTests = TimeSpan.FromSeconds(10);
        }
        // 生成側の完了を確認すると、実体化済みキャプチャは元のグラフに依存しなくなる。
        // 配置した出力と検証状態は保持する。
        internal void DetachCompletedSource()
        {
            RequireRetired();
            if (!captured || !ProducerCompleted || positionOnly)
            {
                throw new InvalidOperationException("capture-source-detach-without-completion");
            }

            source?.Dispose();
            source = null;
        }
        internal void RequireRetired()
        {
            if (closed || executing || stateDirty || (submitted && !ProducerCompleted))
            {
                throw new InvalidOperationException("color-encoding-capture-not-retired");
            }
        }
        public void Dispose()
        {
            if (closed)
            {
                return;
            }

            if (executing || stateDirty || (submitted && !ProducerCompleted))
            {
                throw new InvalidOperationException("color-encoding-capture-completion-unknown");
            }

            List<Exception>? errors = null;
            foreach (var value in GetNativeForIsolation())
            {
                try
                {
                    value.Dispose();
                }
                catch (Exception error) { (errors ??= []).Add(error); }
            }

            if (errors is not null)
            {
                throw new AggregateException("color-encoding-capture-cleanup", errors);
            }

            textureClaim?.Dispose();
            textureClaim = null;
            DetachAfterIsolation();
        }
    }

}
