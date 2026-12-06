// DisplayConfig のネイティブ構造体とマネージド宣言の照合に使う、各構造体のバイト数をまとめる。
namespace YMM4ColorManagementPlugin.Preview.DisplayState.DisplayConfig
{
    internal sealed record PreviewDisplayInteropLayout(
        int LuidSize,
        int HeaderSize,
        int PathSourceInfoSize,
        int PathTargetInfoSize,
        int PathInfoSize,
        int ModeInfoSize,
        int SourceDeviceNameSize,
        int AdvancedColorInfo2Size,
        int SdrWhiteLevelSize);
}
