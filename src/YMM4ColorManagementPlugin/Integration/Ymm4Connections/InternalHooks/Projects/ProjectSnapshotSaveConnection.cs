using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using YMM4ColorManagementPlugin.Integration.Projects;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.Projects
{
    /// <summary>ネイティブ保存フックと、その同期 CPU コールバックを所有します。
    /// 借りたアダプターは、設定と色定義の所有をパイプラインに委ねます。</summary>
    internal sealed class ProjectSnapshotSaveConnection : IDisposable
    {
        private static readonly object connectionGate = new();
        private static ProjectSnapshotSaveConnection? current;
        private static readonly Dictionary<long, ProjectSnapshotSaveConnection> bindings = [];
        private static long nextBinding;
        private long binding;
        private readonly object gate = new();
        private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.ProjectSave");
        private readonly Func<Dictionary<string, SerializableToolState>, Scenes, Scenes> save;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool installing, installed, claimed, closing, closeStarted, unpatched;
        private int calls;
        internal Task CpuClosure => completion.Task;
        internal ProjectSnapshotSaveConnection(Ymm4ProjectAdapter adapter) => save = adapter.SaveSnapshot;
        internal ProjectSnapshotSaveConnection(Action<Dictionary<string, SerializableToolState>, Scenes> save)
        {
            ArgumentNullException.ThrowIfNull(save);
            this.save = (states, scenes) => { save(states, scenes); return scenes; };
        }
        internal static ConstructorInfo ResolveTarget() => typeof(Project).GetConstructor(
            [typeof(int), typeof(Scenes), typeof(string), typeof(string), typeof(Dictionary<string, SerializableToolState>)])
            ?? throw new NotSupportedException("Native Project snapshot constructor unavailable.");
        internal void Install()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (installed || installing)
                {
                    throw new InvalidOperationException("Project save hook already connected.");
                }

                installing = true;
            }
            try
            {
                var target = ResolveTarget();
                lock (connectionGate)
                {
                    if (current is not null)
                    {
                        throw new InvalidOperationException("Another Host owns the native Project save connection.");
                    }

                    if (Harmony.GetPatchInfo(target)?.Owners.Count > 0)
                    {
                        throw new NotSupportedException("A foreign patch owns the native Project save boundary.");
                    }

                    binding = checked(++nextBinding);
                    bindings.Add(binding, this);
                    current = this;
                    claimed = true;
                }
                harmony.Patch(target, prefix: new HarmonyMethod(typeof(ProjectSnapshotSaveConnection), nameof(CreatePrefix)));
                lock (gate)
                {
                    installed = true;
                    if (closing)
                    {
                        throw new ObjectDisposedException(nameof(ProjectSnapshotSaveConnection));
                    }
                }
            }
            catch { lock (gate) { closing = true; } throw; }
            finally { lock (gate) { installing = false; } StartCloseIfReady(); }
        }
        // Harmony の静的ファクトリーは導入ごとに prefix を生成する。
        // フックを外した後も、実行中のネイティブ呼び出しは同じ接続先を保持する。
        private static MethodInfo CreatePrefix(MethodBase originalMethod)
        {
            long exact;
            lock (connectionGate)
            {
                exact = current?.binding ?? throw new InvalidOperationException("Native save factory has no owner.");
            }

            var method = new DynamicMethod("ProjectSave_" + exact, typeof(void), [typeof(Dictionary<string, SerializableToolState>), typeof(Scenes).MakeByRefType()], typeof(ProjectSnapshotSaveConnection), true);
            method.DefineParameter(1, ParameterAttributes.None, "toolStates");
            method.DefineParameter(2, ParameterAttributes.None, "scenes");
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldc_I8, exact);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, typeof(ProjectSnapshotSaveConnection).GetMethod(nameof(BeforeSnapshot), BindingFlags.Static | BindingFlags.NonPublic)!);
            il.Emit(OpCodes.Ret);
            return method;
        }
        private static void BeforeSnapshot(long binding, Dictionary<string, SerializableToolState> toolStates, ref Scenes scenes)
        {
            ProjectSnapshotSaveConnection owner;
            lock (connectionGate)
            {
                owner = bindings.TryGetValue(binding, out var accepted) ? accepted : throw new ObjectDisposedException(nameof(ProjectSnapshotSaveConnection));
            }

            lock (owner.gate)
            {
                ObjectDisposedException.ThrowIf(owner.closing, owner);
                owner.calls++;
            }
            try
            {
                scenes = owner.save(toolStates, scenes);
            }
            finally { lock (owner.gate) { owner.calls--; owner.CompleteIfDrained(); } }
        }
        internal Task Close()
        {
            lock (gate)
            {
                closing = true;
            }

            StartCloseIfReady();
            return CpuClosure;
        }
        private void StartCloseIfReady()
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
            catch (Exception failure)
            {
                // パッチの解除を確認できない場合、登録済みの接続がコールバックとアダプターを強参照で保持する。
                // この接続が残っている間は別の所有者の初期化を拒否する。
                completion.TrySetException(failure);
            }
        }
        private void CompleteIfDrained()
        {
            if (!closing || !unpatched || calls != 0)
            {
                return;
            }

            lock (connectionGate)
            {
                bindings.Remove(binding);
                if (ReferenceEquals(current, this))
                {
                    current = null;
                }
            }
            completion.TrySetResult();
        }
        public void Dispose() => Close();
    }
}
