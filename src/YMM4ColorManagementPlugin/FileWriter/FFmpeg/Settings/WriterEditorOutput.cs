using System.Windows;
namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Settings
{
    // 編集画面が表示する通常の設定値。接続先があれば、プロジェクトの出力色を解決する。
    internal sealed record WriterEditorOutput(string EffectiveOutputColorSpaceId, double ReferenceWhiteNits, double? TargetPeakNits, bool IsAccepted = true, string ReasonCode = "accepted", bool ProjectAvailable = true);
}
