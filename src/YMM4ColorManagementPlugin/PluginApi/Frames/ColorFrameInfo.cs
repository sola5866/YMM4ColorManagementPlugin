using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Collections.ObjectModel;

namespace YMM4ColorManagementPlugin.PluginApi.Frames
{
    /// <summary>確定したフレーム情報です。ヘッダーが有効でも、ネイティブ資源の有効性と GPU 完了は別に確認します。</summary>
    internal sealed record ColorFrameInfo
    {
        private readonly RgbColorDescription? color;

        public ColorFrameInfo(FrameStamp frame, BindingStamp binding, ExecutionContextStamp context,
            ResourceStamp resource, FrameStage stage, RgbColorDescription color, PixelFormat pixelFormat,
            DrawPrecision precision, FrameStorageKind transport, SurfaceFormat? surfaceFormat,
            StorageDimensions storage, FrameBounds semanticBounds, FrameBounds drawingBounds,
            FrameBounds layoutBounds, FrameBounds rasterBounds)
            : this(true, (color ?? throw new ArgumentNullException(nameof(color))).Semantics, frame, binding, context, resource, stage, color.Pixels, pixelFormat,
                transport, precision, surfaceFormat, color.Pixels.Alpha == AlphaMode.Premultiplied,
                false, false, semanticBounds, drawingBounds, layoutBounds, rasterBounds, storage,
                "color-frame", metadata: null, effect: null, pixelEncoding: color.Encoding)
        {
            this.color = color;
        }

        public RgbColorDescription Color => color ?? throw new InvalidOperationException("Internal frame has not entered the color-frame contract.");
        internal RgbColorDescription? ColorOrNull => color;

        // RGB の形式と配置は既存の契約を使い、ICC が付く場合はプロファイルが符号値を定義します。
        internal IccRgbFrameColor? IccColor
        {
            get;
            init
            {
                if (value is not null && (Stage != FrameStage.ProcessedRgb || PixelFormat != PixelFormat.Rgba32Float
                    || Precision != DrawPrecision.Float32 || !IsPremultiplied))
                {
                    throw new ArgumentException("ICC effect frames require premultiplied FP32 RGBA.", nameof(value));
                }

                field = value;
            }
        }

        internal ColorOrigin? PublishedColorOrigin { get; init; }

        internal ColorFrameInfo(FrameStamp frame, BindingStamp binding, ExecutionContextStamp context,
            ResourceStamp resource, FrameStage stage, PixelEncoding encoding, PixelFormat pixelFormat,
            FrameStorageKind transport, DrawPrecision precision, SurfaceFormat? surfaceFormat,
            bool isPremultiplied, bool automaticSrgbConversion, bool appliesColorContext,
            FrameBounds semanticBounds, FrameBounds drawingBounds, FrameBounds layoutBounds,
            FrameBounds rasterBounds, StorageDimensions storage, string provenance,
            IReadOnlyDictionary<string, string>? metadata = null, EffectExecutionStamp? effect = null,
            ColorEncoding? pixelEncoding = null)
            : this(false, null, frame, binding, context, resource, stage, encoding, pixelFormat, transport, precision, surfaceFormat, isPremultiplied, automaticSrgbConversion, appliesColorContext, semanticBounds, drawingBounds, layoutBounds, rasterBounds, storage, provenance, metadata, effect, pixelEncoding) { }

        internal ColorFrameInfo(RgbColorSemantics rgbSemantics, FrameStamp frame, BindingStamp binding, ExecutionContextStamp context,
            ResourceStamp resource, FrameStage stage, PixelEncoding encoding, PixelFormat pixelFormat,
            FrameStorageKind transport, DrawPrecision precision, SurfaceFormat? surfaceFormat,
            bool isPremultiplied, bool automaticSrgbConversion, bool appliesColorContext,
            FrameBounds semanticBounds, FrameBounds drawingBounds, FrameBounds layoutBounds,
            FrameBounds rasterBounds, StorageDimensions storage, string provenance,
            IReadOnlyDictionary<string, string>? metadata = null, EffectExecutionStamp? effect = null,
            ColorEncoding? pixelEncoding = null, RgbColorDescription? color = null)
            : this(true, rgbSemantics, frame, binding, context, resource, stage, encoding, pixelFormat, transport, precision, surfaceFormat, isPremultiplied, automaticSrgbConversion, appliesColorContext, semanticBounds, drawingBounds, layoutBounds, rasterBounds, storage, provenance, metadata, effect, pixelEncoding)
        {
            if (color is not null && (!color.Encoding.Equals(PixelEncoding) || color.Pixels != Encoding || color.Semantics != RgbSemantics))
            {
                throw new ArgumentException("Frozen color differs from the actual RGB frame.", nameof(color));
            }

            this.color = color;
        }

        private ColorFrameInfo(bool rgbContract, RgbColorSemantics? rgbSemantics, FrameStamp frame, BindingStamp binding, ExecutionContextStamp context,
            ResourceStamp resource, FrameStage stage, PixelEncoding encoding, PixelFormat pixelFormat,
            FrameStorageKind transport, DrawPrecision precision, SurfaceFormat? surfaceFormat,
            bool isPremultiplied, bool automaticSrgbConversion, bool appliesColorContext,
            FrameBounds semanticBounds, FrameBounds drawingBounds, FrameBounds layoutBounds,
            FrameBounds rasterBounds, StorageDimensions storage, string provenance,
            IReadOnlyDictionary<string, string>? metadata, EffectExecutionStamp? effect,
            ColorEncoding? pixelEncoding)
        {
            if (!frame.IsValid || !binding.IsValid || !context.IsValid || !resource.IsValid ||
                frame.Root.HostGeneration != binding.HostGeneration ||
                (effect is { } stamp && (!stamp.IsValid || stamp.HostGeneration != binding.HostGeneration)))
            {
                throw new ArgumentException("Invalid or mismatched identity.");
            }

            ArgumentNullException.ThrowIfNull(encoding);
            if (rgbContract && rgbSemantics is null || RgbFrameContract.IsStage(stage) != rgbContract)
            {
                throw new ArgumentException("An optional RGB stage requires its RGB contract constructor.");
            }

            if (!rgbContract && encoding.UnitNits is null && (stage is not (FrameStage.DecodedSourceRgb or FrameStage.DecodedSourceRgbFloat32) || encoding.ReferenceWhite != 1))
            {
                throw new ArgumentException("Relative white is valid only before input placement.");
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(provenance);
            if (!Enum.IsDefined(stage) || !Enum.IsDefined(pixelFormat) || !Enum.IsDefined(transport) ||
                !Enum.IsDefined(precision) || !semanticBounds.IsValid || !drawingBounds.IsValid ||
                !layoutBounds.IsValid || !rasterBounds.IsValid || !storage.IsValid)
            {
                throw new ArgumentException("Invalid frame shape or contract.");
            }

            if (automaticSrgbConversion || appliesColorContext ||
                isPremultiplied != (encoding.Alpha == AlphaMode.Premultiplied) ||
                (transport == FrameStorageKind.DeferredGraph ? surfaceFormat is not null :
                    surfaceFormat is null || !Enum.IsDefined(surfaceFormat.Value) ||
                    surfaceFormat != (pixelFormat == PixelFormat.Bgra8Unorm ? YMM4ColorManagementPlugin.PluginApi.Frames.SurfaceFormat.B8G8R8A8Unorm :
                        pixelFormat == PixelFormat.Rgba32Float ? YMM4ColorManagementPlugin.PluginApi.Frames.SurfaceFormat.R32G32B32A32Float : YMM4ColorManagementPlugin.PluginApi.Frames.SurfaceFormat.R16G16B16A16Float)))
            {
                throw new ArgumentException("Invalid transport or implicit color conversion.");
            }

            if (stage == FrameStage.CanonicalWorking &&
                (pixelFormat != PixelFormat.Rgba16Float || encoding.Primaries != ColorPrimaries.Bt2020 ||
                 encoding.Transfer != ColorTransfer.Linear || encoding.Matrix != ColorMatrix.IdentityRgb ||
                 encoding.Range != ColorRange.FloatUnbounded || !isPremultiplied ||
                 !encoding.AllowsNegative || !encoding.AllowsOverRange || !encoding.RejectsNonFinite ||
                 Math.Abs(encoding.ReferenceWhiteNits.GetValueOrDefault() - 100) > 1e-9 || Math.Abs(encoding.UnitNits.GetValueOrDefault() - 100) > 1e-9))
            {
                throw new ArgumentException("Canonical pixel contract mismatch.");
            }

            if (stage == FrameStage.DecodedSourceRgb &&
                (pixelFormat != PixelFormat.Rgba16Float || encoding.Matrix != ColorMatrix.IdentityRgb ||
                 encoding.Range != ColorRange.FloatUnbounded))
            {
                throw new ArgumentException("Decoded RGB pixel contract mismatch.");
            }

            if (stage == FrameStage.DecodedSourceRgbFloat32 &&
                (pixelFormat != PixelFormat.Rgba32Float || precision != DrawPrecision.Float32 ||
                 encoding.Primaries != ColorPrimaries.Bt2020 || encoding.Transfer != ColorTransfer.Linear ||
                 encoding.Matrix != ColorMatrix.IdentityRgb || encoding.Range != ColorRange.FloatUnbounded ||
                 encoding.UnitNits is not null || encoding.ReferenceWhite != 1 || !isPremultiplied ||
                 !encoding.AllowsNegative || !encoding.AllowsOverRange || !encoding.RejectsNonFinite))
            {
                throw new ArgumentException("Float image RGB pixel contract mismatch.");
            }

            if (pixelFormat == PixelFormat.Rgba32Float && stage != FrameStage.DecodedSourceRgbFloat32 && !rgbContract)
            {
                throw new ArgumentException("FP32 requires the optional image input contract.");
            }

            if (stage == FrameStage.PreviewAppearanceLinear &&
                (pixelFormat != PixelFormat.Rgba16Float || encoding.Transfer != ColorTransfer.Linear ||
                 !isPremultiplied || !encoding.RejectsNonFinite))
            {
                throw new ArgumentException("Preview appearance pixel contract mismatch.");
            }

            if (stage == FrameStage.StandardSdrBgra &&
                (pixelFormat != PixelFormat.Bgra8Unorm || !isPremultiplied ||
                 encoding.AllowsNegative || encoding.AllowsOverRange))
            {
                throw new ArgumentException("Standard SDR pixel contract mismatch.");
            }

            if (stage is FrameStage.PreviewDeliveryRgb or FrameStage.OutputEncodedRgb &&
                encoding.Matrix != ColorMatrix.IdentityRgb)
            {
                throw new ArgumentException("Delivery RGB pixel contract mismatch.");
            }

            Frame = frame;
            Binding = binding;
            Context = context;
            Resource = resource;
            Stage = stage;
            Encoding = encoding;
            PixelFormat = pixelFormat;
            Transport = transport;
            Precision = precision;
            SurfaceFormat = surfaceFormat;
            IsPremultiplied = isPremultiplied;
            SemanticBounds = semanticBounds;
            DrawingBounds = drawingBounds;
            LayoutBounds = layoutBounds;
            RasterBounds = rasterBounds;
            Storage = storage;
            Provenance = provenance;
            Effect = effect;
            Metadata = new ReadOnlyDictionary<string, string>(metadata is null ? new(StringComparer.Ordinal) :
                new Dictionary<string, string>(metadata, StringComparer.Ordinal));
            PixelEncoding = pixelEncoding ?? (stage == FrameStage.CanonicalWorking
                ? ColorEncoding.Canonical : throw new ArgumentException("An explicit pixel encoding is required."));
            if (stage == FrameStage.CanonicalWorking && !PixelEncoding.IsCanonical)
            {
                throw new ArgumentException("Canonical frame requires the canonical pixel encoding.");
            }

            if (encoding.UnitNits is null && PixelEncoding.IsCanonical)
            {
                throw new ArgumentException("Relative input is not the absolute Canonical encoding.");
            }

            if ((encoding.Primaries == ColorPrimaries.DefinitionBased || encoding.Transfer == ColorTransfer.DefinitionBased) &&
                (PixelEncoding.IsCanonical || !rgbContract && stage is not (FrameStage.DecodedSourceRgb or FrameStage.OutputEncodedRgb)))
            {
                throw new ArgumentException("Definition-based RGB requires an exact non-Canonical definition in a working input/output stage.");
            }

            if (rgbContract)
            {
                RgbFrameContract.Validate(stage, encoding, PixelEncoding, pixelFormat, precision, rgbSemantics!);
            }

            RgbSemantics = rgbSemantics;
        }
        internal RgbColorSemantics? RgbSemantics
        {
            get;
        }
        internal string? RgbContractId => RgbSemantics is null ? null : RgbFrameContract.ContractId;
        public FrameStamp Frame
        {
            get;
        }
        public BindingStamp Binding
        {
            get;
        }
        public ExecutionContextStamp Context
        {
            get;
        }
        public ResourceStamp Resource
        {
            get;
        }
        public FrameStage Stage
        {
            get;
        }
        internal PixelEncoding Encoding
        {
            get;
        }
        internal ColorEncoding PixelEncoding
        {
            get;
        }
        public PixelFormat PixelFormat
        {
            get;
        }
        public FrameStorageKind Transport
        {
            get;
        }
        public DrawPrecision Precision
        {
            get;
        }
        public SurfaceFormat? SurfaceFormat
        {
            get;
        }
        internal bool IsPremultiplied
        {
            get;
        }
        public FrameBounds SemanticBounds
        {
            get;
        }
        public FrameBounds DrawingBounds
        {
            get;
        }
        public FrameBounds LayoutBounds
        {
            get;
        }
        public FrameBounds RasterBounds
        {
            get;
        }
        public StorageDimensions Storage
        {
            get;
        }
        internal string Provenance
        {
            get;
        }
        internal IReadOnlyDictionary<string, string> Metadata
        {
            get;
        }
        internal EffectExecutionStamp? Effect
        {
            get;
        }
    }
}
