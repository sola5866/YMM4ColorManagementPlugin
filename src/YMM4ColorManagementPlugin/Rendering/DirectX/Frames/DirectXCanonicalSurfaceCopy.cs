using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using System.Diagnostics;
using SharpGen.Runtime;
using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames
{
    /// <summary>配置済みまたは受け渡し用の変更不可のコピーです。
    /// コピー元の評価権限とコピー先の Update 権限は別々に扱い、コピー元のヘッダーの色定義を付け替えません。
    /// 受理したコピーが所有するのは新しいストレージだけで、上流グラフへの循環参照は作りません。</summary>
    internal static class DirectXCanonicalSurfaceCopy
    {
        internal const string VideoPlacementGraph = "native-video-rgb-placement-graph";
        private static readonly object failureGate = new(); private static readonly HashSet<IDisposable> failed = [];
        internal static Action<string>? StepForTests;
        internal static Action<string, DirectXCompletionMarker>? ConfigureMarkerForTests;
        internal static Action<IDisposable>? BeforeReturnForTests;
        internal static Action<DirectXCanonicalCopyResources>? ConfigureResourcesForTests;
        internal static int FailedReturnCountForTests
        {
            get
            {
                lock (failureGate)
                {
                    return failed.Count;
                }
            }
        }
        private static readonly ColorDefinitionView canonicalDefinitions = new(SharedColorPresetCatalog.GetBuiltIn());
        private static readonly Lazy<GpuEncodingProgram> canonical = new(() => GpuEncodingProgram.GenerateForRuntime(ColorEncodingCompiler.Compile(
            canonicalDefinitions, SharedColorPresetCatalog.GetBuiltIn().GetDocument("bt2020-d65-linear").Reference(DefinitionScope.Catalog))));
        internal static void PrepareCopyBytecode(CancellationToken cancellation)
            => ColorEncodingResources.PrepareBytecode(canonical.Value, ColorEncodingDirection.Decode, identity: true, cancellation: cancellation, numericStorage: ColorEncodingNumericStorage.Rgb32);
        internal static DirectXTransformOutputLease ImportPublication(DirectXTransformOutputLease source,
            ID2D1DeviceContext sourceContext, IFrameReadTicket sourceRead, DirectXFrameIdentityOwner destinationIdentity,
            ID2D1DeviceContext destinationContext, IFrameUpdateReadAuthority destination, IFrameUseFactory uses, Action requireSourceCurrent, EffectColorDescription rgbOutput,
            bool allowPlacementGraph = false)
        {
            var header = source.Info;
            var sourceIdentity = source.RequireProducerIdentity(sourceContext, header);
            ArgumentNullException.ThrowIfNull(rgbOutput);
            if (header.Frame.Domain != ExecutionDomain.Input || header.Stage != FrameStage.SourceRgb || header.PixelFormat != PixelFormat.Rgba32Float ||
                destination.Frame.Domain is not (ExecutionDomain.Preview or ExecutionDomain.Export))
            {
                throw new InvalidOperationException("Canonical import requires Input publication and a root Update.");
            }

            var alias = source.TryImportCompletedRgbSurface(sourceContext, sourceRead, destinationIdentity, destinationContext, destination, uses, requireSourceCurrent, rgbOutput, allowPlacementGraph);
            if (alias is not null)
            {
                return alias;
            }

            var known = header.Color;
            var color = rgbOutput.Encoding.Equals(header.PixelEncoding) && rgbOutput.Pixels == header.Encoding && rgbOutput.RgbSemantics == header.RgbSemantics ? known :
                RgbFrameDescriptionResolver.Freeze(known.Definitions, rgbOutput.Encoding, rgbOutput.Pixels, rgbOutput.RgbSemantics!);
            return Copy(source, sourceIdentity, sourceContext, sourceRead, null, destinationIdentity, destinationContext, destination, null, uses, requireSourceCurrent, "native-video-canonical-transfer", rgbOutput: rgbOutput, rgbColor: color);
        }
        internal static DirectXTransformOutputLease? TryPlaceAcceptedIntegerRgb(DirectXTransformOutputLease input,
            ID2D1DeviceContext context, VideoFileSourceUpdateContext update, Matrix3x2 transform)
        {
            if (!IsIntegerTranslation(transform))
            {
                return null;
            }

            // 受理済みのコピー元は、変更不可の独立した公開スロットを所有する。
            // そのスロットを保持すると、提供側が次の出力に進んだ後もスロットを再使用されない。
            var header = input.Info;
            var identity = input.RequireProducerIdentity(context, header);
            update.RequireCurrent();
            if (header.Stage != FrameStage.SourceRgb || header.Frame != update.Frame || header.Binding != update.Binding || header.Context != update.Context)
            {
                throw new InvalidOperationException("Video placement graph source does not match its update.");
            }

            using var bitmap = input.RetainNativeImage(context);
            if (input.GetValidatedGraph(context, header, bitmap) is not { IsAcceptedSource: true })
            {
                return null;
            }

            using var affine = new Vortice.Direct2D1.Effects.AffineTransform2D(context);
            affine.TransformMatrix = transform;
            affine.BorderMode = Vortice.Direct2D1.BorderMode.Hard;
            affine.SetInput(0, bitmap, true);
            using var graph = affine.Output;
            var bounds = context.GetImageLocalBounds(graph);
            var placed = new FrameBounds(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
            var raster = new FrameBounds(header.RasterBounds.Left + transform.M31, header.RasterBounds.Top + transform.M32,
                header.RasterBounds.Right + transform.M31, header.RasterBounds.Bottom + transform.M32);
            if (placed != raster || (double)raster.Right - raster.Left != header.Storage.Width
                || (double)raster.Bottom - raster.Top != header.Storage.Height)
            {
                return null;
            }

            return input.CreateIntegerVideoPlacement(identity, context, header, bitmap, graph, raster, update);
        }

        private static bool IsIntegerTranslation(Matrix3x2 transform)
            => transform.M11 == 1 && transform.M22 == 1 && transform.M12 == 0 && transform.M21 == 0
            && float.IsFinite(transform.M31) && float.IsFinite(transform.M32)
            && transform.M31 == MathF.Floor(transform.M31) && transform.M32 == MathF.Floor(transform.M32);

        internal static DirectXTransformOutputLease PlaceNativeRgb(DirectXTransformOutputLease input, ID2D1DeviceContext context,
            VideoFileSourceUpdateContext update, Matrix3x2 transform, IFrameUseFactory uses, VideoSamplingPreparation sampling)
        {
            var header = input.Info;
            var identity = input.RequireProducerIdentity(context, header);
            if (header.Stage != FrameStage.SourceRgb || header.Frame != update.Frame || header.Context != update.Context || header.Binding != update.Binding
                || new[] { transform.M11, transform.M12, transform.M21, transform.M22, transform.M31, transform.M32 }.Any(value => !float.IsFinite(value)))
            {
                throw new InvalidOperationException("Native RGB geometry source mismatch");
            }
            // この入口には同じ Update の復号受付を通った発行元だけを渡す。
            var description = header.Color;
            if (description.Definitions is not ColorDefinitionView
                && !RgbFrameDescriptionResolver.Matches(description.Definitions, description.Encoding, description.Pixels, description.Semantics))
            {
                throw new InvalidDataException("source-rgb-description-mismatch");
            }

            var actual = new EffectColorDescription(description.Encoding, description.Pixels, new(description.Semantics.ReferenceKind,
                description.Pixels.ReferenceWhite, description.Pixels.NominalPeak), EffectSignalKind.Other)
            {
                RgbSemantics = description.Semantics
            };
            var integralTranslation = IsIntegerTranslation(transform);
            // 画素境界にそろえた平行移動には色変換の往復が不要。
            // 補間が必要な配置は線形 FP32 で行い、その後で元の座標へ戻す。
            var programs = integralTranslation ? null : sampling.Prepare(description);
            if (!input.Use.TryHoldUpdate(header.Frame, header.Context, out var hold))
            {
                throw new InvalidOperationException("Native RGB geometry Update closed");
            }

            var errors = new List<Exception>();
            DirectXTransformOutputLease? linear = null, scaled = null, result = null;
            IFrameUpdateHold? linearHold = null, scaledHold = null;
            ID2D1Image Geometry(ID2D1Image image)
            {
                using var affine = new Vortice.Direct2D1.Effects.AffineTransform2D(context);
                affine.TransformMatrix = transform;
                affine.SetInput(0, image, true);
                return affine.Output;
            }
            try
            {
                if (integralTranslation)
                {
                    result = Copy(input, identity, context, null, hold, identity, context, update, Geometry, uses, () => update.RequireCurrent(),
                    "native-video-rgb-geometry", rgbOutput: actual, rgbStage: FrameStage.SourceRgb, rgbColor: description, integerVideoPlacement: true);
                }
                else
                {
                    var peak = description.Semantics.Luminance == RgbLuminanceState.RelativeWhite ? 100 : description.Pixels.NominalPeak;
                    linear = Copy(input, identity, context, null, hold, identity, context, update, null, uses, () => update.RequireCurrent(), "native-video-rgb-sampling-decode", nominalPeakNits: peak, decodeProgram: programs!.Decode);
                    if (!linear.Use.TryHoldUpdate(header.Frame, header.Context, out linearHold))
                    {
                        throw new InvalidOperationException("Native RGB linear geometry closed");
                    }

                    scaled = Copy(linear, identity, context, null, linearHold, identity, context, update, Geometry, uses, () => update.RequireCurrent(), "native-video-rgb-linear-sampling", nominalPeakNits: peak);
                    if (!scaled.Use.TryHoldUpdate(header.Frame, header.Context, out scaledHold))
                    {
                        throw new InvalidOperationException("Native RGB sampled geometry closed");
                    }

                    result = Copy(scaled, identity, context, null, scaledHold, identity, context, update, null, uses, () => update.RequireCurrent(), "native-video-rgb-sampling-encode",
                        decodeProgram: programs!.Encode, rgbOutput: actual, rgbStage: FrameStage.SourceRgb, programDirection: ColorEncodingDirection.Encode, rgbColor: description);
                }
            }
            catch (Exception error) { errors.Add(error); }
            Return(scaledHold, errors);
            Return(linearHold, errors);
            Return(scaled, errors);
            Return(linear, errors);
            Return(hold, errors);
            if (errors.Count != 0)
            {
                Return(result, errors);
                Throw(errors);
            }
            return result!;
        }

        // 選択された動画ソースに属する数値計画とシェーダー。現在の画像と GPU 資源は保持しない。
        internal sealed class VideoSamplingPreparation
        {
            internal sealed record Programs(GpuEncodingProgram Decode, GpuEncodingProgram Encode);
            private readonly ColorEncodingPlanCache plans = new();
            private RgbColorDescription? previousColor;
            private Programs? previousPrograms;

            internal Programs Prepare(RgbColorDescription color)
            {
                lock (plans)
                {
                    var frozen = color.Definitions is ColorDefinitionView;
                    if (frozen && ReferenceEquals(previousColor, color))
                    {
                        return previousPrograms!;
                    }

                    var source = plans.Compile(color.Definitions, color.Encoding.Definition!, color.Encoding.Parameters, requireInverse: true);
                    if (frozen && previousPrograms is { } existing && ReferenceEquals(existing.Decode.Plan, source)
                        && existing.Encode.ResolvedDescription == color.Pixels)
                    {
                        previousColor = color;
                        return existing;
                    }
                    var selected = GpuEncodingProgram.GenerateRgbConversion(canonical.Value.Plan, source, color.Pixels)
                        ?? throw new NotSupportedException("native-video-geometry-conversion-unavailable");
                    var programs = new Programs(GpuEncodingProgram.GenerateRgbDecode(source), selected);
                    if (frozen)
                    {
                        previousColor = color;
                        previousPrograms = programs;
                    }
                    return programs;
                }
            }
        }
        private static DirectXTransformOutputLease Copy(IColorFrame source, DirectXFrameIdentityOwner sourceIdentity,
            ID2D1DeviceContext sourceContext, IFrameReadTicket? read, IFrameUpdateHold? hold, DirectXFrameIdentityOwner identity,
            ID2D1DeviceContext context, IFrameUpdateReadAuthority destination, Func<ID2D1Image, ID2D1Image>? graphFactory,
            IFrameUseFactory uses, Action requireSourceCurrent, string provenance, double? nominalPeakNits = null,
            GpuEncodingProgram? decodeProgram = null, EffectColorDescription? rgbOutput = null,
            FrameStage rgbStage = FrameStage.ProcessedRgb, ColorEncodingDirection programDirection = ColorEncodingDirection.Decode, RgbColorDescription? rgbColor = null, bool integerVideoPlacement = false)
        {
            var frozen = source.Info;
            var floatPixels = new PixelEncoding(ColorPrimaries.Bt2020, ColorTransfer.Linear, ColorMatrix.IdentityRgb, ColorRange.FloatUnbounded,
                100, nominalPeakNits ?? frozen.Encoding.NominalPeak, 100, AlphaMode.Premultiplied, true, true, false);
            var floatMeaning = new RgbColorSemantics(EffectReferenceKind.DisplayReferred, RgbLuminanceState.Absolute, true);
            var outputColor = rgbOutput is not null ? rgbColor :
                frozen.ColorOrNull is { } known && frozen.PixelEncoding.IsCanonical && frozen.Encoding == floatPixels && frozen.RgbSemantics == floatMeaning ? known :
                RgbFrameDescriptionResolver.Freeze(canonicalDefinitions, ColorEncoding.Canonical, floatPixels, floatMeaning);
            var errors = new List<Exception>();
            var storage = new Storage();
            DirectXTransformOutputLease? result = null;
            DirectXTransformOutputLease.Consumer? consumer = null;
            IColorFrame? retained = null;
            DirectXCompletionMarker? sourceMarker = null, producer = null;
            ID2D1Multithread? protection = null;
            var entered = false;
            var rawCapture = false;
            DirectXValidatedSurface? outputSurface = null;
            try
            {
                Check();
                retained = FrameBorrow.RetainExact(source);
                if (sourceIdentity.NativeD2dDeviceIdentity != identity.NativeD2dDeviceIdentity || sourceIdentity.Stamp.DeviceId != identity.Stamp.DeviceId || sourceIdentity.Stamp.QueueId != identity.Stamp.QueueId)
                {
                    throw new InvalidOperationException("Canonical transfer requires the same native device and queue.");
                }

                storage.NativeUse = identity.RetainUse();
                storage.Owner = identity;
                storage.Workspace = identity.AcquireCanonicalCopy(context);
                storage.Workspace.RequireProtected();
                protection = storage.Workspace.Protection;
                sourceMarker = DirectXCompletionMarker.Acquire(sourceIdentity, sourceContext, reuseResources: true);
                consumer = ((DirectXTransformOutputLease)retained).RegisterConsumer(sourceMarker);
                sourceMarker = null;
                protection.Enter();
                entered = true;
                if (read is not null)
                {
                    ((DirectXTransformOutputLease)retained).Borrow(sourceContext, read, consumer!, Capture);
                }
                else
                {
                    ((DirectXTransformOutputLease)retained).Borrow(sourceContext, hold!, consumer!, Capture);
                }

                ConfigureMarkerForTests?.Invoke("source", consumer!.Marker);
                Prove(() =>
                {
                    var status = EnqueueProof(consumer.Marker, frozen.Context);
                    return status == CompositeFrameStatus.Success ? consumer.Enqueue(frozen.Context) : status;
                }, () => consumer.Poll(frozen.Context), () => consumer.Marker.Failure);
                Check();
                producer = DirectXCompletionMarker.Acquire(identity, context, reuseResources: true);
                ConfigureMarkerForTests?.Invoke("destination", producer);
                Prove(() => EnqueueProof(producer, identity.Stamp), () => producer.Poll(identity.Stamp), () => producer.Failure);
                Check();
                StepForTests?.Invoke("before-output");
                var geometry = storage.Capture!.OutputGeometry;
                result = DirectXTransformOutputLease.Create(identity, context, storage.Graph!, storage.Graph!, resource => rgbOutput is not null ? new ColorFrameInfo(rgbOutput.RgbSemantics ?? throw new InvalidOperationException("RGB copy semantics missing"),
                    destination.Frame, frozen.Binding, destination.Context, resource, rgbStage, rgbOutput.Pixels, PixelFormat.Rgba32Float, ImageTransport.DeferredGraph, DrawPrecision.Float32, null, true, false, false,
                    geometry.SemanticBounds, geometry.DrawingBounds, geometry.LayoutBounds, geometry.RasterBounds, new(geometry.StorageWidth, geometry.StorageHeight), provenance, frozen.Metadata, pixelEncoding: rgbOutput.Encoding, color: outputColor) : new ColorFrameInfo(new RgbColorSemantics(EffectReferenceKind.DisplayReferred, RgbLuminanceState.Absolute, true), destination.Frame, frozen.Binding,
                    destination.Context, resource, FrameStage.ProcessedRgb,
                    new(ColorPrimaries.Bt2020, ColorTransfer.Linear, ColorMatrix.IdentityRgb, ColorRange.FloatUnbounded, 100, nominalPeakNits ?? frozen.Encoding.NominalPeak, 100, AlphaMode.Premultiplied, true, true, false),
                    PixelFormat.Rgba32Float, ImageTransport.DeferredGraph, DrawPrecision.Float32, null, true, false, false, geometry.SemanticBounds, geometry.DrawingBounds,
                    geometry.LayoutBounds, geometry.RasterBounds, new(geometry.StorageWidth, geometry.StorageHeight), provenance, frozen.Metadata, pixelEncoding: ColorEncoding.Canonical, color: outputColor),
                    uses, producer, [], storage, outputSurface);
                storage.Transferred = true;
                Check();
            }
            catch (Exception error) { errors.Add(error); }
            if (entered)
            {
                try
                {
                    protection!.Leave();
                    StepForTests?.Invoke("after-leave");
                }
                catch (Exception error) { errors.Add(error); storage.Workspace?.Isolate(); }
            }

            Return(producer, errors);
            Return(consumer, errors);
            Return(sourceMarker, errors);
            Return(retained, errors);
            if (!storage.Transferred)
            {
                Return(storage, errors);
            }

            if (errors.Count == 0)
            {
                storage.Reusable = true;
                return result ?? throw new InvalidOperationException("Canonical copy was not accepted.");
            }
            Return(result, errors);
            Throw(errors);
            return null!;
            CompositeFrameStatus EnqueueProof(DirectXCompletionMarker marker, ExecutionContextStamp stamp)
            {
                if (!rawCapture)
                {
                    return marker.EnqueueAcceptedSubmission(stamp, storage.Queue, storage.Candidate, storage.Capture);
                }

                marker.TryCompleteCapturedSubmission(storage.Queue, storage.Capture);
                return marker.Enqueue(stamp);
            }
            void WaitOutsideDirect2D(Action wait)
            {
                // キャプチャーとコマンド発行はネイティブ状態を復元済み。
                // 対応する処理の完了を確認するまで、ストレージとコピー元の読み取りトークンを保持する。
                protection!.Leave();
                entered = false;
                try
                {
                    StepForTests?.Invoke("placement-wait-unlocked");
                    wait();
                }
                finally { protection.Enter(); entered = true; }
            }
            void Capture(ID2D1Image image, ID2D1Image layout)
            {
                Check();
                ID2D1Image? placed = null;
                var captureErrors = new List<Exception>();
                try
                {
                    if (graphFactory is not null)
                    {
                        placed = graphFactory(image) ?? throw new InvalidOperationException("Placement graph absent.");
                        if (ReferenceEquals(placed, image))
                        {
                            placed = null;
                            throw new InvalidOperationException("Placement graph must be independently owned.");
                        }
                    }
                    var graph = placed ?? image;
                    var bounds = context.GetImageLocalBounds(graph);
                    Check();
                    var rect = new FrameBounds(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
                    var geometry = new FrameRasterGeometry(rect, rect, rect);
                    var knownSource = decodeProgram is null
                        && ((DirectXTransformOutputLease)retained).GetValidatedGraph(sourceContext, frozen, image) is { IsAcceptedSource: true };
                    // 受理済みで範囲内の素材 RGB は、ビットを保持する恒等シェーダーに通す。
                    // 配置済みのキャプチャーも同じ FP32 画素を保持している。
                    rawCapture = integerVideoPlacement && knownSource
                        && rect.Left == geometry.RasterBounds.Left && rect.Top == geometry.RasterBounds.Top
                        && rect.Right == geometry.RasterBounds.Right && rect.Bottom == geometry.RasterBounds.Bottom
                        && geometry.StorageWidth == frozen.Storage.Width && geometry.StorageHeight == frozen.Storage.Height;
                    storage.Workspace!.Prepare(context, geometry, identity.Stamp.DeviceGeneration, decodeProgram ?? canonical.Value,
                        identityProgram: decodeProgram is null, direction: programDirection, constructedIdentity: knownSource, captureOnly: rawCapture);
                    ConfigureResourcesForTests?.Invoke(storage.Workspace);
                    storage.Capture.CaptureQueued(context, storage.Queue, graph);
                    try
                    {
                        StepForTests?.Invoke("capture-submitted");
                        Check();
                        if (rawCapture)
                        {
                            storage.Queue.Flush();
                            WaitOutsideDirect2D(() => storage.Capture.CompleteQueuedCapture(storage.Queue));
                        }
                        else
                        {
                            var resources = storage.Workspace.Resources!;
                            storage.Candidate.BindQueuedCapture(storage.Queue, storage.Capture);
                            var sourceView = storage.Capture.InputViewForQueuedExecution(storage.Queue);
                            if (integerVideoPlacement)
                            {
                                storage.Candidate.ExecutePlacement(storage.Queue, resources, sourceView, WaitOutsideDirect2D);
                            }
                            else
                            {
                                storage.Candidate.Execute(storage.Queue, resources, sourceView);
                            }

                            storage.Capture.CompleteQueuedCapture(storage.Queue, completedCandidate: storage.Candidate);
                        }
                    }
                    catch (Exception submissionFailure)
                    {
                        try
                        {
                            storage.Capture.CompleteQueuedCapture(storage.Queue, submitPending: true);
                        }
                        catch (Exception captureFailure) { throw new AggregateException(submissionFailure, captureFailure); }
                        throw;
                    }
                    Check();
                    var bitmap = rawCapture ? storage.Capture.TryBorrowCompletedValidationBitmap(context, storage.Capture.SubmissionEpoch)
                        ?? throw new InvalidOperationException("completed-video-placement-bitmap-unavailable") : storage.Candidate.Image;
                    storage.Capture.PositionOutput(context, storage.Queue, bitmap);
                    Check();
                    storage.Graph = storage.Capture.PositionedImage.QueryInterface<ID2D1Image>();
                    if (rawCapture)
                    {
                        outputSurface = DirectXValidatedSurface.CreateFromCapture(storage.Capture, bitmap, storage.Graph);
                        storage.Capture.DetachCompletedSource();
                        StepForTests?.Invoke("placed-capture-published");
                    }
                    else
                    {
                        outputSurface = DirectXValidatedSurface.TryCreate(storage.Capture, storage.Candidate, storage.Graph);
                    }

                    StepForTests?.Invoke("after-capture");
                    Check();
                }
                catch (Exception error) { captureErrors.Add(error); }
                Return(placed, captureErrors);
                if (captureErrors.Count != 0)
                {
                    Throw(captureErrors);
                }
            }
            void Check()
            {
                requireSourceCurrent();
                if (!destination.IsCurrent || destination.Context != identity.Stamp || !identity.IsCurrent(context) || !sourceIdentity.IsCurrent(sourceContext) ||
                    !(source is DirectXFrameInputLease image ? image.IsIssuedBy(sourceIdentity, sourceContext) : ((DirectXTransformOutputLease)source).IsIssuedBy(sourceIdentity, sourceContext)) || !FrameBorrow.Matches(frozen, source.Info))
                {
                    throw new InvalidOperationException("Canonical copy source or destination authority changed.");
                }

                requireSourceCurrent();
            }
        }
        private static void Prove(Func<CompositeFrameStatus> enqueue, Func<CompositeFrameStatus> poll, Func<Exception?> failure)
        {
            var status = enqueue();
            if (status != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("Canonical copy query rejected: " + status, failure());
            }

            var timer = Stopwatch.StartNew();
            while ((status = poll()) == CompositeFrameStatus.Busy)
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(10))
                {
                    throw new TimeoutException("Canonical copy query pending.");
                }

                Thread.Yield();
            }
            if (status != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("Canonical copy query failed: " + status, failure());
            }
        }
        private static void Return(IDisposable? value, List<Exception> errors)
        {
            if (value is null)
            {
                return;
            }

            try
            {
                BeforeReturnForTests?.Invoke(value);
                value.Dispose();
            }
            catch (Exception error)
            {
                errors.Add(error);
                lock (failureGate)
                {
                    failed.Add(value);
                }
            }
        }
        private static void Throw(List<Exception> errors)
        {
            if (errors.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
            }

            throw new AggregateException("Canonical copy and return failed.", errors);
        }
        private sealed class Storage : IDirectXFrameNativeStorage
        {
            internal DirectXFrameIdentityOwner? Owner; internal DirectXCanonicalCopyResources? Workspace;
            internal IDisposable? NativeUse;
            internal ID3D11DeviceContext1 Queue => Workspace!.Queue;
            internal ColorEncodingInputCapture Capture => Workspace!.Capture!;
            internal ColorEncodingCandidate Candidate => Workspace!.Candidate!;
            internal ID2D1Image? Graph; internal bool Transferred, Reusable;
            public void Dispose()
            {
                var errors = new List<Exception>();
                Return(Graph, errors);
                Graph = null;
                if (Workspace is { } workspace)
                {
                    try
                    {
                        if (Reusable && errors.Count == 0)
                        {
                            workspace.ResetForIdle();
                            Owner!.ReturnCanonicalCopy(workspace);
                        }
                        else
                        {
                            workspace.Dispose();
                        }

                        Workspace = null;
                    }
                    catch (Exception error) { errors.Add(error); }
                }
                if (errors.Count != 0)
                {
                    lock (failureGate)
                    {
                        failed.Add(this);
                    }

                    throw new AggregateException("Canonical copy storage return failed.", errors);
                }
                Owner = null;
                NativeUse?.Dispose();
                NativeUse = null;
            }
            public void Isolate()
            {
                if (Graph is not null)
                {
                    NativeResourceIsolation.Retain([Graph]);
                }

                Workspace?.Isolate();
                Graph = null;
                Workspace = null;
                Owner = null;
                NativeUse?.Dispose();
                NativeUse = null;
            }
        }
    }
}
