using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using HarmonyLib;
using YukkuriMovieMaker.Project;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate
{
    /// <summary>中核から合成の再処理を求める接続です。プレーヤーの既存フラグへ書き込み、ネイティブ Update を要求します。
    /// Draw フックと GPU 資源は別の所有者が管理します。</summary>
    internal sealed class TimelineReprocessConnection : IDisposable
    {
        private static readonly object nativeGate = new();
        private static readonly Dictionary<long, TimelineReprocessConnection> bindings = [];
        private static TimelineReprocessConnection? active; private static long nextBinding;
        private readonly object gate = new();
        private readonly HashSet<object> players = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<object> requestedSources = new(ReferenceEqualityComparer.Instance);
        private bool refreshAll;
        private readonly ConditionalWeakTable<object, object> disposed = new();
        private readonly Action<Action> schedule;
        private readonly Action<int>? afterPatch;
        private readonly Action<object>? playerClosing;
        private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.TimelineReprocess");
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Exception> failures = [];
        private bool installing, installed, claimed, closing, closeStarted, unpatched, queued; private long binding; private int callbacks, writers;
        internal Action<object>? BeforeWriteForTests
        {
            get; set;
        }
        internal Task CpuClosure => completion.Task;
        internal int PlayerCount
        {
            get
            {
                lock (gate)
                {
                    return players.Count;
                }
            }
        }
        internal TimelineReprocessConnection(Action<Action>? schedule = null, Action<int>? afterPatch = null, Action<object>? playerClosing = null)
        {
            this.schedule = schedule ?? (work => { _ = Task.Run(work); });
            this.afterPatch = afterPatch;
            this.playerClosing = playerClosing;
        }
        private static readonly Type nativeType = typeof(Project).Assembly.GetType("YukkuriMovieMaker.Player.TimelineVideoPlayer", true)!;
        private static readonly FieldInfo changed = Field("isTimelineChanged", typeof(bool)), disposeStarted = Field("disposeStarted", typeof(int));
        private static readonly FieldInfo timelineSource = Field("timelineVideo", TimelineRootUpdateConnection.ResolveTargets().Update.DeclaringType!);
        private static readonly FieldInfo audioDisposed = ResolveAudioDisposed();
        private static FieldInfo ResolveAudioDisposed()
        {
            var parent = nativeType.BaseType;
            var field = parent?.GetField("disposedValue", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            return parent?.FullName == "YukkuriMovieMaker.Player.TimelineAudioPlayer" && field is { IsPrivate: true, IsStatic: false } && field.FieldType == typeof(bool) ? field : throw new NotSupportedException("Native player terminal marker differs.");
        }
        private static bool IsEnding(object player) => (int)disposeStarted.GetValue(player)! != 0 || (bool)audioDisposed.GetValue(player)!;
        private static FieldInfo Field(string name, Type type)
        {
            var field = nativeType.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            return field is { IsPrivate: true } && field.FieldType == type && !field.IsStatic ? field : throw new NotSupportedException("Native player field differs: " + name);
        }
        internal static (MethodInfo Begin, MethodInfo Dispose) ResolveTargets()
        {
            var begin = nativeType.GetMethod("BeginVideoTask", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
            var end = nativeType.GetMethod("Dispose", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, [typeof(bool)], null);
            if (begin is not { IsPublic: true, IsStatic: false } || begin.ReturnType != typeof(void) || end is not { IsFamily: true, IsStatic: false } || end.ReturnType != typeof(void))
            {
                throw new NotSupportedException("Native reprocess lifecycle signatures differ.");
            }

            return (begin, end);
        }
        internal void Install()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (installing || installed)
                {
                    throw new InvalidOperationException("Reprocess connection already active.");
                }

                installing = true;
            }
            try
            {
                var targets = ResolveTargets();
                lock (nativeGate)
                {
                    if (active is not null)
                    {
                        throw new NotSupportedException("Foreign native reprocess owner.");
                    }

                    foreach (var target in new[] { targets.Begin, targets.Dispose })
                    {
                        var info = Harmony.GetPatchInfo(target);
                        if (info is null)
                        {
                            continue;
                        }

                        foreach (var (list, kind) in new[] { (info.Prefixes, "Prefix"), (info.Postfixes, "Postfix"), (info.Finalizers, "Finalizer"), (info.Transpilers, "Transpiler") })
                        {
                            foreach (var patch in list)
                            {
                                if (!NativeTimelinePatchChecks.IsIndependentObserver(patch.PatchMethod, kind) && !(target == targets.Begin && kind == "Transpiler" && NativeTimelinePatchChecks.IsIndependentTaskTranspiler(patch.PatchMethod)))
                                {
                                    throw new NotSupportedException("Foreign native reprocess owner.");
                                }
                            }
                        }
                    }
                    binding = checked(++nextBinding);
                    active = this;
                    bindings.Add(binding, this);
                    claimed = true;
                }
                // 開始のコールバックを受け付ける前に、終了を観測するための状態を記録する。
                var endPrefix = CreatePrefix(true);
                harmony.Patch(targets.Dispose, prefix: new HarmonyMethod(endPrefix));
                afterPatch?.Invoke(1);
                var beginPrefix = CreatePrefix(false);
                harmony.Patch(targets.Begin, prefix: new HarmonyMethod(beginPrefix));
                afterPatch?.Invoke(2);
                lock (gate)
                {
                    installed = true;
                    ObjectDisposedException.ThrowIf(closing, this);
                }
            }
            catch (Exception error) { Fail(error); throw; }
            finally { lock (gate) { installing = false; } StartClose(); }
        }
        private MethodInfo CreatePrefix(bool ending)
        {
            var exact = binding;
            var callbackType = ending ? typeof(Action<object, bool>) : typeof(Action<object>);
            var assembly = AssemblyBuilder.DefineDynamicAssembly(new("NativeReprocess" + (ending ? "End_" : "Begin_") + exact), AssemblyBuilderAccess.RunAndCollect);
            var type = assembly.DefineDynamicModule("Callbacks").DefineType("Callbacks", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Abstract);
            var receiver = type.DefineField("Receiver", callbackType, FieldAttributes.Public | FieldAttributes.Static);
            var method = type.DefineMethod("Prefix", MethodAttributes.Public | MethodAttributes.Static, typeof(void),
                ending ? [typeof(object), typeof(bool)] : [typeof(object)]);
            method.DefineParameter(1, ParameterAttributes.None, "__instance");
            if (ending)
            {
                method.DefineParameter(2, ParameterAttributes.None, "__0");
            }
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, receiver);
            il.Emit(OpCodes.Ldarg_0);
            if (ending)
            {
                il.Emit(OpCodes.Ldarg_1);
            }
            il.Emit(OpCodes.Callvirt, callbackType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Ret);
            var created = type.CreateType()!;
            created.GetField("Receiver")!.SetValue(null, ending
                ? new Action<object, bool>((player, disposing) => Observe(exact, player, true, disposing))
                : new Action<object>(player => Observe(exact, player, false, false)));
            return created.GetMethod("Prefix")!;
        }
        private static void Observe(long exact, object player, bool ending, bool disposing)
        {
            TimelineReprocessConnection? owner;
            lock (nativeGate)
            {
                bindings.TryGetValue(exact, out owner);
            }

            if (owner is null)
            {
                return;
            }

            bool notify = false;
            lock (owner.gate)
            {
                if (owner.closing)
                {
                    return;
                }

                owner.callbacks++;
                try
                {
                    if (!nativeType.IsInstanceOfType(player))
                    {
                        throw new InvalidOperationException("Reprocess callback received another native type.");
                    }

                    if (ending)
                    {
                        notify = disposing && !owner.disposed.TryGetValue(player, out _);
                        owner.disposed.GetValue(player, _ => new());
                        owner.players.Remove(player);
                    }
                    else if (!owner.disposed.TryGetValue(player, out _) && !IsEnding(player))
                    {
                        owner.players.Add(player);
                    }
                }
                catch (Exception error) { owner.Fail(error); }
            }
            try
            {
                // 外部の解放処理の完了まで終了を待つ。通知先から再入できるようにロックは外す。
                if (notify)
                {
                    owner.playerClosing?.Invoke(player);
                }
            }
            finally
            {
                lock (owner.gate)
                {
                    owner.callbacks--;
                    owner.CompleteIfDrained();
                }
                owner.StartClose();
            }
        }
        // 複数の再処理要求をまとめる。返した件数は起動要求を受け付けたことだけを示す。
        // 描画結果やソース更新の確定は、それぞれの経路で確認する。
        internal int Request() => QueueUpdate(null);
        internal bool RequestSource(object source) => QueueUpdate(source) != 0;
        private int QueueUpdate(object? source)
        {
            int count;
            lock (gate)
            {
                if (closing || !installed || players.Count == 0)
                {
                    return 0;
                }

                count = source is null ? players.Count : players.Count(player => ReferenceEquals(timelineSource.GetValue(player), source));
                if (count == 0)
                {
                    return 0;
                }

                if (source is null)
                {
                    refreshAll = true;
                }
                else
                {
                    requestedSources.Add(source);
                }

                if (queued)
                {
                    return count;
                }

                queued = true;
            }
            try
            {
                schedule(Wake);
            }
            catch (Exception error) { Fail(error); StartClose(); return 0; }
            lock (gate)
            {
                return closing ? 0 : count;
            }
        }
        private void Wake()
        {
            lock (gate)
            {
                if (closing || !queued)
                {
                    return;
                }

                queued = false;
                writers++;
                try
                {
                    var targets = refreshAll ? players.ToArray() : players.Where(player =>
                        timelineSource.GetValue(player) is { } source && requestedSources.Contains(source)).ToArray();
                    refreshAll = false;
                    requestedSources.Clear();
                    foreach (var player in targets)
                    {
                        if (closing)
                        {
                            break;
                        }

                        if (!players.Contains(player) || disposed.TryGetValue(player, out _) || IsEnding(player))
                        {
                            continue;
                        }

                        BeforeWriteForTests?.Invoke(player);
                        if (closing || !players.Contains(player) || disposed.TryGetValue(player, out _) || IsEnding(player))
                        {
                            continue;
                        }

                        changed.SetValue(player, true);
                    }
                }
                catch (Exception error) { Fail(error); }
                finally { writers--; CompleteIfDrained(); }
            }
            StartClose();
        }
        private void Fail(Exception error)
        {
            lock (gate)
            {
                failures.Add(error);
                closing = true;
                queued = false;
                requestedSources.Clear();
                completion.TrySetException(new AggregateException("Native reprocess callback/scheduling failed.", failures));
            }
            // 判明した障害は先に報告する。
            // 正常に終了したと確認するまで、不変の接続がこの所有者と追跡中のネイティブ参照を強参照で保持する。
        }
        internal Task Close()
        {
            lock (gate)
            {
                closing = true;
                queued = false;
                requestedSources.Clear();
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
            catch (Exception error) { Fail(error); }
        }
        private void CompleteIfDrained()
        {
            if (!closing || !unpatched || callbacks != 0 || writers != 0 || failures.Count != 0)
            {
                return;
            }

            players.Clear();
            lock (nativeGate)
            {
                bindings.Remove(binding);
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
