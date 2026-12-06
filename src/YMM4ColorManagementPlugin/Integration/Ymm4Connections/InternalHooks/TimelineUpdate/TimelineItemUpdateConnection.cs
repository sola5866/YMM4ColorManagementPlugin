using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate
{
    internal interface INativeItemUpdateBatch : IDisposable
    {
        INativeRootUpdateScope Begin(object resource);
        void Complete();
        void Fault(Exception cause);
        void BindLoopReturn(IDisposable loop);
    }

    /// <summary>カラーマネジメントされたネイティブルートのアイテムループは、既存のフレーム受け付けを借ります。
    /// この接続はパッチとの対応と CPU コールバックを所有します。</summary>
    internal sealed class TimelineItemUpdateConnection : IDisposable
    {
        private static readonly object connectionGate = new();
        private static readonly Dictionary<long, TimelineItemUpdateConnection> bindings = [];
        private static TimelineItemUpdateConnection? current;
        private static long nextBinding;
        private readonly object gate = new();
        private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.TimelineItems");
        private readonly Func<bool> managed;
        private readonly Action requireCurrent;
        private readonly Action? afterPatch;
        private readonly Func<INativeItemUpdateBatch>? beginBatch;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long binding; private int calls;
        private bool installing, installed, claimed, closing, closeStarted, unpatched;
        private MethodInfo? transpiler, prefix, finalizer;
        private static readonly ThreadLocal<Invocation?> active = new();
        private static readonly Type entryType = typeof(KeyValuePair<,>).MakeGenericType(typeof(IVideoItem),
            typeof(Project).Assembly.GetType("YukkuriMovieMaker.Player.Video.EffectedItemSource", throwOnError: true)!);
        private static readonly PropertyInfo entryKey = entryType.GetProperty("Key")!;
        private static readonly PropertyInfo entryValue = entryType.GetProperty("Value")!;

        internal static (IVideoItem Item, object Native) ReadEntry(object entry)
            => ((IVideoItem)entryKey.GetValue(entry)!, entryValue.GetValue(entry)!);
        internal Task CpuClosure => completion.Task;
        internal TimelineItemUpdateConnection(Func<bool> managed, Action requireCurrent, Action? afterPatch = null, Func<INativeItemUpdateBatch>? beginBatch = null)
        {
            this.managed = managed ?? throw new ArgumentNullException(nameof(managed));
            this.requireCurrent = requireCurrent ?? throw new ArgumentNullException(nameof(requireCurrent));
            this.afterPatch = afterPatch;
            this.beginBatch = beginBatch;
        }
        internal static MethodInfo ResolveTarget()
        {
            var assembly = typeof(Project).Assembly;
            return assembly.GetType("YukkuriMovieMaker.Player.Video.TimelineSource", true)!.GetMethod("Update", BindingFlags.Instance | BindingFlags.Public, null, [typeof(TimeSpan), typeof(YukkuriMovieMaker.Player.Video.TimelineSourceUsage)], null)
                ?? throw new NotSupportedException("Native Timeline Update signature unavailable.");
        }
        internal void Install()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (installing || installed)
                {
                    throw new InvalidOperationException("Timeline item connection already active.");
                }

                installing = true;
            }
            try
            {
                var target = ResolveTarget();
                if (NativeTimelinePatchChecks.HasForeignSourceUpdatePatch(target))
                {
                    throw new NotSupportedException("Foreign Timeline Update patch.");
                }

                lock (connectionGate)
                {
                    if (current is not null)
                    {
                        throw new InvalidOperationException("Another Host owns Timeline item callbacks.");
                    }

                    binding = checked(++nextBinding);
                    bindings.Add(binding, this);
                    current = this;
                    claimed = true;
                }
                transpiler = CreateTranspiler();
                (prefix, finalizer) = CreateCallbacks(binding);
                harmony.Patch(target, prefix: new HarmonyMethod(prefix), transpiler: new HarmonyMethod(transpiler), finalizer: new HarmonyMethod(finalizer));
                afterPatch?.Invoke();
                lock (gate)
                {
                    installed = true;
                    ObjectDisposedException.ThrowIf(closing, this);
                }
            }
            catch { lock (gate) { closing = true; } throw; }
            finally { lock (gate) { installing = false; } StartCloseIfReady(); }
        }
        private static MethodInfo CreateTranspiler()
        {
            TimelineItemUpdateConnection owner;
            lock (connectionGate)
            {
                owner = current ?? throw new InvalidOperationException("Timeline transpiler has no owner.");
            }

            var exact = owner.binding;
            var assembly = AssemblyBuilder.DefineDynamicAssembly(new("TimelineItemsTranspiler_" + exact), AssemblyBuilderAccess.RunAndCollect);
            var type = assembly.DefineDynamicModule("Callbacks").DefineType("Transpiler", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            var callback = typeof(Func<IEnumerable<CodeInstruction>, IEnumerable<CodeInstruction>>);
            var receiver = type.DefineField("Callback", callback, FieldAttributes.Public | FieldAttributes.Static);
            var method = type.DefineMethod("Apply", MethodAttributes.Public | MethodAttributes.Static, typeof(IEnumerable<CodeInstruction>), [typeof(IEnumerable<CodeInstruction>)]);
            method.DefineParameter(1, ParameterAttributes.None, "instructions");
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, receiver);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, callback.GetMethod("Invoke")!);
            il.Emit(OpCodes.Ret);
            var created = type.CreateType()!;
            created.GetField("Callback")!.SetValue(null, new Func<IEnumerable<CodeInstruction>, IEnumerable<CodeInstruction>>(instructions => Transpile(exact, instructions)));
            return created.GetMethod("Apply")!;
        }
        internal static bool IsUpdateCallback(MethodBase target, MethodInfo callback, string kind, string owner)
        {
            var update = ResolveTarget();
            lock (connectionGate)
            {
                return current is not null && target == update && owner == current.harmony.Id &&
                (kind == "Transpiler" && callback == current.transpiler || kind == "Prefix" && callback == current.prefix || kind == "Finalizer" && callback == current.finalizer);
            }
        }
        private static IEnumerable<CodeInstruction> Transpile(long exact, IEnumerable<CodeInstruction> instructions)
        {
            var result = instructions.ToList();
            var original = typeof(Parallel).GetMethods().Single(method => method.Name == nameof(Parallel.ForEach) && method.IsGenericMethodDefinition
                && method.GetParameters() is var args && args.Length == 2 && args[0].ParameterType.IsGenericType && args[0].ParameterType.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                && args[1].ParameterType.IsGenericType && args[1].ParameterType.GetGenericTypeDefinition() == typeof(Action<>));
            var matches = result.Select((instruction, index) => (instruction, index)).Where(pair => pair.instruction.opcode == OpCodes.Call && pair.instruction.operand is MethodInfo method
                && method.IsGenericMethod && method.GetGenericMethodDefinition() == original).ToArray();
            if (matches.Length != 1 || matches[0].index + 1 >= result.Count || result[matches[0].index + 1].opcode != OpCodes.Pop || result[matches[0].index + 1].labels.Count != 0 || result[matches[0].index + 1].blocks.Count != 0)
            {
                throw new NotSupportedException("Exact unused native item loop unavailable.");
            }

            var match = matches[0];
            var item = ((MethodInfo)match.instruction.operand).GetGenericArguments().Single();
            if (item != entryType)
            {
                throw new NotSupportedException("Standard item callback resource signature changed.");
            }

            if (match.instruction.blocks.Count != 0)
            {
                throw new NotSupportedException("Native item call has unsupported exception boundaries.");
            }

            var action = typeof(Action<>).MakeGenericType(item);
            var wrap = new DynamicMethod("TimelineItemsWrap_" + exact, action, [action], typeof(TimelineItemUpdateConnection), true);
            var il = wrap.GetILGenerator();
            il.Emit(OpCodes.Ldc_I8, exact);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, typeof(TimelineItemUpdateConnection).GetMethod(nameof(Wrap), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(item));
            il.Emit(OpCodes.Ret);
            var join = new DynamicMethod("TimelineItemsJoin_" + exact, typeof(void), Type.EmptyTypes, typeof(TimelineItemUpdateConnection), true);
            il = join.GetILGenerator();
            il.Emit(OpCodes.Ldc_I8, exact);
            il.Emit(OpCodes.Call, typeof(TimelineItemUpdateConnection).GetMethod(nameof(Join), BindingFlags.Static | BindingFlags.NonPublic)!);
            il.Emit(OpCodes.Ret);
            var before = new CodeInstruction(OpCodes.Call, wrap);
            before.labels.AddRange(match.instruction.labels);
            match.instruction.labels.Clear();
            // SDK の Parallel.ForEach、戻り値の破棄、分割と合流を維持する。
            result.Insert(match.index, before);
            result.Insert(match.index + 3, new(OpCodes.Call, join));
            return result;
        }
        private static (MethodInfo Prefix, MethodInfo Finalizer) CreateCallbacks(long exact)
        {
            var assembly = AssemblyBuilder.DefineDynamicAssembly(new("TimelineItemsLifetime_" + exact), AssemblyBuilderAccess.RunAndCollect);
            var type = assembly.DefineDynamicModule("Callbacks").DefineType("Lifetime", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            var beginType = typeof(Func<object>);
            var endType = typeof(Func<Exception, object, Exception>);
            var begin = type.DefineField("Begin", beginType, FieldAttributes.Public | FieldAttributes.Static);
            var end = type.DefineField("End", endType, FieldAttributes.Public | FieldAttributes.Static);
            var pre = type.DefineMethod("Prefix", MethodAttributes.Public | MethodAttributes.Static, typeof(void), [typeof(object).MakeByRefType()]);
            pre.DefineParameter(1, ParameterAttributes.None, "__state");
            var il = pre.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldsfld, begin);
            il.Emit(OpCodes.Callvirt, beginType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Stind_Ref);
            il.Emit(OpCodes.Ret);
            var fin = type.DefineMethod("Finalizer", MethodAttributes.Public | MethodAttributes.Static, typeof(Exception), [typeof(Exception), typeof(object)]);
            fin.DefineParameter(1, ParameterAttributes.None, "__exception");
            fin.DefineParameter(2, ParameterAttributes.None, "__state");
            il = fin.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, end);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, endType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Ret);
            var created = type.CreateType()!;
            created.GetField("Begin")!.SetValue(null, new Func<object>(() => BeginInvocation(exact)));
            created.GetField("End")!.SetValue(null, new Func<Exception?, object?, Exception?>((error, state) => FinishInvocation(error, (Invocation?)state)));
            return (created.GetMethod("Prefix")!, created.GetMethod("Finalizer")!);
        }
        private static Invocation BeginInvocation(long exact)
        {
            TimelineItemUpdateConnection owner;
            lock (connectionGate)
            {
                owner = bindings.TryGetValue(exact, out var accepted) ? accepted : throw new ObjectDisposedException(nameof(TimelineItemUpdateConnection));
            }

            lock (owner.gate)
            {
                ObjectDisposedException.ThrowIf(owner.closing, owner);
                owner.calls++;
            }
            var state = new Invocation(owner, active.Value);
            active.Value = state;
            return state;
        }
        private static Exception? FinishInvocation(Exception? cause, Invocation? state)
        {
            if (state is null)
            {
                return cause;
            }

            var failures = new List<Exception>();
            if (cause is not null)
            {
                failures.Add(cause);
            }

            try
            {
                state.Loop?.Dispose(cause);
            }
            catch (Exception cleanup) { failures.Add(cleanup); }
            if (!ReferenceEquals(active.Value, state))
            {
                failures.Add(new InvalidOperationException("Native item update lifetime changed."));
            }

            active.Value = state.Previous;
            lock (state.Owner.gate)
            {
                state.Owner.calls--;
                state.Owner.CompleteIfDrained();
            }
            return failures.Count switch
            {
                0 => null,
                1 => failures[0],
                _ => new AggregateException("Native parallel loop return failed.", failures)
            };
        }
        private sealed class Invocation(TimelineItemUpdateConnection owner, Invocation? previous)
        {
            internal TimelineItemUpdateConnection Owner => owner; internal Invocation? Previous => previous;
            internal readonly int Thread = Environment.CurrentManagedThreadId;
            internal Loop? Loop; internal bool Prepared;
            internal void Check(bool authority)
            {
                if (Thread != Environment.CurrentManagedThreadId || !ReferenceEquals(active.Value, this))
                {
                    throw new InvalidOperationException("Native loop admission or join changed thread.");
                }

                if (authority)
                {
                    Open();
                    owner.requireCurrent();
                }
                Open();
            }
            internal void Open()
            {
                lock (owner.gate)
                {
                    ObjectDisposedException.ThrowIf(owner.closing, owner);
                }
            }
        }
        private static Invocation RequireInvocation(long exact)
        {
            var state = active.Value;
            if (state is null || state.Owner.binding != exact)
            {
                throw new ObjectDisposedException(nameof(TimelineItemUpdateConnection));
            }

            return state;
        }
        private static Action<T> Wrap<T>(long exact, Action<T> update)
        {
            var state = RequireInvocation(exact);
            state.Check(false);
            if (state.Prepared)
            {
                throw new InvalidOperationException("Native item loop prepared twice.");
            }

            state.Prepared = true;
            var managed = state.Owner.managed();
            state.Check(managed);
            if (!managed)
            {
                return update;
            }

            var batch = state.Owner.beginBatch?.Invoke();
            var loop = new Loop(state, batch);
            state.Loop = loop;
            try
            {
                batch?.BindLoopReturn(loop);
                state.Check(true);
            }
            catch (Exception primary) { try { loop.Dispose(primary); } catch (Exception cleanup) { throw new AggregateException(primary, cleanup); } throw; }
            return resource => loop.Update(resource!, () => update(resource));
        }
        private static void Join(long exact)
        {
            var state = RequireInvocation(exact);
            if (state.Loop is { } loop)
            {
                loop.Complete();
            }
            else
            {
                state.Check(false);
            }
        }
        private sealed class Loop(Invocation state, INativeItemUpdateBatch? batch) : IDisposable
        {
            private bool completed, closed; private int faulted;
            internal void Update(object resource, Action update)
            {
                // ルートの権限は受け付け時と合流時に確認する。
                // 各ワーカーは自分のアイテム許可を受け取り、発行先のコールバックスレッドを照合する。
                state.Open();
                var failures = new List<Exception>();
                INativeRootUpdateScope? item = null;
                try
                {
                    item = batch?.Begin(resource);
                    state.Open();
                    update();
                    item?.Complete();
                }
                catch (Exception cause)
                {
                    failures.Add(cause);
                    try
                    {
                        item?.Fault(cause);
                    }
                    catch (Exception cleanup) { failures.Add(cleanup); }
                    try
                    {
                        Fault(cause);
                    }
                    catch (Exception cleanup) { failures.Add(cleanup); }
                }
                try
                {
                    item?.Dispose();
                }
                catch (Exception cleanup) { failures.Add(cleanup); try { Fault(cleanup); } catch (Exception fault) { failures.Add(fault); } }
                if (failures.Count != 0)
                {
                    throw new AggregateException("Native item callback failed.", failures);
                }
            }
            private void Fault(Exception cause)
            {
                if (Interlocked.Exchange(ref faulted, 1) == 0)
                {
                    batch?.Fault(cause);
                }
            }
            internal void Complete()
            {
                var failures = new List<Exception>();
                try
                {
                    state.Check(true);
                    batch?.Complete();
                    completed = true;
                }
                catch (Exception cause) { failures.Add(cause); try { Fault(cause); } catch (Exception cleanup) { failures.Add(cleanup); } }
                try
                {
                    Dispose();
                }
                catch (Exception cleanup) { failures.Add(cleanup); }
                if (failures.Count != 0)
                {
                    throw new AggregateException("Native item join and batch return failed.", failures);
                }
            }
            public void Dispose() => Dispose(null);
            internal void Dispose(Exception? cause)
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                var failures = new List<Exception>();
                if (!completed)
                {
                    try
                    {
                        Fault(cause ?? new InvalidOperationException("Native item loop did not complete."));
                    }
                    catch (Exception error) { failures.Add(error); }
                }

                try
                {
                    batch?.Dispose();
                }
                catch (Exception error) { failures.Add(error); }
                if (failures.Count != 0)
                {
                    throw new AggregateException("Native item batch return failed.", failures);
                }
            }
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
            catch (Exception failure) { completion.TrySetException(failure); }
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
