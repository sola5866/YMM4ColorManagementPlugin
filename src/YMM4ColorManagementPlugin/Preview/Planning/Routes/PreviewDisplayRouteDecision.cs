// 同じ観測から選んだ表示経路と、その描画先・変換条件を識別する世代を保持する。
using YMM4ColorManagementPlugin.Preview.DisplayState;

namespace YMM4ColorManagementPlugin.Preview.Planning.Routes
{
    internal sealed record PreviewDisplayRouteDecision(
        PreviewDisplayRouteKind Route,
        PreviewDisplaySnapshot Snapshot,
        PreviewDisplayRouteParameters Parameters,
        bool RequiresScRgb,
        string TargetIdentity,
        string ParameterGeneration,
        string Generation,
        string Reason)
    {
        internal ManagedPreviewPlanner? Planner
        {
            get; init;
        }
        internal object? PlanObservation
        {
            get; init;
        }
        internal bool IsAvailable => Route != PreviewDisplayRouteKind.Unavailable;
    }
}
