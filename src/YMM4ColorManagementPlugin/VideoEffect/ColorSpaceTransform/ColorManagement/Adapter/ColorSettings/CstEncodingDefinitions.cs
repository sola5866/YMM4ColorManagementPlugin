// CST で選べる原色・伝達関数の組を、逆関数と HLG ベクトル処理の対応まで検証してから色定義参照に対応付ける。

using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using static YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings.CstColorDefinitions;
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings
{
    internal static class CstEncodingDefinitions
    {
        internal static EncodingReference Resolve(string gamut, string transfer)
        {
            if (!IsAllowed(gamut, transfer, input: true))
            {
                throw new NotSupportedException("cst-encoding-unsupported:" + gamut + "/" + transfer);
            }

            return SharedColorPresetCatalog.ResolveEncoding(gamut, transfer);
        }
    }
}
