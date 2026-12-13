using SharpGen.Runtime;
using System.Collections.Concurrent;

#if YMM4_CST_STANDALONE

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Execution.Retirement
#elif YMM4_IMAGE_INPUT
namespace YMM4ColorManagementPlugin.FileSource.WIC.Execution.Retirement
#elif YMM4_SOURCE_INPUT
namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Retirement
#else
namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement
#endif
{

    // 隔離先はネイティブ参照だけを受け取る。セッション、フレーム、紐付け、コールバック、タスクは引き渡さない。
    internal static class NativeResourceIsolation
    {
        private static readonly ConcurrentBag<ComObject[]> bundles = new();
        internal static void Retain(IEnumerable<ComObject> resources)
        {
            var values = resources.Distinct(ReferenceEqualityComparer.Instance).Cast<ComObject>().ToArray();
            if (values.Length == 0 || values.Any(static value => value is null || value.NativePointer == 0))
            {
                throw new InvalidOperationException("Rendering isolation requires live native resources.");
            }

            bundles.Add(values);
        }
        internal static ComObject[] SnapshotForTests() => bundles.SelectMany(static value => value).ToArray();
    }
}
