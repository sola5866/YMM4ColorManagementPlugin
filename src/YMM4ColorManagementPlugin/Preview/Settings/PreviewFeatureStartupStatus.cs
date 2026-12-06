// 起動時に機能を要求したか、実際に開始できたか、その理由を設定画面へ渡す。
namespace YMM4ColorManagementPlugin.Preview.Settings
{
    internal sealed record PreviewFeatureStartupStatus(bool Requested, bool Started, string Reason);
}
