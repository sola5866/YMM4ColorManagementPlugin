// ピーク輝度や基準白の取得方法、HLG ガンマ、出力先の設定値を保存形式でも照合する列挙値で表す。
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization
{

    public enum CstInputPeakSource
    {
        Metadata, Manual
    }
    public enum CstOutputPeakSource
    {
        Project, Manual
    }

    public enum CstHlgGammaMode
    {
        Manual, Automatic
    }
    public enum CstWhiteLuminanceMode
    {
        Manual, Automatic
    }
    public enum CstOutputTarget
    {
        Timeline = 1, Explicit = 2
    }
}
