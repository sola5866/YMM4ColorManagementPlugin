// DisplayConfig が報告するアクティブ色モードの値を表す。解釈できない値は Unknown として扱う。
namespace YMM4ColorManagementPlugin.Preview.DisplayState
{
    internal enum PreviewAdvancedColorMode
    {
        Unknown = -1,
        Sdr = 0,
        Wcg = 1,
        Hdr = 2,
    }
}
