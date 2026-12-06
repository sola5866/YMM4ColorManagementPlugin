using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion
{
    // 一つの有効なマーカー、または発行側の上限付き待機用在庫が所有する。
    // マーカーの完了状態は資源と一緒に移さず、GPU の所有状態が不明な資源も在庫に戻さない。
    internal sealed class DirectXCompletionResources : IDisposable
    {
        internal ID2D1DeviceContext? Context;
        internal ID3D11Device1? Device;
        internal ID3D11DeviceContext? Queue;
        internal ID3D11Query? Query;
        private static long created, reused;
        internal static long Created => Interlocked.Read(ref created);
        internal static long Reused => Interlocked.Read(ref reused);
        internal static void RecordReuse() => Interlocked.Increment(ref reused);
        internal void Initialize(DirectXFrameIdentityOwner owner, ID2D1DeviceContext borrowed, Action? afterQueue = null)
        {
            Context = owner.RetainContext(borrowed);
            owner.RetainQueue(Context, out Device, out Queue);
            afterQueue?.Invoke();
            Query = Device.CreateQuery(QueryType.Event);
            Interlocked.Increment(ref created);
        }
        internal ComObject[] References() => new ComObject?[] { Query, Queue, Device, Context }
            .OfType<ComObject>().Where(x => x.NativePointer != 0).ToArray();
        internal void Isolate()
        {
            NativeResourceIsolation.Retain(References());
            Query = null;
            Queue = null;
            Device = null;
            Context = null;
        }
        public void Dispose()
        {
            var errors = new List<Exception>();
            foreach (var reference in References())
            {
                try
                {
                    reference.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
            }

            if (errors.Count != 0)
            {
                // 後片付けの失敗を報告する前に、解放されていない独立した参照を保持する。
                Isolate();
                throw new AggregateException("Native query resource cleanup failed.", errors);
            }
            Query = null;
            Queue = null;
            Device = null;
            Context = null;
        }
    }
}
