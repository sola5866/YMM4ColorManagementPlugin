// 自動のシーン白は、入力伝達関数に応じて配置先または入力フレームの基準白を表示する。
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings;

using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Newtonsoft.Json;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.ItemEditor.CustomVisibilityAttributes;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Observations
{
    internal sealed partial class CstManagedState
    {

        public bool ShowInputScene => CstColorDefinitions.HasRole(EditorAxis(true, true), CstTransferRole.Scene);
        internal CstWhiteLuminanceMode SceneWhiteMode => model.SceneWhiteMode;

        internal double SceneWhiteNits => model.SceneWhiteNits;

        public CstWhiteLuminanceMode EditorSceneWhiteMode
        {
            get => UseAutomaticInputColor ? CstWhiteLuminanceMode.Automatic : SceneWhiteMode;
        }
        public double EditorSceneWhiteNits
        {
            get => UseAutomaticInputColor || SceneWhiteMode == CstWhiteLuminanceMode.Automatic
                ? CstColorDefinitions.AutomaticSceneWhite(UseAutomaticInputColor ? null : model.SourceTransferId,
                    ObservedInput.CurrentSemantics?.ReferenceWhiteNits, ObservedProjectInputWhite) ?? double.NaN
                : SceneWhiteNits;

        }
    }
}
