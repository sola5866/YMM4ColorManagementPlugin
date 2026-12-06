// 処理段階ごとの観測・成功件数と、ミリ秒単位の平均、95 パーセンタイル、最大時間を記録する。
namespace YMM4ColorManagementPlugin.Preview.Diagnostics
{
    internal readonly record struct WindowsDisplayPerformanceSnapshot(
        string Stage,
        int SampleCount,
        int SuccessCount,
        double AverageMilliseconds,
        double P95Milliseconds,
        double MaximumMilliseconds);
}
