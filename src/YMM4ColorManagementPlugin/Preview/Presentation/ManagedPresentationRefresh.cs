namespace YMM4ColorManagementPlugin.Preview.Presentation
{
    internal static class ManagedPresentationRefresh
    {
        internal static readonly ManagedPresentationRefreshSelect Select = Compare;

        private static string? Compare((string Generation, string Target, string Profile, long Revision)? prior,
            (string Generation, string Target, string Profile, long Revision) next)
        {
            // 初めて表示状態を確定したら停止中のプレーヤーを再描画し、同じ観測の繰り返しでは更新を省く。
            if (prior is not { } previous)
            {
                return "display-state";
            }

            if (previous.Revision == next.Revision && previous.Generation == next.Generation)
            {
                return null;
            }

            if (previous.Profile != next.Profile)
            {
                return "monitor-profile";
            }

            if (previous.Target != next.Target)
            {
                return "monitor-association";
            }

            return "display-state";
        }
    }

}
