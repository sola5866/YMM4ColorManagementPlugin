// 合成結果が作業 RGB かどうか、再拡張の可否と内容識別子、ピーク輝度を一緒に渡す。
namespace YMM4ColorManagementPlugin.Preview.FrameInputs
{
    internal sealed record WindowsTimelineCompositeColorState(
        bool IsWorkingRgb,
        bool MustNotReExpand,
        string ContentFingerprint,
        double MaxPeakNits);
}
