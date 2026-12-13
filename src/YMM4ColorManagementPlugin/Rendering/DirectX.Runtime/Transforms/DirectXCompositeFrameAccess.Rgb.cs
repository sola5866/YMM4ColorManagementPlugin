using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms
{
    // 標準表示と Writer は同じ要求形式を使う。各利用者への表現はルート入力から作る。
    // ルートの読み取り許可は発行時の有効期間に従う。
    internal sealed partial class DirectXCompositeFrameAccess
    {
        private static readonly RgbFrameCapabilities rgbCapabilities = new(RgbFrameContract.ContractId, [PixelFormat.Rgba32Float], [DrawPrecision.Float32]);
        private readonly List<Entry> rgbEntries = [];
        private ResolvedRgbColor? projectRgbColor;
        private const int MaximumRepresentations = 3;
        public bool TryAcquireFrame(RgbFrameRequest request, out IColorFrame? frame, out RgbFrameAcceptance? acceptance, out string reason)
        {
            ArgumentNullException.ThrowIfNull(request);
            frame = null;
            acceptance = null;
            reason = "rgb-request-unsupported";
            if (thread != Environment.CurrentManagedThreadId)
            {
                reason = "rgb-wrong-thread";
                return false;
            }
            if (closed || !authority.IsCurrent)
            {
                reason = "rgb-scope-closed";
                return false;
            }
            if (faulted)
            {
                reason = "rgb-access-faulted";
                return false;
            }
            var working = scope.Info;
            if (working.Info.Stage != FrameStage.WorkingRgb || working.ProcessingGeneration <= 0 || !rgbCapabilities.Supports(request))
            {
                return false;
            }

            var generation = request.TargetMode == RgbFrameTargetMode.Working ? working.ProcessingGeneration : scope.Info.OutputIntentGeneration;
            if (request.Frame != working.Info.Frame || request.OperationToken != working.OperationToken || request.ProjectGeneration != working.ProcessingGeneration || request.TargetGeneration != generation || request.DeliveryPlanFingerprint is not null)
            {
                reason = "rgb-request-stale-operation-or-generation";
                return false;
            }
            // 保持済みの表現を探す前に、要求された役割を検証する。
            // 画素・段階・世代がキャッシュのヘッダーと一致しても、TargetMode は別途確認する。
            var sourceHeader = working.Info;
            var workingMode = request.TargetMode == RgbFrameTargetMode.Working;
            if (workingMode ? request.Stage != FrameStage.WorkingRgb : request.Stage != FrameStage.RequestedRgb)
            {
                reason = "rgb-request-mode-stage-mismatch";
                return false;
            }
            var expectedColor = workingMode ? new CompositeColorDescription(sourceHeader.PixelEncoding, sourceHeader.Encoding) :
                request.TargetMode == RgbFrameTargetMode.ProjectOutput ? scope.Info.ProjectColor : null;
            if ((workingMode || request.TargetMode == RgbFrameTargetMode.ProjectOutput) &&
                (expectedColor is null || !request.Encoding.Equals(expectedColor.Encoding) || request.Pixels != expectedColor.Pixels))
            {
                reason = "rgb-request-mode-color-mismatch";
                return false;
            }
            FrameRasterGeometry? geometry = null;
            var cropped = request.SemanticBounds != sourceHeader.SemanticBounds || request.DrawingBounds != sourceHeader.DrawingBounds
                || request.LayoutBounds != sourceHeader.LayoutBounds || request.RasterBounds != sourceHeader.RasterBounds || request.Storage != sourceHeader.Storage;
            if (cropped)
            {
                if (request.TargetMode != RgbFrameTargetMode.ProjectOutput)
                {
                    reason = "rgb-request-crop-role";
                    return false;
                }
                var roi = request.SemanticBounds;
                var raster = request.DrawingBounds;
                if (!roi.IsValid || FrameRasterGeometry.IsEmpty(roi) || !raster.IsValid || roi.Left < sourceHeader.SemanticBounds.Left || roi.Top < sourceHeader.SemanticBounds.Top
                    || roi.Right > sourceHeader.SemanticBounds.Right || roi.Bottom > sourceHeader.SemanticBounds.Bottom
                    || raster.Left != MathF.Floor(roi.Left) || raster.Top != MathF.Floor(roi.Top) || raster.Right != MathF.Ceiling(roi.Right) || raster.Bottom != MathF.Ceiling(roi.Bottom)
                    || request.LayoutBounds != roi || request.RasterBounds != raster || raster.Left < sourceHeader.RasterBounds.Left || raster.Top < sourceHeader.RasterBounds.Top
                    || raster.Right > sourceHeader.RasterBounds.Right || raster.Bottom > sourceHeader.RasterBounds.Bottom)
                {
                    reason = "rgb-request-crop-geometry";
                    return false;
                }
                try
                {
                    geometry = new(roi, raster, roi);
                }
                catch (ArgumentException error) { reason = error.Message; return false; }
                if (request.Storage != new StorageDimensions(geometry.StorageWidth, geometry.StorageHeight))
                {
                    reason = "rgb-request-crop-storage";
                    return false;
                }
            }
            var needsCapture = !workingMode;
            if (needsCapture && geometry is null)
            {
                try
                {
                    geometry = new(sourceHeader.SemanticBounds, sourceHeader.DrawingBounds, sourceHeader.LayoutBounds);
                }
                catch (ArgumentException error) { reason = error.Message; return false; }
            }
            // このスコープが取得する一枚の幾何情報は不変。
            // 要求を拒否しても、既に返したビューや既存の作業領域に影響しない。
            if (needsCapture && capture is not null && !SameGeometry(capture.Geometry, geometry!))
            {
                reason = "rgb-request-capture-geometry-conflict";
                return false;
            }
            try
            {
                Check();
                if (workingMode && request.Semantics != sourceHeader.RgbSemantics)
                {
                    reason = "rgb-request-mode-semantics-mismatch";
                    return false;
                }
                if (request.TargetMode == RgbFrameTargetMode.ProjectOutput)
                {
                    projectRgbColor ??= CompositeRgbRequests.ResolveProjectOutput(scope.Info);
                    if (request.Semantics != projectRgbColor.Semantics)
                    {
                        reason = "rgb-request-mode-semantics-mismatch";
                        return false;
                    }
                }
                Entry? entry = null;
                foreach (var value in rgbEntries)
                {
                    if (Accept(value.Info, out var match, out _))
                    {
                        entry = value;
                        acceptance = match;
                        break;
                    }
                }

                if (entry is null)
                {
                    if (rgbEntries.Count >= MaximumRepresentations)
                    {
                        reason = "rgb-representation-limit";
                        return false;
                    }
                    var source = working.Info;
                    var alias = request.TargetMode == RgbFrameTargetMode.Working;
                    var color = alias ? new CompositeColorDescription(source.PixelEncoding, source.Encoding) :
                        request.TargetMode == RgbFrameTargetMode.ProjectOutput ? scope.Info.ProjectColor ?? throw new NotSupportedException("rgb-project-color-unavailable") :
                        new CompositeColorDescription(request.Encoding, request.Pixels);
                    var semantics = alias ? source.RgbSemantics! : request.TargetMode == RgbFrameTargetMode.ProjectOutput ? projectRgbColor!.Semantics : RgbFrameDescriptionResolver.Create(scope.Info.ProjectDefinitions ?? working.Definitions,
                        color.Encoding, request.Semantics.ReferenceKind, RgbLuminanceState.Absolute, color.Pixels.ReferenceWhite, color.Pixels.NominalPeak, requireInverse: true).Semantics;
                    // 固定済みのプロジェクト色定義で解決する。Explicit はタイムライン色から指定色への直接変換。
                    // ProjectEncoded を経由せず、納品用マッピングも適用しない。
                    var header = new ColorFrameInfo(semantics, source.Frame, source.Binding, source.Context, source.Resource, request.Stage, color.Pixels, PixelFormat.Rgba32Float,
                        source.Transport, DrawPrecision.Float32, source.SurfaceFormat, true, false, false,
                        cropped ? geometry!.SemanticBounds : source.SemanticBounds, cropped ? geometry!.DrawingBounds : source.DrawingBounds,
                        cropped ? geometry!.LayoutBounds : source.LayoutBounds, cropped ? geometry!.RasterBounds : source.RasterBounds,
                        cropped ? new StorageDimensions(geometry!.StorageWidth, geometry.StorageHeight) : source.Storage,
                        alias ? "composite-working-rgb" : "composite-requested-rgb", source.Metadata, pixelEncoding: color.Encoding,
                        color: alias ? source.Color : FreezeColor());
                    RgbColorDescription FreezeColor()
                    {
                        var frozen = RgbFrameDescriptionResolver.Freeze(scope.Info.ProjectDefinitions ?? working.Definitions,
                            color.Encoding, color.Pixels, semantics);
                        return request.TargetMode == RgbFrameTargetMode.ProjectOutput
                            ? new(frozen.Encoding, frozen.Pixels, frozen.Semantics, frozen.Definitions, projectRgbColor)
                            : frozen;
                    }
                    if (!Accept(header, out acceptance, out reason))
                    {
                        return false;
                    }

                    ID2D1Image? image = null;
                    if (!alias)
                    {
                        var definitions = scope.Info.ProjectDefinitions ?? working.Definitions;
                        if (!RgbFrameDescriptionResolver.Matches(definitions, color.Encoding, color.Pixels, semantics, requireInverse: true))
                        {
                            throw new NotSupportedException("rgb-target-description-mismatch");
                        }

                        var canonical = SharedColorPresetCatalog.GetBuiltIn().GetDocument("bt2020-d65-linear").Reference(DefinitionScope.Catalog);
                        var target = ColorEncodingCompiler.Compile(definitions, color.Encoding.Definition ?? canonical, color.Encoding.Parameters, requireInverse: true);
                        var before = ColorEncodingCompiler.Compile(working.Definitions, source.PixelEncoding.Definition ?? canonical, source.PixelEncoding.Parameters);
                        var program = GpuEncodingProgram.GenerateRgbConversion(before, target, color.Pixels) ?? throw new NotSupportedException("rgb-target-program-unsupported");
                        identity.RetainQueue(context, out var device, out var queue);
                        resources.Add(device);
                        resources.Add(queue);
                        var immediate = resources.Add(queue.QueryInterface<ID3D11DeviceContext1>());
                        if (capture is null)
                        {
                            capture = resources.Add(ColorEncodingInputCapture.Create(device, context, geometry!, identity));
                            DirectXFrameAccess.BorrowComposite(scope, context, (root, _) =>
                            {
                                if (cropped)
                                {
                                    capture.CaptureRegion(context, immediate, root, source.DrawingBounds, source.RasterBounds);
                                }
                                else
                                {
                                    capture.Capture(context, immediate, root);
                                }
                            });
                        }
                        // 変換ごとの定数と曲線はこの読取りに属し、計算シェーダーは同じデバイス世代で共有する。
                        var shaders = resources.Add(new ColorEncodingSlotResources(identity));
                        var sourceView = capture.InputView;
                        var compiled = shaders.Acquire(device, source.Context.DeviceGeneration, program, ColorEncodingDirection.Encode,
                            numericPolicy: NumericPixelPolicy.StandardCompatible, numericStorage: ColorEncodingNumericStorage.Rgb32);
                        var candidate = resources.Add(ColorEncodingCandidate.Create(device, context, capture.Width, capture.Height, knownIdentity: identity, pixelFormat: PixelFormat.Rgba32Float));
                        candidate.Execute(immediate, compiled, sourceView);
                        image = candidate.Image;
                        var payload = resources.Add(identity.Issue(image, image));
                        header = new ColorFrameInfo(semantics, source.Frame, source.Binding, source.Context, payload.Resource, header.Stage, header.Encoding, header.PixelFormat,
                            FrameStorageKind.MaterializedSurface, header.Precision, SurfaceFormat.R32G32B32A32Float, true, false, false,
                            header.SemanticBounds, header.DrawingBounds, header.LayoutBounds, header.RasterBounds, header.Storage, header.Provenance,
                            header.Metadata, pixelEncoding: header.PixelEncoding, color: header.Color);
                        if (!Accept(header, out acceptance, out reason))
                        {
                            throw new InvalidOperationException("rgb-produced-header-mismatch");
                        }
                    }
                    entry = new(header, image);
                    rgbEntries.Add(entry);
                }
                frame = new RgbLease(this, entry);
                reason = "rgb-request-accepted";
                return true;
            }
            catch (Exception error) when (error is NotSupportedException or ArgumentException)
            {
                faulted = true;
                acceptance = null;
                reason = error.Message;
                return false;
            }
            catch (Exception error) { faulted = true; acceptance = null; reason = error.Message; return false; }
            bool Accept(ColorFrameInfo actual, out RgbFrameAcceptance? accepted, out string why) => RgbFrameAcceptance.TryCreate(rgbCapabilities, request, actual, working.OperationToken, working.ProcessingGeneration, generation, null, out accepted, out why);
        }
        private static bool SameGeometry(FrameRasterGeometry a, FrameRasterGeometry b) => a.SemanticBounds == b.SemanticBounds && a.DrawingBounds == b.DrawingBounds
            && a.LayoutBounds == b.LayoutBounds && a.RasterBounds == b.RasterBounds && a.StorageWidth == b.StorageWidth && a.StorageHeight == b.StorageHeight;
        private sealed class RgbLease(DirectXCompositeFrameAccess owner, Entry entry) : IColorFrame
        {
            private bool disposed;
            internal void Check()
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                owner.Check();
            }
            internal DirectXCompositeFrameAccess Owner => owner;
            internal Entry Entry => entry;
            public ColorFrameInfo Info
            {
                get
                {
                    Check();
                    return entry.Info;
                }
            }
            public IColorFrame Retain()
            {
                Check();
                return new RgbLease(owner, entry);
            }
            public void Dispose()
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
            }
        }
        internal static void BorrowRgb(ICompositeFrameReadScope scope, IColorFrame frame, ID2D1DeviceContext context, Action<ID2D1Image> draw)
        {
            if (frame is not RgbLease lease || !ReferenceEquals(scope, lease.Owner.scope))
            {
                throw new InvalidOperationException("RGB frame was not issued by this read scope.");
            }

            lease.Check();
            DirectXFrameAccess.BorrowComposite(scope, context, (root, _) =>
            {
                if (lease.Entry.Image is null)
                {
                    draw(root);
                    return;
                }
                using var positioned = new AffineTransform2D(context);
                positioned.SetInput(0, lease.Entry.Image, true);
                positioned.TransformMatrix = Matrix3x2.CreateTranslation(lease.Entry.Info.RasterBounds.Left, lease.Entry.Info.RasterBounds.Top);
                using var output = positioned.Output;
                draw(output);
            });
        }
    }

    internal static class CompositeRgbRequests
    {
        internal static RgbFrameRequest PreviewSrgb(CompositeFrameInfo info)
        {
            var source = info.Info;
            var definitions = info.ProjectDefinitions ?? info.Definitions;
            var white = info.ProjectColor?.Pixels.ReferenceWhite ?? 100;
            var sRgb = SharedColorPresetCatalog.GetBuiltIn().GetDocument("bt709-d65-srgb").Reference(DefinitionScope.Catalog);
            var encoding = new ColorEncoding(sRgb, new(white));
            var color = RgbFrameDescriptionResolver.Create(definitions, encoding, EffectReferenceKind.DisplayReferred,
                RgbLuminanceState.Absolute, white, white, requireInverse: true);
            return new(source.Frame, info.OperationToken, info.ProcessingGeneration, info.OutputIntentGeneration,
                FrameStage.RequestedRgb, encoding, color.Pixels, color.Semantics, PixelFormat.Rgba32Float, DrawPrecision.Float32,
                source.Storage, source.SemanticBounds, source.DrawingBounds, source.LayoutBounds, source.RasterBounds, RgbFrameTargetMode.Explicit);
        }

        internal static RgbFrameRequest ProjectOutput(CompositeFrameInfo info, TimelineFrameBounds? canvas = null)
        {
            var working = info;
            var h = info.Info;
            if (h.Stage != FrameStage.WorkingRgb || info.ProcessingGeneration <= 0)
            {
                throw new NotSupportedException("rgb-working-unavailable");
            }

            var color = info.ProjectColor ?? throw new NotSupportedException("rgb-project-color-unavailable");
            var semantics = DescribeProjectOutput(info).Semantics;
            var semantic = h.SemanticBounds;
            var drawing = h.DrawingBounds;
            var layout = h.LayoutBounds;
            var raster = h.RasterBounds;
            var storage = h.Storage;
            if (canvas is { } size)
            {
                var roi = ProjectIntersection(info, size);
                if (!roi.IsValid || FrameRasterGeometry.IsEmpty(roi))
                {
                    throw new ArgumentException("rgb-project-crop-empty");
                }

                if (roi != semantic)
                {
                    var geometry = new FrameRasterGeometry(roi, roi, roi);
                    semantic = roi;
                    drawing = geometry.RasterBounds;
                    layout = roi;
                    raster = geometry.RasterBounds;
                    storage = new(geometry.StorageWidth, geometry.StorageHeight);
                }
            }
            return new(h.Frame, working.OperationToken, working.ProcessingGeneration, info.OutputIntentGeneration, FrameStage.RequestedRgb, color.Encoding, color.Pixels, semantics,
                PixelFormat.Rgba32Float, DrawPrecision.Float32, storage, semantic, drawing, layout, raster, RgbFrameTargetMode.ProjectOutput);
        }
        internal static FrameBounds ProjectIntersection(CompositeFrameInfo info, TimelineFrameBounds canvas)
        {
            if (!canvas.IsValid)
            {
                throw new ArgumentException("rgb-project-canvas-invalid");
            }

            var bounds = info.Info.SemanticBounds;
            return new(MathF.Max(bounds.Left, -canvas.Width / 2f), MathF.Max(bounds.Top, -canvas.Height / 2f),
                MathF.Min(bounds.Right, canvas.Width / 2f), MathF.Min(bounds.Bottom, canvas.Height / 2f));
        }
        internal static (PixelEncoding Pixels, RgbColorSemantics Semantics) DescribeProjectOutput(CompositeFrameInfo info)
        {
            var resolved = ResolveProjectOutput(info);
            return (resolved.Pixels, resolved.Semantics);
        }

        internal static ResolvedRgbColor ResolveProjectOutput(CompositeFrameInfo info)
        {
            var color = info.ProjectColor ?? throw new NotSupportedException("rgb-project-color-unavailable");
            var definitions = info.ProjectDefinitions ?? throw new NotSupportedException("rgb-project-definitions-unavailable");
            var plan = ResolvedRgbEncodingPlan.Create(definitions, color.Encoding.Definition!, color.Encoding.Parameters, color.Pixels.ReferenceWhite, color.Pixels.NominalPeak, true);
            var actual = plan.DescribeResolved(plan.Plan.Transfer.Hlg is null ? EffectReferenceKind.DisplayReferred : EffectReferenceKind.SceneReferred,
                alpha: color.Pixels.Alpha);
            if (actual.Pixels != color.Pixels)
            {
                throw new NotSupportedException("rgb-project-description-mismatch");
            }

            return actual;
        }
    }
}
