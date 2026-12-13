using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms
{
    // 資源確保なしで準備する。実際の画素の記述を数値計画と分けて保持する。
    // 数値計画の復号・符号化には、100 nit を 1 とする単位との換算が含まれる。
    internal sealed class PreparedRgbExecution
    {
        internal ColorFrameInfo Source
        {
            get;
        }
        internal bool PreferNativeInputDrawing
        {
            get; set;
        }
        internal RgbFrameRequest? Request
        {
            get;
        }
        internal NumericPixelPolicy NumericPolicy
        {
            get;
        }
        private readonly ColorEncodingPlan? before, after;
        internal ColorEncodingPlan Before => before ?? throw new InvalidOperationException("Raw identity has no conversion plan.");
        internal ColorEncodingPlan After => after ?? throw new InvalidOperationException("Raw identity has no conversion plan.");
        internal GpuEncodingProgram? Program
        {
            get;
        }
        internal bool IsAlias
        {
            get;
        }
        internal string? LinearMappingSource
        {
            get;
        }
        internal PqIndexedRgbToneLut? ToneLut
        {
            get;
        }
        internal bool LegacyInputUpgrade
        {
            get;
        }
        internal bool Materialize
        {
            get;
        }
        internal bool DeferLegacy
        {
            get; private init;
        }
        private readonly double legacyPeak;
        private readonly RgbColorDescription? outputColor;
        internal bool LegacyExit => Request is null;
        internal PixelFormat Format => Request?.PixelFormat ?? PixelFormat.Rgba16Float;
        internal ColorEncodingNumericStorage NumericStorage => Format == PixelFormat.Rgba32Float ? ColorEncodingNumericStorage.Rgb32 : ColorEncodingNumericStorage.Rgb32To16;
        internal ColorEncodingDirection Direction => IsAlias ? ColorEncodingDirection.Decode : ColorEncodingDirection.Encode;

        private PreparedRgbExecution(ColorFrameInfo source, RgbFrameRequest? request, IColorDefinitionView definitions,
            double? placementWhite, NumericPixelPolicy policy, ColorEncodingPlanCache? cache, string? linearMapping = null, GpuEncodingProgramCache? programs = null, PqIndexedRgbToneLut? toneLut = null)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(definitions);
            if (source.RgbSemantics is not { } semantics || !RgbFrameContract.IsStage(source.Stage)
                || source.PixelFormat is not (PixelFormat.Rgba16Float or PixelFormat.Rgba32Float)
                || source.Encoding.Alpha != AlphaMode.Premultiplied || request is not null && request.Pixels.Alpha != AlphaMode.Premultiplied)
            {
                throw new NotSupportedException("rgb-native-premultiplied-storage-required");
            }

            if (!Enum.IsDefined(policy))
            {
                throw new ArgumentOutOfRangeException(nameof(policy));
            }

            if (!Matches(source.PixelEncoding, source.Encoding, semantics, false))
            {
                throw new NotSupportedException("rgb-source-definition-mismatch");
            }

            if (request is not null && (request.Frame != source.Frame || !Matches(
                request.Encoding, request.Pixels, request.Semantics, true)))
            {
                throw new NotSupportedException("rgb-request-definition-or-frame-mismatch");
            }

            var relative = semantics.Luminance == RgbLuminanceState.RelativeWhite;
            var targetRelative = request?.Semantics.Luminance == RgbLuminanceState.RelativeWhite;
            if (!relative && (placementWhite is not null || targetRelative))
            {
                throw new NotSupportedException("rgb-absolute-input-cannot-be-replaced");
            }

            if (relative && !targetRelative && (placementWhite is not { } white || !double.IsFinite(white) || white <= 0))
            {
                throw new NotSupportedException("rgb-relative-placement-white-required");
            }

            if (targetRelative && placementWhite is not null)
            {
                throw new NotSupportedException("rgb-relative-to-relative-does-not-place-white");
            }

            Source = source;
            Request = request;
            NumericPolicy = policy;
            LinearMappingSource = linearMapping;
            ToneLut = toneLut;
            legacyPeak = relative && request is null ? source.Encoding.NominalPeak * placementWhite!.Value : source.Encoding.NominalPeak;
            if (!double.IsFinite(legacyPeak))
            {
                throw new NotSupportedException("rgb-legacy-peak-overflow");
            }

            var targetEncoding = request?.Encoding ?? ColorEncoding.Canonical;
            var targetPixels = request?.Pixels ?? new PixelEncoding(ColorPrimaries.Bt2020, ColorTransfer.Linear, ColorMatrix.IdentityRgb,
                ColorRange.FloatUnbounded, 100, legacyPeak, 100, AlphaMode.Premultiplied, true, true, true);
            before = Compile(source.PixelEncoding, relative ? placementWhite ?? 100 : null, false);
            after = Compile(targetEncoding, targetRelative ? 100 : null, true);
            if (request is not null)
            {
                outputColor = source.ColorOrNull is { } frozen && source.PixelEncoding.Equals(request.Encoding)
                    && source.Encoding == request.Pixels && semantics == request.Semantics
                    ? frozen : RgbFrameDescriptionResolver.Freeze(definitions, request.Encoding, request.Pixels, request.Semantics);
            }

            IsAlias = linearMapping is null && request is not null && source.PixelEncoding.Equals(request.Encoding) && source.Encoding == request.Pixels
                && semantics == request.Semantics && source.PixelFormat == request.PixelFormat && source.Precision == request.Precision
                && source.SemanticBounds == request.SemanticBounds && source.DrawingBounds == request.DrawingBounds
                && source.LayoutBounds == request.LayoutBounds && source.RasterBounds == request.RasterBounds && source.Storage == request.Storage;
            var geometry = new FrameRasterGeometry(source.SemanticBounds, source.DrawingBounds, source.LayoutBounds);
            if (request is not null && !IsAlias && (request.SemanticBounds != source.SemanticBounds || request.LayoutBounds != source.LayoutBounds
                || request.DrawingBounds != geometry.RasterBounds || request.RasterBounds != geometry.RasterBounds
                || request.Storage != new StorageDimensions(geometry.StorageWidth, geometry.StorageHeight)))
            {
                throw new NotSupportedException("rgb-request-raster-geometry-unsupported");
            }

            if (programs is not null)
            {
                Program = programs.Get(Before, After, targetPixels, IsAlias, linearMapping, toneLut);
            }
            else
            {
                Program = IsAlias ? GpuEncodingProgram.GenerateForRuntime(Before) : GpuEncodingProgram.GenerateRgbConversion(Before, After, targetPixels);
                if (Program is not null && linearMapping is not null)
                {
                    Program = Program.WithLinearMapping(linearMapping, toneLut);
                }
            }
            ColorEncodingPlan Compile(ColorEncoding encoding, double? boundWhite, bool inverse)
            {
                var reference = encoding.Definition ?? SharedColorPresetCatalog.GetBuiltIn().GetDocument("bt2020-d65-linear").Reference(DefinitionScope.Catalog);
                var p = encoding.Parameters;
                var parameters = boundWhite is { } value ? new EncodingParameters(value, p.TransferParameters, p.SceneUnitNits, p.HlgPeakNits, p.HlgSystemGamma) : p;
                return cache?.Compile(definitions, reference, parameters, inverse) ?? ColorEncodingCompiler.Compile(definitions, reference, parameters, inverse);
            }
            bool Matches(ColorEncoding encoding, PixelEncoding pixels, RgbColorSemantics meaning, bool inverse)
                => cache?.MatchesRgb(definitions, encoding, pixels, meaning, inverse) ?? RgbFrameDescriptionResolver.Matches(definitions, encoding, pixels, meaning, inverse);
        }
        internal static PreparedRgbExecution Create(ColorFrameInfo source, RgbFrameRequest request, IColorDefinitionView definitions, double? placementWhite, NumericPixelPolicy policy, ColorEncodingPlanCache? cache = null, string? linearMapping = null, GpuEncodingProgramCache? programs = null, PqIndexedRgbToneLut? toneLut = null)
            => new(source, request, definitions, placementWhite, policy, cache, linearMapping, programs, toneLut);
        internal static PreparedRgbExecution ForEffect(ColorFrameInfo source, EffectColorDescription target, IColorDefinitionView definitions,
            long contextGeneration, long operationGeneration, NumericPixelPolicy policy, ColorEncodingPlanCache? cache = null, string? mapping = null, GpuEncodingProgramCache? programs = null, PqIndexedRgbToneLut? toneLut = null)
        {
            var geometry = new FrameRasterGeometry(source.SemanticBounds, source.DrawingBounds, source.LayoutBounds);
            var request = new RgbFrameRequest(source.Frame, "effect-rgb-conversion", contextGeneration, operationGeneration,
                FrameStage.ProcessedRgb, target.Encoding, target.Pixels, target.RgbSemantics ?? throw new NotSupportedException("effect-rgb-target-meaning-unavailable"),
                PixelFormat.Rgba32Float, DrawPrecision.Float32, new(geometry.StorageWidth, geometry.StorageHeight), source.SemanticBounds, geometry.RasterBounds, source.LayoutBounds, geometry.RasterBounds);
            return Create(source, request, definitions, null, policy, cache, mapping, programs, toneLut);
        }
        internal static PreparedRgbExecution ToLegacy(ColorFrameInfo source, IColorDefinitionView definitions, double? placementWhite, NumericPixelPolicy policy, ColorEncodingPlanCache? cache = null, bool deferLegacy = false, GpuEncodingProgramCache? programs = null)
            => new(source, null, definitions, placementWhite, policy, cache, programs: programs)
            {
                DeferLegacy = deferLegacy
            };
        // 実際の記述はアクセス用オブジェクトが検証済み。
        // 恒等変換の検証には、入力専用 ICC テーブルなどにない逆方向の伝達関数は不要。
        private PreparedRgbExecution(ColorFrameInfo source, IColorDefinitionView definitions, NumericPixelPolicy policy,
            bool materialize = false, FrameStage? outputStage = null)
        {
            if (source.RgbSemantics is not { } meaning || source.PixelFormat != PixelFormat.Rgba32Float)
            {
                throw new NotSupportedException("rgb-identity-requires-native-fp32");
            }

            Source = source;
            NumericPolicy = policy;
            Materialize = materialize;
            var geometry = new FrameRasterGeometry(source.SemanticBounds, source.DrawingBounds, source.LayoutBounds);
            Request = new(source.Frame, "rgb-actual-identity", 1, 1, outputStage ?? (materialize ? source.Stage : FrameStage.ProcessedRgb), source.PixelEncoding, source.Encoding, meaning,
                PixelFormat.Rgba32Float, DrawPrecision.Float32, materialize ? new(geometry.StorageWidth, geometry.StorageHeight) : source.Storage, source.SemanticBounds,
                materialize ? geometry.RasterBounds : source.DrawingBounds, source.LayoutBounds, materialize ? geometry.RasterBounds : source.RasterBounds);
            outputColor = source.ColorOrNull ?? RgbFrameDescriptionResolver.Freeze(definitions, source.PixelEncoding, source.Encoding, meaning);
            IsAlias = true;
        }
        internal static PreparedRgbExecution ActualIdentity(ColorFrameInfo source, IColorDefinitionView definitions, NumericPixelPolicy policy)
            => new(source, definitions, policy);
        internal static PreparedRgbExecution MaterializedCopy(ColorFrameInfo source, IColorDefinitionView definitions, NumericPixelPolicy policy)
            => new(source, definitions, policy, materialize: true);
        internal static PreparedRgbExecution MaterializedEffectCopy(ColorFrameInfo source, IColorDefinitionView definitions)
            => new(source, definitions, NumericPixelPolicy.StandardCompatible, materialize: true, outputStage: FrameStage.ProcessedRgb);
        internal static PreparedRgbExecution MaterializedWorkingCopy(ColorFrameInfo source, IColorDefinitionView definitions)
            => new(source, definitions, NumericPixelPolicy.StandardCompatible, materialize: true, outputStage: FrameStage.WorkingRgb);
        private PreparedRgbExecution(ColorFrameInfo source, IColorDefinitionView definitions, NumericPixelPolicy policy, bool legacyUpgrade, RgbFrameRequest? target = null, ColorEncodingPlanCache? cache = null, GpuEncodingProgramCache? programs = null)
        {
            if (!legacyUpgrade || source.Stage != FrameStage.CanonicalWorking || !source.PixelEncoding.IsCanonical || source.PixelFormat != PixelFormat.Rgba16Float
                || source.Precision != DrawPrecision.Float16 || source.Encoding.UnitNits != 100)
            {
                throw new NotSupportedException("rgb-upgrade-requires-legacy-canonical");
            }

            Source = source;
            NumericPolicy = policy;
            LegacyInputUpgrade = true;
            var meaning = new RgbColorSemantics(EffectReferenceKind.DisplayReferred, RgbLuminanceState.Absolute, true);
            var geometry = new FrameRasterGeometry(source.SemanticBounds, source.DrawingBounds, source.LayoutBounds);
            var rgbPixels = RgbFrameDescriptionResolver.Create(definitions, source.PixelEncoding, meaning.ReferenceKind, meaning.Luminance,
                source.Encoding.ReferenceWhite, source.Encoding.NominalPeak).Pixels;
            Request = target ?? new(source.Frame, "legacy-rgb-input-adapter", 1, 1, FrameStage.ProcessedRgb, source.PixelEncoding, rgbPixels, meaning,
                PixelFormat.Rgba32Float, DrawPrecision.Float32, new(geometry.StorageWidth, geometry.StorageHeight), source.SemanticBounds, geometry.RasterBounds, source.LayoutBounds, geometry.RasterBounds);
            if (Request.Frame != source.Frame || Request.PixelFormat != PixelFormat.Rgba32Float || Request.Precision != DrawPrecision.Float32
                || Request.SemanticBounds != source.SemanticBounds || Request.LayoutBounds != source.LayoutBounds || Request.RasterBounds != geometry.RasterBounds
                || Request.DrawingBounds != geometry.RasterBounds || Request.Storage != new StorageDimensions(geometry.StorageWidth, geometry.StorageHeight)
                || !(cache?.MatchesRgb(definitions, Request.Encoding, Request.Pixels, Request.Semantics, true) ?? RgbFrameDescriptionResolver.Matches(definitions, Request.Encoding, Request.Pixels, Request.Semantics, true)))
            {
                throw new NotSupportedException("legacy-rgb-target-mismatch");
            }

            before = cache?.Compile(definitions, SharedColorPresetCatalog.GetBuiltIn().GetDocument("bt2020-d65-linear").Reference(DefinitionScope.Catalog), new())
                ?? ColorEncodingCompiler.Compile(definitions, SharedColorPresetCatalog.GetBuiltIn().GetDocument("bt2020-d65-linear").Reference(DefinitionScope.Catalog), new());
            after = Request.Encoding.IsCanonical ? Before : cache?.Compile(definitions, Request.Encoding.Definition!, Request.Encoding.Parameters, true)
                ?? ColorEncodingCompiler.Compile(definitions, Request.Encoding.Definition!, Request.Encoding.Parameters, true);
            outputColor = RgbFrameDescriptionResolver.Freeze(definitions, Request.Encoding, Request.Pixels, Request.Semantics);
            IsAlias = false;
            Program = programs is null ? GpuEncodingProgram.GenerateRgbConversion(Before, After, Request.Pixels) : programs.Get(Before, After, Request.Pixels, false, null);
        }
        internal static PreparedRgbExecution FromLegacy(ColorFrameInfo source, IColorDefinitionView definitions, NumericPixelPolicy policy, ColorEncodingPlanCache? cache = null, GpuEncodingProgramCache? programs = null)
            => new(source, definitions, policy, legacyUpgrade: true, target: null, cache: cache, programs: programs);
        internal static PreparedRgbExecution FromLegacy(ColorFrameInfo source, RgbFrameRequest target, IColorDefinitionView definitions, NumericPixelPolicy policy, ColorEncodingPlanCache? cache = null, GpuEncodingProgramCache? programs = null)
            => new(source, definitions, policy, true, target, cache, programs);
        internal ColorFrameInfo Info(ResourceStamp resource, EffectExecutionStamp effect, FrameBounds drawing, FrameBounds raster, StorageDimensions storage)
        {
            var h = Source;
            if (Request is { } r)
            {
                if (drawing != r.DrawingBounds || raster != r.RasterBounds || storage != r.Storage)
                {
                    throw new InvalidOperationException("rgb-produced-raster-mismatch");
                }

                return new(r.Semantics, h.Frame, h.Binding, h.Context, resource, r.Stage, r.Pixels, r.PixelFormat, FrameStorageKind.DeferredGraph, r.Precision, null,
                    true, false, false, r.SemanticBounds, drawing, r.LayoutBounds, raster, storage, "native-rgb-request", h.Metadata, effect, r.Encoding, color: outputColor);
            }
            return new(h.Frame, h.Binding, h.Context, resource, FrameStage.CanonicalWorking,
                new(ColorPrimaries.Bt2020, ColorTransfer.Linear, ColorMatrix.IdentityRgb, ColorRange.FloatUnbounded, 100, legacyPeak, 100, AlphaMode.Premultiplied, true, true, true),
                PixelFormat.Rgba16Float, FrameStorageKind.DeferredGraph, DrawPrecision.Float16, null, true, false, false, h.SemanticBounds, drawing, h.LayoutBounds, raster, storage,
                "native-rgb-legacy16-exit", h.Metadata, effect, ColorEncoding.Canonical);
        }
    }
}
