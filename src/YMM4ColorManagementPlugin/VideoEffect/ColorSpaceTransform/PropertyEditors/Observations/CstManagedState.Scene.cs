// 自動のシーン白は、入力伝達関数に応じて配置先または入力フレームの基準白を表示する。
using System.ComponentModel;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Planning;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Color;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.Observations
{
    internal sealed partial class CstManagedState
    {

        public bool ShowInputScene => CstColorDefinitions.HasRole(EditorAxis(true, true), CstTransferRole.Scene);
        internal CstWhiteLuminanceMode SceneWhiteMode => Planning.SceneWhiteMode;

        internal double SceneWhiteNits => Planning.SceneWhiteNits;

        public CstWhiteLuminanceMode EditorSceneWhiteMode
        {
            get => UseAutomaticInputColor ? CstWhiteLuminanceMode.Automatic : SceneWhiteMode;
        }
        public double EditorSceneWhiteNits
        {
            get => UseAutomaticInputColor || SceneWhiteMode == CstWhiteLuminanceMode.Automatic
                ? CstColorDefinitions.AutomaticSceneWhite(UseAutomaticInputColor ? null : Planning.SourceTransferId,
                    ObservedInput.Current?.ReferenceWhiteNits, ObservedProjectInputWhite) ?? double.NaN
                : SceneWhiteNits;

        }
    }
}
