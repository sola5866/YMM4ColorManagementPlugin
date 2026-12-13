using YMM4ColorManagementPlugin.Preview.Diagnostics;
using System.Collections.Concurrent;
using SharpGen.Runtime;

namespace YMM4ColorManagementPlugin.Preview.Rendering
{
    // GPU の完了または解放を確認できなかったネイティブ参照を保持する。
    // 工程の所有者、借用コンテキスト、コールバック、ホストオブジェクトは隔離先へ渡さない。
    internal static class PreviewNativeIsolation
    {
        private sealed record NativeBundle(ComObject[] Resources, string Reason);
        private static readonly ConcurrentBag<NativeBundle> retained = new();
        internal static int RetainedCountForTests => retained.Count;

        internal static void Retain(IEnumerable<ComObject> resources, string reason = "native-release-failed")
        {
            var live = resources.Where(static value => value.NativePointer != 0).ToArray();
            if (live.Length == 0)
            {
                return;
            }

            retained.Add(new(live, reason));
            WindowsProbeLog.Shutdown("native-bundle-isolated", detail:
                $"reason={reason};resources={string.Join(',', live.Select(static value => value.GetType().Name + ":0x" + value.NativePointer.ToString("X")))}");
        }
    }
}
