using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using System.Collections.Frozen;

namespace YMM4ColorManagementPlugin.PluginApi.Frames
{
    internal enum RgbFrameTargetMode
    {
        Explicit = 1, ProjectOutput, Working
    }

    /// <summary>入力・エフェクト・プレビュー・Writer で共有するオプション機能です。
    /// 対応機能を確認しても、ネイティブ資源へのアクセス権限やフレームの所有権は得られません。</summary>
    internal interface IRgbFrameCapability
    {
        RgbFrameCapabilities RgbFrameCapabilities
        {
            get;
        }
    }

    internal sealed class RgbFrameCapabilities : IEquatable<RgbFrameCapabilities>
    {
        public RgbFrameCapabilities(string contractId,
            IEnumerable<PixelFormat> formats, IEnumerable<DrawPrecision> precisions)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(contractId);
            ArgumentNullException.ThrowIfNull(formats);
            ArgumentNullException.ThrowIfNull(precisions);
            ContractId = contractId;
            Formats = formats.ToFrozenSet();
            Precisions = precisions.ToFrozenSet();
            if (Formats.Count == 0 || Precisions.Count == 0 || Formats.Any(x => !Enum.IsDefined(x)) || Precisions.Any(x => !Enum.IsDefined(x)))
            {
                throw new ArgumentException("rgb-capability-shape-invalid");
            }
        }
        public string ContractId
        {
            get;
        }
        public IReadOnlySet<PixelFormat> Formats
        {
            get;
        }
        public IReadOnlySet<DrawPrecision> Precisions
        {
            get;
        }
        public bool Supports(RgbFrameRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            return ContractId == RgbFrameContract.ContractId &&
                Formats.Contains(request.PixelFormat) && Precisions.Contains(request.Precision);
        }
        public bool Equals(RgbFrameCapabilities? other) => other is not null && ContractId == other.ContractId &&
            Formats.SetEquals(other.Formats) && Precisions.SetEquals(other.Precisions);
        public override bool Equals(object? other) => other is RgbFrameCapabilities value && Equals(value);
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(ContractId);
    }

    /// <summary>実行資源を取得せずに表現を厳密に指定する要求です。格納形式、実行操作、世代を実際の色の意味と一緒に紐付け、
    /// 暗黙の画素表現への代替は行いません。</summary>
    internal sealed class RgbFrameRequest
    {
        public RgbFrameRequest(FrameStamp frame, string operationToken, long projectGeneration,
            long targetGeneration, FrameStage stage, ColorEncoding encoding, PixelEncoding pixels,
            RgbColorSemantics semantics, PixelFormat pixelFormat, DrawPrecision precision,
            StorageDimensions storage, FrameBounds semanticBounds, FrameBounds drawingBounds, FrameBounds layoutBounds, FrameBounds rasterBounds, RgbFrameTargetMode targetMode = RgbFrameTargetMode.Explicit,
            string? deliveryPlanFingerprint = null)
        {
            if (!frame.IsValid || projectGeneration <= 0 || targetGeneration <= 0 || !storage.IsValid || !semanticBounds.IsValid || !drawingBounds.IsValid || !layoutBounds.IsValid || !rasterBounds.IsValid || !Enum.IsDefined(targetMode))
            {
                throw new ArgumentException("rgb-request-identity-invalid");
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(operationToken);
            if (deliveryPlanFingerprint is not null)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(deliveryPlanFingerprint);
            }

            RgbFrameContract.Validate(stage, pixels, encoding, pixelFormat, precision, semantics);
            Frame = frame;
            OperationToken = operationToken;
            ProjectGeneration = projectGeneration;
            TargetGeneration = targetGeneration;
            Stage = stage;
            Encoding = encoding;
            Pixels = pixels;
            Semantics = semantics;
            PixelFormat = pixelFormat;
            Precision = precision;
            Storage = storage;
            SemanticBounds = semanticBounds;
            DrawingBounds = drawingBounds;
            LayoutBounds = layoutBounds;
            RasterBounds = rasterBounds;
            TargetMode = targetMode;
            DeliveryPlanFingerprint = deliveryPlanFingerprint;
        }
        public FrameStamp Frame
        {
            get;
        }
        public string OperationToken
        {
            get;
        }
        public long ProjectGeneration
        {
            get;
        }
        public long TargetGeneration
        {
            get;
        }
        public FrameStage Stage
        {
            get;
        }
        public ColorEncoding Encoding
        {
            get;
        }
        public PixelEncoding Pixels
        {
            get;
        }
        public RgbColorSemantics Semantics
        {
            get;
        }
        public PixelFormat PixelFormat
        {
            get;
        }
        public DrawPrecision Precision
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
        public RgbFrameTargetMode TargetMode
        {
            get;
        }
        public string? DeliveryPlanFingerprint
        {
            get;
        }
    }

    /// <summary>受理時に確認するのは宣言です。パイプラインが確定済みの定義と照合して数値計算を解決します。Rendering は既存のリースを使い、
    /// ネイティブ資源、デバイス、スコープ、実際の画素、GPU 完了を引き続き検証します。</summary>
    internal sealed class RgbFrameAcceptance
    {
        private RgbFrameAcceptance(RgbFrameRequest request, ColorFrameInfo actual)
        {
            Request = request;
            Actual = actual;
        }
        public RgbFrameRequest Request
        {
            get;
        }
        public ColorFrameInfo Actual
        {
            get;
        }
        public static bool TryCreate(RgbFrameCapabilities? capabilities, RgbFrameRequest request, ColorFrameInfo actual,
            string operationToken, long projectGeneration, long targetGeneration, string? appliedDeliveryPlanFingerprint,
            out RgbFrameAcceptance? accepted, out string reason)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(actual);
            accepted = null;
            reason = "rgb-request-capability-unavailable";
            if (capabilities is null || !capabilities.Supports(request))
            {
                return false;
            }

            reason = "rgb-request-stale-or-mismatching-result";
            if (operationToken != request.OperationToken || projectGeneration != request.ProjectGeneration || targetGeneration != request.TargetGeneration ||
                appliedDeliveryPlanFingerprint != request.DeliveryPlanFingerprint || actual.Frame != request.Frame ||
                actual.Stage != request.Stage || !actual.PixelEncoding.Equals(request.Encoding) || actual.Encoding != request.Pixels ||
                actual.RgbSemantics != request.Semantics || actual.PixelFormat != request.PixelFormat || actual.Precision != request.Precision ||
                actual.Storage != request.Storage || actual.SemanticBounds != request.SemanticBounds || actual.DrawingBounds != request.DrawingBounds ||
                actual.LayoutBounds != request.LayoutBounds || actual.RasterBounds != request.RasterBounds)
            {
                return false;
            }

            accepted = new(request, actual);
            reason = "rgb-request-accepted";
            return true;
        }
        public bool Matches(IColorFrame frame)
        {
            ArgumentNullException.ThrowIfNull(frame);
            return FrameBorrow.Matches(Actual, frame.Info);
        }
    }

    /// <summary>既存の入力・エフェクト・プレビュー・Writer アクセスが備えられるオプションです。
    /// 返すリースの所有権と後片付けは、ほかの IColorFrame と同じ契約に従います。</summary>
    internal interface IRgbFrameAccess
    {
        /// <summary>成功時は条件に合った所有リースと受理結果を返し、失敗時は両方 null を返します。
        /// 保持参照を得ても、既存のネイティブコールバックや読取りのスコープは延長されません。GPU 完了は別に確認します。</summary>
        bool TryAcquireFrame(RgbFrameRequest request, out IColorFrame? frame,
            out RgbFrameAcceptance? acceptance, out string reason);
    }
}
