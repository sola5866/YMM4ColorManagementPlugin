using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Rendering;
using System.Runtime.ExceptionServices;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Presentation
{
    // 一つのインスタンスが、確定した一世代の描画先の資源を管理する。
    // 描画工程ごとの型付き資源は再利用できるが、入力の切り離しと後片付けはこの所有者が登録する。
    // ConditionalWeakTable の到達可能性に資源の寿命を委ねず、終了時に明示的に処理する。
    internal sealed class WindowsDisplayTargetResourceOwner(string? diagnosticIdentity = null) : IDisposable
    {
        internal static string DiagnosticKey(object owner) => owner is WindowsDisplayTargetResourceOwner target && target.diagnosticIdentity is { } key
            ? key : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(owner).ToString("X8");
        private readonly string? diagnosticIdentity = diagnosticIdentity;
        private readonly object gate = new();
        private readonly List<StageCleanup> stages = [];
        private readonly HashSet<string> registeredStages = new(StringComparer.Ordinal);
        private bool disposed;

        internal void RegisterStage(string identity, Action detachBorrowedInput, Action cleanup,
            Func<SharpGen.Runtime.ComObject[]>? takeNativeResources = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(identity);
            ArgumentNullException.ThrowIfNull(detachBorrowedInput);
            ArgumentNullException.ThrowIfNull(cleanup);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (registeredStages.Add(identity))
                {
                    stages.Add(new StageCleanup(detachBorrowedInput, cleanup, takeNativeResources));
                }
            }
        }

        internal void DetachBorrowedInputs()
        {
            StageCleanup[] snapshot;
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                snapshot = stages.ToArray();
            }
            RunReverse(snapshot, static stage => stage.DetachBorrowedInput(), "Target frame detach failed.");
        }

        public void Dispose()
        {
            StageCleanup[] snapshot;
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                snapshot = stages.ToArray();
                stages.Clear();
                registeredStages.Clear();
            }
            RunReverse(snapshot, static stage => stage.Cleanup(), "Target generation cleanup failed.");
        }

        internal void IsolateNativeResources()
        {
            StageCleanup[] snapshot;
            lock (gate)
            {
                if (disposed)
                {
                    if (stages.Count != 0)
                    {
                        throw new InvalidOperationException("Native isolation has not completed.");
                    }

                    return;
                }
                // 資源抽出の方法を登録していない外部の工程は、安全に隔離できたとは扱わない。
                if (stages.Any(static stage => stage.TakeNativeResources is null))
                {
                    throw new InvalidOperationException("Target stage cannot isolate native resources.");
                }

                disposed = true;
                snapshot = stages.ToArray();
            }
            List<Exception>? failures = null;
            for (var index = snapshot.Length - 1; index >= 0; index--)
            {
                try
                {
                    PreviewNativeIsolation.Retain(snapshot[index].TakeNativeResources!(), "target-gpu-completion-unconfirmed");
                    lock (gate)
                    {
                        stages.Remove(snapshot[index]);
                    }
                }
                catch (Exception ex) { (failures ??= []).Add(ex); }
            }
            if (failures is not null)
            {
                throw new AggregateException("Target native isolation failed.", failures);
            }

            lock (gate)
            {
                registeredStages.Clear();
            }
        }

        private static void RunReverse(StageCleanup[] stages, Action<StageCleanup> action, string aggregateMessage)
        {
            List<Exception>? failures = null;
            for (var index = stages.Length - 1; index >= 0; index--)
            {
                try
                {
                    action(stages[index]);
                }
                catch (Exception ex) { (failures ??= []).Add(ex); }
            }
            if (failures?.Count == 1)
            {
                ExceptionDispatchInfo.Capture(failures[0]).Throw();
            }

            if (failures?.Count > 1)
            {
                throw new AggregateException(aggregateMessage, failures);
            }
        }

        private sealed record StageCleanup(Action DetachBorrowedInput, Action Cleanup,
            Func<SharpGen.Runtime.ComObject[]>? TakeNativeResources);
    }
}
