using System.Reflection;
using System.IO;
using System.Security.Cryptography;
using HarmonyLib;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Project;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.SourceUpdates
{
    /// <summary>標準の FrameBuffer と Effect ソースの完了済み出力を観測します。
    /// 入力のコマンドリストはタイムラインが所有し、保持した Canonical のコピーはコールバックが所有します。</summary>
    internal sealed class FrameBufferInputConnection(Action<object> completed) : IDisposable
    {
        private static readonly object nativeGate = new();
        private static FrameBufferInputConnection? active;
        private static readonly Type nativeType = typeof(Project).Assembly.GetType("YukkuriMovieMaker.Player.Video.Items.FrameBufferSource", true)!;
        private static readonly MethodInfo target = nativeType.GetMethod("Update", [typeof(TimelineItemSourceDescription)])!;
        private static readonly PropertyInfo outputs = nativeType.GetProperty("Outputs")!;
        private readonly object gate = new();
        private readonly Action<object> onCompleted = completed;
        internal Action? BeforePatchForTests;
        private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.FrameBufferInput");
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool claimed, closing, unpatched, installing, closeStarted; private int calls;
        internal Task CpuClosure => completion.Task;
        internal static ISourceOutput ObserveOutput(object native)
        {
            if (!nativeType.IsInstanceOfType(native))
            {
                throw new InvalidOperationException("FrameBuffer source identity differs.");
            }

            return ((IReadOnlyList<ISourceOutput>)outputs.GetValue(native)!).Single();
        }
        internal void Install()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (claimed || installing)
                {
                    throw new InvalidOperationException("FrameBuffer observer already installed.");
                }

                installing = true;
            }
            try
            {
                if (target.ReturnType != typeof(void) || target.IsStatic || target.DeclaringType != nativeType)
                {
                    throw new NotSupportedException("FrameBuffer source Update identity unavailable.");
                }

                lock (nativeGate)
                {
                    if (active is not null || Harmony.GetPatchInfo(target)?.Owners.Count > 0)
                    {
                        throw new NotSupportedException("Foreign FrameBuffer source patch.");
                    }

                    active = this;
                    claimed = true;
                }
                BeforePatchForTests?.Invoke();
                harmony.Patch(target, prefix: new HarmonyMethod(typeof(FrameBufferInputConnection), nameof(Prefix)), finalizer: new HarmonyMethod(typeof(FrameBufferInputConnection), nameof(Finalizer)));
            }
            catch { Close(); throw; }
            finally { lock (gate) { installing = false; } StartClose(); }
        }
        private static void Prefix(object __instance, out Invocation __state)
        {
            FrameBufferInputConnection owner;
            lock (nativeGate)
            {
                owner = active ?? throw new InvalidOperationException("FrameBuffer observer absent.");
            }

            lock (owner.gate)
            {
                ObjectDisposedException.ThrowIf(owner.closing, owner);
                owner.calls++;
            }
            __state = new(owner, __instance);
        }
        private static Exception? Finalizer(Invocation? __state, Exception? __exception) => __state?.Finish(__exception) ?? __exception;
        private sealed class Invocation(FrameBufferInputConnection owner, object native)
        {
            private bool ended;
            internal Exception? Finish(Exception? error)
            {
                if (ended)
                {
                    return error;
                }

                ended = true;
                try
                {
                    if (error is null)
                    {
                        owner.onCompleted(native);
                    }
                }
                catch (Exception failure) { error = error is null ? failure : new AggregateException(error, failure); }
                finally { lock (owner.gate) { owner.calls--; owner.CompleteIfDrained(); } }
                return error;
            }
        }
        internal Task Close()
        {
            lock (gate)
            {
                closing = true;
            }

            StartClose();
            return CpuClosure;
        }
        private void StartClose()
        {
            lock (gate)
            {
                if (!closing || installing || closeStarted)
                {
                    return;
                }

                closeStarted = true;
            }
            try
            {
                if (claimed)
                {
                    harmony.UnpatchAll(harmony.Id);
                }

                lock (gate)
                {
                    unpatched = true;
                    CompleteIfDrained();
                }
            }
            catch (Exception error) { completion.TrySetException(error); }
        }
        private void CompleteIfDrained()
        {
            if (!closing || !unpatched || calls != 0 || completion.Task.IsCompleted)
            {
                return;
            }

            lock (nativeGate)
            {
                if (ReferenceEquals(active, this))
                {
                    active = null;
                }
            }

            completion.TrySetResult();
        }
        public void Dispose() => Close();
    }
}
