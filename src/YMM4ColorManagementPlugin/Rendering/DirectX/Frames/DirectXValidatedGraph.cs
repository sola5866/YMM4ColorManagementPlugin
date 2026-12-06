using YMM4ColorManagementPlugin.PluginApi.Frames;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.PluginApi;
using Vortice.Direct3D11;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames
{
    /// <summary>評価済みの変更されていない遅延グラフ一つに対する数値検証結果です。
    /// 出力と上流の借用がストレージを変更不可に保ちます。この検証結果に
    /// 評価権限や FP16 サーフェスの証拠は含みません。</summary>
    internal sealed class DirectXValidatedGraph
    {
        private readonly ColorEncodingCandidate? candidate;
        private readonly long epoch;
        private readonly nint graphIdentity;
        private readonly ColorFrameInfo validated;
        private readonly ColorEncodingInputCapture? snapshot;
        private readonly long snapshotEpoch;
        private readonly Func<bool>? acceptedSourceCurrent;
        private readonly FrameBounds sourceBounds;
        private readonly StorageDimensions sourceStorage;
        private readonly bool replayStable;
        private readonly Func<bool>? replayCurrent;
        internal bool ReplayStable => acceptedSourceCurrent is not null ? acceptedSourceCurrent() : replayStable && (replayCurrent?.Invoke() ?? true);
        private DirectXValidatedGraph(ID2D1Image graph, FrameBounds bounds, StorageDimensions storage, Func<bool> current)
        {
            graphIdentity = graph.NativePointer;
            sourceBounds = bounds;
            sourceStorage = storage;
            acceptedSourceCurrent = current;
            validated = null!;
        }
        // 同梱の出力元アダプター専用の入口であり、公開ヘッダーによる主張は受け付けない。
        // 現行性は、変更不可の素材の借用と、その公開世代を照合して確認する。
        internal static DirectXValidatedGraph FromAcceptedSource(ID2D1Image graph, FrameBounds bounds, StorageDimensions storage, Func<bool> current)
        {
            if (graph.NativePointer == 0 || !current())
            {
                throw new InvalidOperationException("Accepted source pixels are no longer current.");
            }

            return new(graph, bounds, storage, current);
        }
        internal bool IsAcceptedSource => acceptedSourceCurrent is not null;
        private DirectXValidatedGraph(ColorEncodingCandidate candidate, ID2D1Image graph, ColorFrameInfo header, ColorEncodingInputCapture? snapshot, bool replayStable, Func<bool>? replayCurrent)
        {
            this.candidate = candidate;
            epoch = candidate.ValidationEpoch;
            graphIdentity = graph.NativePointer;
            validated = header;
            this.snapshot = snapshot;
            snapshotEpoch = snapshot?.SubmissionEpoch ?? 0;
            this.replayStable = replayStable;
            this.replayCurrent = replayCurrent;
        }

        internal static DirectXValidatedGraph? TryCreate(ColorEncodingCandidate candidate, ID2D1Image graph, ColorFrameInfo header, ColorEncodingInputCapture? snapshot = null, bool replayStable = false, Func<bool>? replayCurrent = null)
            => candidate.IsGraphValidationCurrent(candidate.ValidationEpoch) && graph.NativePointer != 0
                && header.SemanticBounds == header.RasterBounds && header.DrawingBounds == header.RasterBounds
                ? new(candidate, graph, header, snapshot, replayStable, replayCurrent) : null;

        // ここで行うのは数値の検証だけ。公開出力と後続の Encode は、
        // 下流の補間も含め、元の遅延グラフを使い続ける。
        internal ID2D1Image? TryBorrowSnapshot(ID2D1DeviceContext context, ColorFrameInfo header, ID2D1Image graph)
            => Matches(header, graph) && candidate is not null && snapshot is not null && snapshot.IsValidatedBy(candidate) && !candidate.TransparentAlphaNormalized
                && snapshot.Geometry.SemanticBounds == header.SemanticBounds && snapshot.Geometry.DrawingBounds == header.DrawingBounds
                && snapshot.Geometry.LayoutBounds == header.LayoutBounds && snapshot.Geometry.RasterBounds == header.RasterBounds
                && snapshot.Width == header.Storage.Width && snapshot.Height == header.Storage.Height
                    ? snapshot.TryBorrowValidationSnapshot(context, snapshotEpoch) : null;

        internal bool Matches(ColorFrameInfo header, ID2D1Image graph)
            => acceptedSourceCurrent is not null
                ? acceptedSourceCurrent() && graphIdentity != 0 && graph.NativePointer == graphIdentity
                    && header.PixelFormat == PixelFormat.Rgba32Float && header.Precision == DrawPrecision.Float32 && header.IsPremultiplied
                    && header.SemanticBounds == sourceBounds && header.DrawingBounds == sourceBounds
                    && header.LayoutBounds == sourceBounds && header.RasterBounds == sourceBounds && header.Storage == sourceStorage
                : candidate!.IsGraphValidationCurrent(epoch) && graphIdentity != 0 && graph.NativePointer == graphIdentity
                && header.Frame == validated.Frame && header.Context == validated.Context
                && header.PixelFormat == validated.PixelFormat && header.Precision == validated.Precision && header.IsPremultiplied
                && header.Encoding == validated.Encoding && header.PixelEncoding.Equals(validated.PixelEncoding) && header.RgbSemantics == validated.RgbSemantics
                && (header.RgbSemantics is null
                    ? candidate.NumericStorage == ShaderGeneration.ColorEncodingNumericStorage.Legacy16 && header.PixelFormat == PixelFormat.Rgba16Float && header.Precision == DrawPrecision.Float16
                    : candidate.NumericStorage != ShaderGeneration.ColorEncodingNumericStorage.Legacy16)
                && header.SemanticBounds == validated.SemanticBounds && header.DrawingBounds == validated.DrawingBounds
                && header.LayoutBounds == validated.LayoutBounds && header.RasterBounds == validated.RasterBounds
                && header.Storage == validated.Storage;
    }
}
