// プロジェクトから接続を解除するときは改訂番号を進め、取得済みの入力とトーンの観測値を消してから画面を更新する。
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings;

using YMM4ColorManagementPlugin.PluginApi.Effects;
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Observations
{
    internal sealed partial class CstManagedState
    {
        internal void DetachProject()
        {
            lock (projectContextGate)
            {
                model.AdvanceToneRevision();
                projectNotificationReceived = true;
                projectContext = null;
                placementRevision = 0;
                hasWorkingInput = false;
                knownInputColor = null;
                Volatile.Write(ref mixedTimelineSettings, false);
                isFace = false;
                ClearInputObservation();
            }
            model.ResetTone();
            PublishDisplay();
        }
    }
}
