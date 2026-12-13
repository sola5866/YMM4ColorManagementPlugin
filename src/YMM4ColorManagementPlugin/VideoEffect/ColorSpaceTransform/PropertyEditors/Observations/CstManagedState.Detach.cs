// プロジェクトから接続を解除するときは改訂番号を進め、取得済みの入力とトーンの観測値を消してから画面を更新する。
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
        internal void DetachProject()
        {
            lock (projectContextGate)
            {
                effect.AdvanceCstToneRevision();
                projectNotificationReceived = true;
                projectContext = null;
                placementRevision = 0;
                hasWorkingInput = false;
                knownInputColor = null;
                Volatile.Write(ref mixedTimelineSettings, false);
                isFace = false;
                ClearInputObservation();
            }
            effect.ResetCstTone();
            PublishDisplay();
        }
    }
}
