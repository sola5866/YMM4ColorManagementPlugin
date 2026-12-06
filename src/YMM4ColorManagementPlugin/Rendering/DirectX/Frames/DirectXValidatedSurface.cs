using YMM4ColorManagementPlugin.PluginApi.Frames;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames
{
    /// <summary>完了済み候補の画像、資源、公開世代、描画領域を対応付けます。
    /// RGBv2 は加工前の数値を渡します。旧方式のストレージでは有限値である証拠も必要です。
    /// ネイティブ参照は所有しません。公開側のストレージと上流の借用が、すべての利用が終わるまで
    /// コピー元を変更不可に保ちます。公開世代の照合により返却後の誤った再利用を拒否します。</summary>
    internal sealed class DirectXValidatedSurface
    {
        private readonly ColorEncodingCandidate? candidate;
        private readonly ColorEncodingInputCapture? captured;
        private readonly long epoch;
        private readonly nint graphIdentity;
        private readonly FrameRasterGeometry geometry;
        private DirectXValidatedSurface(ColorEncodingCandidate candidate, nint graphIdentity, FrameRasterGeometry geometry)
        {
            this.candidate = candidate;
            epoch = candidate.ValidationEpoch;
            this.graphIdentity = graphIdentity;
            this.geometry = geometry;
        }
        private DirectXValidatedSurface(ColorEncodingInputCapture capture, nint graphIdentity, FrameRasterGeometry geometry)
        {
            captured = capture;
            epoch = capture.SubmissionEpoch;
            this.graphIdentity = graphIdentity;
            this.geometry = geometry;
        }
        private bool IsCurrent => candidate?.IsMaterializedSourceCurrent(epoch) ?? captured!.IsCompletedRgbSource(epoch);

        internal static DirectXValidatedSurface CreateFromCapture(ColorEncodingInputCapture capture, ID2D1Bitmap1 bitmap, ID2D1Image graph)
        {
            var geometry = capture.OutputGeometry;
            if (!capture.IsCompletedRgbPlacement(bitmap, capture.SubmissionEpoch) || geometry.SemanticBounds != geometry.RasterBounds
                || geometry.DrawingBounds != geometry.RasterBounds || capture.PositionedImage.NativePointer != graph.NativePointer)
            {
                throw new InvalidOperationException("completed-rgb-capture-position-mismatch");
            }

            return new(capture, graph.NativePointer, geometry);
        }

        internal static DirectXValidatedSurface? TryCreate(ColorEncodingInputCapture capture, ColorEncodingCandidate candidate, ID2D1Image graph)
        {
            var geometry = capture.OutputGeometry;
            if (!candidate.IsMaterializedSourceCurrent(candidate.ValidationEpoch) || geometry.SemanticBounds != geometry.RasterBounds
                || geometry.DrawingBounds != geometry.RasterBounds || capture.PositionedImage.NativePointer != graph.NativePointer)
            {
                return null;
            }
            // 有効な候補が保持するものと同じ ID2D1Bitmap1 インターフェースでポインターを比較する。
            if (capture.PositionedInputIdentity != candidate.Image.NativePointer)
            {
                return null;
            }

            return new(candidate, graph.NativePointer, geometry);
        }
        internal bool Matches(ColorFrameInfo header, ID2D1Image graph)
            => IsCurrent && graph.NativePointer == graphIdentity
                && header.IsPremultiplied && MatchesFormat(header)
                && header.SemanticBounds == geometry.SemanticBounds && header.DrawingBounds == geometry.DrawingBounds
                && header.LayoutBounds == geometry.LayoutBounds && header.RasterBounds == geometry.RasterBounds
                && header.Storage == new StorageDimensions(geometry.StorageWidth, geometry.StorageHeight);
        private bool MatchesFormat(ColorFrameInfo header)
            => candidate is null
                ? header.RgbSemantics is not null && header.PixelFormat == PixelFormat.Rgba32Float && header.Precision == DrawPrecision.Float32
                : header.PixelFormat == candidate.PixelFormat && (header.RgbSemantics is null
                    ? candidate.NumericStorage != ShaderGeneration.ColorEncodingNumericStorage.Rgb32 && header.Precision == DrawPrecision.Float16
                    : candidate.NumericStorage != ShaderGeneration.ColorEncodingNumericStorage.Legacy16 && (header.PixelFormat == PixelFormat.Rgba16Float || header.Precision == DrawPrecision.Float32));
        internal void ExecuteTo(ColorEncodingCandidate target, ID3D11DeviceContext1 context, ColorEncodingResources resources, CancellationToken cancellation)
        {
            if (!IsCurrent)
            {
                throw new InvalidOperationException("rgb-surface-proof-stale");
            }

            if (candidate is not null)
            {
                target.Execute(context, resources, candidate, epoch, cancellation);
            }
            else
            {
                target.Execute(context, resources, captured!, epoch, cancellation);
            }
        }
        internal bool WasNumericallyScanned => candidate?.IsValidationCurrent(epoch) == true;
        internal void SubmitRgbTo(ColorEncodingRgbBatch batch, ColorEncodingCandidate target, ColorEncodingResources resources)
        {
            if (!IsCurrent)
            {
                throw new InvalidOperationException("rgb-batch-source-proof-stale");
            }

            if (candidate is not null)
            {
                batch.SubmitFirst(target, resources, candidate, epoch);
            }
            else
            {
                batch.SubmitFirst(target, resources, captured!, epoch);
            }
        }
    }
}
