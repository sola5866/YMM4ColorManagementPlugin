// ピーク輝度や基準白の取得方法、HLG ガンマ、出力先の設定値を保存形式でも照合する列挙値で表す。
#if YMM4_CST_ADAPTER_WIRE
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings
#else
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization
#endif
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
