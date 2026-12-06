using YukkuriMovieMaker.Commons;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Rendering;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Presentation
{
    internal sealed partial class WindowsPreviewOwner
    {
        // 描画先は待機中の資源を一式保持する。描画処理が借りた一式は GPU 完了確認まで描画側が占有する。
        // 資源一式には、フレーム、プロジェクト、提示側、借用中の入力を保持しない。
        internal sealed class FrameResources : IDisposable
        {
            private readonly IGraphicsDevicesAndContext devices;
            private readonly nint context;
            private readonly int thread = Environment.CurrentManagedThreadId, width, height;
            private readonly long generation;
            private bool disposed, frameEnded;
            internal readonly WindowsPreviewBaseResources Base;
            internal readonly WindowsDisplayTargetResourceOwner Owner;
            internal readonly NativeFrame Native;
            internal YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation.DirectXPreviewSurfaceResources? Surfaces;
            internal static Action? BeforeDetachForTests
            {
                get; set;
            }
            private static long created, reused;
            internal static long Created => Interlocked.Read(ref created);
            internal static long Reused => Interlocked.Read(ref reused);
            internal FrameResources(IGraphicsDevicesAndContext devices, int width, int height, long generation, string identity)
            {
                this.devices = devices;
                context = devices.DeviceContext.NativePointer;
                this.width = width;
                this.height = height;
                this.generation = generation;
                Owner = new(identity);
                Native = new(devices);
                Base = new(devices, width, height);
                Interlocked.Increment(ref created);
            }
            internal void ReturnTo(Action<object, nint, int, int, long, IDisposable> returnIdle)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (thread != Environment.CurrentManagedThreadId)
                {
                    throw new InvalidOperationException("Display resources require their owner thread.");
                }

                returnIdle(devices, context, width, height, generation, this);
            }
            internal void Reuse() => Interlocked.Increment(ref reused);
            internal INativePreviewFrameTransform BeginFrame(YMM4ColorManagementPlugin.PluginApi.Preview.PreviewFrameContext frame)
            {
                frameEnded = false;
                return Base.BeginFrame(frame);
            }
            internal void EndFrame(ref Exception? failure)
            {
                if (frameEnded)
                {
                    return;
                }

                frameEnded = true;
                Cleanup(() => { BeforeDetachForTests?.Invoke(); Owner.DetachBorrowedInputs(); }, ref failure);
                Cleanup(Base.EndFrame, ref failure);
            }
            internal bool IsolateAfterFailedProof(ref Exception? failure)
            {
                Cleanup(() => Surfaces?.Dispose(), ref failure);
                // 独立して保持できるネイティブ資源だけを隔離する。
                // フレームのコールバック、借用スコープ、グラフィックスのラッパー、表示所有者は引き渡さない。
                try
                {
                    Owner.IsolateNativeResources();
                    PreviewNativeIsolation.Retain(Base.TakeNativeResources(), "display-proof-failed");
                    if (Native.Shadow is { } shadow)
                    {
                        PreviewNativeIsolation.Retain(shadow.TakeNativeResources(), "display-shadow-proof-failed");
                    }

                    return true;
                }
                catch (Exception error) { RecordFailure(error, ref failure); return false; }
            }
            internal static void Cleanup(Action action, ref Exception? failure)
            {
                try
                {
                    action();
                }
                catch (Exception error) { RecordFailure(error, ref failure); }
            }
            private static void RecordFailure(Exception error, ref Exception? failure)
            {
                if (failure is null)
                {
                    failure = error;
                }
                else
                {
                    failure.Data["Preview display cleanup failures"] = failure.Data["Preview display cleanup failures"] is Exception prior
                    ? new AggregateException(prior, error) : error;
                }
            }
            public void Dispose()
            {
                if (thread != Environment.CurrentManagedThreadId)
                {
                    throw new InvalidOperationException("Display resources require their owner thread.");
                }

                if (disposed)
                {
                    return;
                }

                disposed = true;
                var failures = new List<Exception>();
                foreach (var step in new Action[] { Owner.Dispose, Base.Dispose, () => Native.Shadow?.Dispose(), () => Surfaces?.Dispose() })
                {
                    try
                    {
                        step();
                    }
                    catch (Exception e) { failures.Add(e); }
                }

                if (failures.Count != 0)
                {
                    PreviewNativeIsolation.Retain(Base.TakeNativeResources(), "display-resource-cleanup-failed");
                    if (Native.Shadow is { } shadow)
                    {
                        PreviewNativeIsolation.Retain(shadow.TakeNativeResources(), "display-shadow-cleanup-failed");
                    }

                    Surfaces?.Isolate();
                    throw new AggregateException("Display resource set cleanup failed.", failures);
                }
            }
        }
    }
}
