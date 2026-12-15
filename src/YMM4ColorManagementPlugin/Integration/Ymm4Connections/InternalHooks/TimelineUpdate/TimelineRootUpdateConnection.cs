using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineReads;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Commons;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate
{
    // default は標準更新。所属を失った旧プレビューだけはネイティブ Update 本体を呼ばない。
    internal readonly record struct NativeRootUpdate(INativeRootUpdateScope? Scope, bool SkipPreview = false);

    internal interface INativeRootUpdateScope : IDisposable
    {
        void Complete();
        void Fault(Exception cause);
    }

    /// <summary>親の描画が保持中の子に対する、再試行可能な破棄拒否です。</summary>
    internal sealed class NativeRootDisposalDeferredException()
        : InvalidOperationException("The composite child cannot close before its exact parent drawing retires.")
    {
    }

    /// <summary>ネイティブのコールバック受付を所有します。
    /// 借りたスコープは、ネイティブの Update が終わるまで既存のパイプライントークンと描画資源を保持します。</summary>
    internal sealed class TimelineRootUpdateConnection : IDisposable
    {
        private static readonly object connectionGate = new();
        private static readonly Dictionary<long, TimelineRootUpdateConnection> bindings = [];
        private static TimelineRootUpdateConnection? current; private static long nextBinding;
        private readonly object gate = new();
        private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.TimelineRoot");
        private readonly Func<object, TimeSpan, TimelineSourceUsage, NativeRootUpdate> begin;
        private readonly Action<object> closeSource;
        private readonly Action<int>? afterPatch;
        private readonly Action<object>? created;
        internal Action<object>? SourceClosing { get; init; }
        private readonly Action<object, Exception?>? disposed;
        private readonly List<Exception> failures = [];
        private readonly List<Invocation> failedScopes = [];
        private readonly Dictionary<object, Exception> protectedDisposals = new(ReferenceEqualityComparer.Instance);
        private readonly ConditionalWeakTable<object, object> managedRoots = new();
        private static readonly object failureRetentionGate = new();
        private static readonly HashSet<TimelineRootUpdateConnection> protectedOwners = [];
        private readonly TaskCompletionSource updateDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int updateCalls; private bool stoppingUpdates, closeRequested;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long binding; private int calls; private bool installing, installed, claimed, closing, closeStarted, unpatched;
        private MethodInfo? prefix, finalizer, disposePrefix, disposeFinalizer;
        internal Task CpuClosure => completion.Task;
        internal Task StopUpdates()
        {
            lock (gate)
            {
                stoppingUpdates = true;
                if (updateCalls == 0)
                {
                    updateDrain.TrySetResult();
                }

                return updateDrain.Task;
            }
        }
        internal void ProtectNativeDisposal(object native, Exception cause)
        {
            lock (gate)
            {
                if (protectedDisposals.TryAdd(native, cause))
                {
                    failures.Add(cause);
                }

                lock (failureRetentionGate)
                {
                    protectedOwners.Add(this);
                }
            }
        }
        internal bool IsNativeDisposalProtected(object native)
        {
            lock (gate)
            {
                return protectedDisposals.ContainsKey(native);
            }
        }
        internal TimelineRootUpdateConnection(Func<object, TimeSpan, TimelineSourceUsage, NativeRootUpdate> begin, Action<object> closeSource, Action<int>? afterPatch = null, Action<object>? created = null, Action<object, Exception?>? disposed = null)
        {
            this.begin = begin ?? throw new ArgumentNullException(nameof(begin));
            this.closeSource = closeSource ?? throw new ArgumentNullException(nameof(closeSource));
            this.afterPatch = afterPatch;
            this.created = created;
            this.disposed = disposed;
        }
        internal static ConstructorInfo ResolveConstructor()
        {
            var type = ResolveTargets().Update.DeclaringType!;
            var ctor = type.GetConstructors(BindingFlags.Instance | BindingFlags.Public).SingleOrDefault();
            if (ctor is null || ctor.GetParameters() is not { Length: 3 } p || p[0].ParameterType != typeof(IGraphicsDevicesAndContext) || p[1].ParameterType != typeof(Scene) || p[2].ParameterType.FullName != "YukkuriMovieMaker.Player.Video.IItemPicker")
            {
                throw new NotSupportedException("Native root constructor signature changed.");
            }

            return ctor;
        }
        internal static (MethodInfo Update, MethodInfo Dispose) ResolveTargets()
        {
            var assembly = typeof(Project).Assembly;
            var type = assembly.GetType("YukkuriMovieMaker.Player.Video.TimelineSource", true)!;
            var update = type.GetMethod("Update", BindingFlags.Public | BindingFlags.Instance, null, [typeof(TimeSpan), typeof(TimelineSourceUsage)], null);
            var dispose = type.GetMethod("Dispose", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, [typeof(bool)], null);
            if (update is null || dispose is null || update.ReturnType != typeof(void) || dispose.ReturnType != typeof(void))
            {
                throw new NotSupportedException("Native root boundary signature changed.");
            }

            return (update, dispose);
        }
        internal void Install()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (installing || installed)
                {
                    throw new InvalidOperationException("Root connection already active.");
                }

                installing = true;
            }
            try
            {
                var targets = ResolveTargets();
                var constructor = created is null ? null : ResolveConstructor();
                if (NativeTimelinePatchChecks.HasForeignSourceUpdatePatch(targets.Update))
                {
                    throw new NotSupportedException("Foreign native root Update patch.");
                }

                lock (connectionGate)
                {
                    if (current is not null)
                    {
                        throw new InvalidOperationException("Another Host owns native root callbacks.");
                    }

                    if (HasForeignDisposePatch(targets.Dispose) || constructor is not null && Harmony.GetPatchInfo(constructor)?.Owners.Count > 0)
                    {
                        throw new NotSupportedException("Foreign native root patch.");
                    }

                    binding = checked(++nextBinding);
                    bindings.Add(binding, this);
                    current = this;
                    claimed = true;
                }
                (prefix, finalizer, disposePrefix, disposeFinalizer) = CreateCallbacks(binding);
                harmony.Patch(targets.Update, prefix: new HarmonyMethod(prefix), finalizer: new HarmonyMethod(finalizer));
                afterPatch?.Invoke(1);
                harmony.Patch(targets.Dispose, prefix: new HarmonyMethod(disposePrefix), finalizer: new HarmonyMethod(disposeFinalizer));
                afterPatch?.Invoke(2);
                if (constructor is not null)
                {
                    harmony.Patch(constructor, postfix: new HarmonyMethod(typeof(TimelineRootUpdateConnection), nameof(CreateBirthPostfix)));
                    afterPatch?.Invoke(3);
                }
                lock (gate)
                {
                    installed = true;
                    ObjectDisposedException.ThrowIf(closing, this);
                }
            }
            catch { lock (gate) { closing = true; closeRequested = true; } throw; }
            finally { lock (gate) { installing = false; } StartCloseIfReady(); }
        }

        internal static bool IsUpdateCallback(MethodBase target, MethodInfo callback, string kind, string owner)
        {
            var update = ResolveTargets().Update;
            lock (connectionGate)
            {
                return current is not null && owner == current.harmony.Id && target == update &&
                (kind == "Prefix" && callback == current.prefix || kind == "Finalizer" && callback == current.finalizer);
            }
        }
        private static bool HasForeignDisposePatch(MethodInfo target)
        {
            var info = Harmony.GetPatchInfo(target);
            if (info is null)
            {
                return false;
            }

            foreach (var (patches, kind) in new[] { (info.Prefixes, "Prefix"), (info.Postfixes, "Postfix"), (info.Transpilers, "Transpiler"), (info.Finalizers, "Finalizer") })
            {
                if (patches.Any(patch => !NativeTimelinePatchChecks.IsIndependentObserver(patch.PatchMethod, kind)))
                {
                    return true;
                }
            }

            return false;
        }
        private static MethodInfo CreatePrefix(MethodBase originalMethod)
        {
            lock (connectionGate)
            {
                return current?.prefix ?? throw new InvalidOperationException("Root prefix has no owner.");
            }
        }
        private static (MethodInfo Prefix, MethodInfo Finalizer, MethodInfo DisposePrefix, MethodInfo DisposeFinalizer) CreateCallbacks(long exact)
        {
            // Harmony は null でない宣言型をキーとして __state を共有する。
            // 導入ごとに同じ生成型を使い、デリゲートにはその導入の ID を固定する。
            var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("HostNativeRootCallbacks_" + exact), AssemblyBuilderAccess.RunAndCollect);
            var type = assembly.DefineDynamicModule("Callbacks").DefineType("RootCallbacks_" + exact, TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            var beginType = typeof(Func<object, TimeSpan, TimelineSourceUsage, object>);
            var endType = typeof(Func<Exception, object, Exception>);
            var beginField = type.DefineField("Begin", beginType, FieldAttributes.Public | FieldAttributes.Static);
            var endField = type.DefineField("End", endType, FieldAttributes.Public | FieldAttributes.Static);
            var runField = type.DefineField("RunUpdate", typeof(Func<object, bool>), FieldAttributes.Public | FieldAttributes.Static);
            var method = type.DefineMethod("Prefix", MethodAttributes.Public | MethodAttributes.Static, typeof(bool), [typeof(object), typeof(TimeSpan), typeof(TimelineSourceUsage), typeof(object).MakeByRefType()]);
            foreach (var (index, name) in new[] { (1, "__instance"), (2, "__0"), (3, "__1"), (4, "__state") })
            {
                method.DefineParameter(index, ParameterAttributes.None, name);
            }

            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldsfld, beginField);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Callvirt, beginType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Stind_Ref);
            il.Emit(OpCodes.Ldsfld, runField);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldind_Ref);
            il.Emit(OpCodes.Callvirt, typeof(Func<object, bool>).GetMethod("Invoke")!);
            il.Emit(OpCodes.Ret);
            var finish = type.DefineMethod("Finalizer", MethodAttributes.Public | MethodAttributes.Static, typeof(Exception), [typeof(Exception), typeof(object)]);
            finish.DefineParameter(1, ParameterAttributes.None, "__exception");
            finish.DefineParameter(2, ParameterAttributes.None, "__state");
            il = finish.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, endField);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, endType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Ret);
            var closeType = typeof(Func<object, bool, object>);
            var closeField = type.DefineField("BeginClose", closeType, FieldAttributes.Public | FieldAttributes.Static);
            var allowType = typeof(Func<object, bool>);
            var allowField = type.DefineField("AllowClose", allowType, FieldAttributes.Public | FieldAttributes.Static);
            var closedField = type.DefineField("EndClose", endType, FieldAttributes.Public | FieldAttributes.Static);
            var close = type.DefineMethod("DisposePrefix", MethodAttributes.Public | MethodAttributes.Static, typeof(bool), [typeof(object), typeof(object).MakeByRefType(), typeof(bool)]);
            close.DefineParameter(1, ParameterAttributes.None, "__instance");
            close.DefineParameter(2, ParameterAttributes.None, "__state");
            close.DefineParameter(3, ParameterAttributes.None, "__0");
            il = close.GetILGenerator();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldsfld, closeField);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Callvirt, closeType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Stind_Ref);
            il.Emit(OpCodes.Ldsfld, allowField);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldind_Ref);
            il.Emit(OpCodes.Callvirt, allowType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Ret);
            var closed = type.DefineMethod("DisposeFinalizer", MethodAttributes.Public | MethodAttributes.Static, typeof(Exception), [typeof(Exception), typeof(object)]);
            closed.DefineParameter(1, ParameterAttributes.None, "__exception");
            closed.DefineParameter(2, ParameterAttributes.None, "__state");
            il = closed.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, closedField);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, endType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Ret);
            var created = type.CreateType()!;
            created.GetField("Begin")!.SetValue(null, new Func<object, TimeSpan, TimelineSourceUsage, object>((native, position, usage) => Begin(exact, native, position, usage)!));
            created.GetField("RunUpdate")!.SetValue(null, new Func<object?, bool>(state => state is not Invocation { SkipPreview: true }));
            created.GetField("End")!.SetValue(null, new Func<Exception?, object?, Exception?>((cause, state) => FinalizeUpdate(cause, (Invocation?)state)));
            created.GetField("BeginClose")!.SetValue(null, new Func<object, bool, object>((native, disposing) => DisposeSource(exact, native, disposing)!));
            created.GetField("AllowClose")!.SetValue(null, new Func<object?, bool>(state => state is not DisposeInvocation { Blocked: true }));
            created.GetField("EndClose")!.SetValue(null, new Func<Exception?, object?, Exception?>((cause, state) => ((DisposeInvocation?)state)?.Finish(cause) ?? cause));
            return (created.GetMethod("Prefix")!, created.GetMethod("Finalizer")!, created.GetMethod("DisposePrefix")!, created.GetMethod("DisposeFinalizer")!);
        }
        private static Invocation? Begin(long exact, object native, TimeSpan position, TimelineSourceUsage usage)
        {
            TimelineRootUpdateConnection? owner;
            lock (connectionGate)
            {
                bindings.TryGetValue(exact, out owner);
            }

            if (owner is null)
            {
                throw new ObjectDisposedException(nameof(TimelineRootUpdateConnection));
            }

            lock (owner.gate)
            {
                if (owner.protectedDisposals.TryGetValue(native, out var blocked))
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(blocked).Throw();
                }

                if (owner.closing || owner.stoppingUpdates)
                {
                    if (owner.managedRoots.TryGetValue(native, out _))
                    {
                        throw new ObjectDisposedException(nameof(TimelineRootUpdateConnection));
                    }

                    return null;
                }
                owner.calls++;
                owner.updateCalls++;
            }
            var state = new Invocation(owner);
            try
            {
                state.Change = TimelineEvaluationGate.For(native).EnterChange();
                lock (owner.gate)
                {
                    if (owner.protectedDisposals.TryGetValue(native, out var blocked))
                    {
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(blocked).Throw();
                    }
                    ObjectDisposedException.ThrowIf(owner.closing || owner.stoppingUpdates, owner);
                }

                var update = owner.begin(native, position, usage);
                state.Scope = update.Scope;
                state.SkipPreview = update.SkipPreview;
                lock (owner.gate)
                {
                    if (state.Scope is not null)
                    {
                        owner.managedRoots.GetValue(native, _ => new());
                    }

                    ObjectDisposedException.ThrowIf(owner.closing, owner);
                }
                return state;
            }
            catch (Exception error) { var combined = state.Finish(error); System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(combined!).Throw(); throw; }
        }
        private sealed class Invocation(TimelineRootUpdateConnection owner)
        {
            internal INativeRootUpdateScope? Scope;
            internal bool SkipPreview;
            internal IDisposable? Change;
            private readonly int thread = Environment.CurrentManagedThreadId;
            private bool closed;
            internal Exception? Finish(Exception? original)
            {
                if (closed)
                {
                    return original;
                }

                closed = true;
                var errors = new List<Exception>();
                if (original is not null)
                {
                    errors.Add(original);
                }

                try
                {
                    if (thread != Environment.CurrentManagedThreadId)
                    {
                        errors.Add(new InvalidOperationException("Native root finalizer changed thread."));
                    }
                    else if (original is null)
                    {
                        try
                        {
                            lock (owner.gate)
                            {
                                ObjectDisposedException.ThrowIf(owner.closing, owner);
                            }

                            Scope?.Complete();
                        }
                        catch (Exception error) { errors.Add(error); }
                    }
                    if (errors.Count != 0)
                    {
                        try
                        {
                            Scope?.Fault(errors[0]);
                        }
                        catch (Exception error) { FailedCleanup(error); }
                    }

                    try
                    {
                        Scope?.Dispose();
                    }
                    catch (Exception error) { FailedCleanup(error); }
                }
                finally
                {
                    Change?.Dispose();
                    lock (owner.gate)
                    {
                        owner.calls--;
                        owner.updateCalls--;
                        if (owner.stoppingUpdates && owner.updateCalls == 0)
                        {
                            owner.updateDrain.TrySetResult();
                        }
                        owner.CompleteIfDrained();
                    }
                    owner.StartCloseIfReady();
                }
                return errors.Count switch
                {
                    0 => null,
                    1 => errors[0],
                    _ => new AggregateException("Native root Update and scope cleanup failed.", errors)
                };
                void FailedCleanup(Exception error)
                {
                    errors.Add(error);
                    lock (owner.gate)
                    {
                        owner.failures.Add(error);
                        owner.failedScopes.Add(this);
                        owner.closing = true;
                    }
                }
            }
        }
        private static Exception? FinalizeUpdate(Exception? __exception, Invocation? __state) => __state?.Finish(__exception) ?? __exception;
        private static DisposeInvocation? DisposeSource(long exact, object native, bool disposing)
        {
            TimelineRootUpdateConnection? owner;
            lock (connectionGate)
            {
                bindings.TryGetValue(exact, out owner);
            }

            if (owner is null)
            {
                return null;
            }

            lock (owner.gate)
            {
                if (owner.protectedDisposals.TryGetValue(native, out var blocked))
                {
                    owner.calls++;
                    return new(owner, native)
                    {
                        Failure = blocked,
                        Blocked = true
                    };
                }
                if (owner.closing && !owner.managedRoots.TryGetValue(native, out _))
                {
                    return null;
                }

                owner.calls++;
            }
            var state = new DisposeInvocation(owner, native);
            try
            {
                state.Change = TimelineEvaluationGate.For(native).EnterChange();
            }
            catch (InvalidOperationException error)
            {
                state.Failure = error;
                state.Blocked = true;
                state.Deferred = true;
                return state;
            }

            try
            {
                lock (owner.gate)
                {
                    if (owner.protectedDisposals.TryGetValue(native, out var blocked))
                    {
                        state.Failure = blocked;
                        state.Blocked = true;
                        return state;
                    }
                }

                owner.closeSource(native);
                if (disposing)
                {
                    owner.SourceClosing?.Invoke(native);
                }
            }
            catch (NativeRootDisposalDeferredException error)
            {
                state.Failure = error;
                state.Blocked = true;
                state.Deferred = true;
            }
            catch (Exception error) { state.Failure = error; lock (owner.gate) { state.Blocked = owner.protectedDisposals.ContainsKey(native); owner.failures.Add(error); owner.closing = true; } }
            return state;
        }
        private sealed class DisposeInvocation(TimelineRootUpdateConnection owner, object native)
        {
            internal Exception? Failure;
            internal IDisposable? Change;
            internal bool Blocked;
            internal bool Deferred;
            private bool closed;
            internal Exception? Finish(Exception? cause)
            {
                if (closed)
                {
                    return cause;
                }

                closed = true;
                var errors = new List<Exception>();
                if (cause is not null)
                {
                    errors.Add(cause);
                }

                if (Failure is not null && !ReferenceEquals(cause, Failure))
                {
                    errors.Add(Failure);
                }

                try
                {
                    if (!Blocked && cause is not null)
                    {
                        owner.ProtectNativeDisposal(native, cause);
                    }

                    if (!Deferred)
                    {
                        owner.disposed?.Invoke(native, cause ?? Failure);
                    }
                }
                catch (Exception error) { errors.Add(error); lock (owner.gate) { owner.failures.Add(error); owner.closing = true; } }
                finally
                {
                    Change?.Dispose();
                    lock (owner.gate)
                    {
                        if (!Blocked && cause is null && Failure is null)
                        {
                            owner.managedRoots.Remove(native);
                        }
                        owner.calls--;
                        owner.CompleteIfDrained();
                    }
                    owner.StartCloseIfReady();
                }
                return errors.Count switch
                {
                    0 => null,
                    1 => errors[0],
                    _ => new AggregateException("Native source closure and notification failed.", errors)
                };
            }
        }
        private static MethodInfo CreateBirthPostfix(MethodBase originalMethod)
        {
            long exact;
            lock (connectionGate)
            {
                exact = current?.binding ?? throw new InvalidOperationException("Root creation postfix has no owner.");
            }

            var method = new DynamicMethod("NativeRootBorn_" + exact, typeof(void), [typeof(object)], typeof(TimelineRootUpdateConnection), true);
            method.DefineParameter(1, ParameterAttributes.None, "__instance");
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldc_I8, exact);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, typeof(TimelineRootUpdateConnection).GetMethod(nameof(ObserveBirth), BindingFlags.Static | BindingFlags.NonPublic)!);
            il.Emit(OpCodes.Ret);
            return method;
        }
        private static void ObserveBirth(long exact, object native)
        {
            TimelineRootUpdateConnection? owner;
            lock (connectionGate)
            {
                bindings.TryGetValue(exact, out owner);
            }

            if (owner is null)
            {
                return;
            }

            lock (owner.gate)
            {
                if (owner.closing)
                {
                    return;
                }

                owner.calls++;
            }
            try
            {
                owner.created!(native);
            }
            catch (Exception primary)
            {
                var errors = new List<Exception> { primary };
                // コンストラクターの postfix が失敗すると、生成済みのネイティブオブジェクトは呼び出し元へ戻らない。
                // 失敗を伝える前に、標準の所有権を返す。
                try
                {
                    ((IDisposable)native).Dispose();
                }
                catch (Exception cleanup)
                {
                    errors.Add(cleanup);
                    lock (owner.gate)
                    {
                        owner.failedBirths.Add(native);
                    }
                }
                lock (owner.gate)
                {
                    owner.closing = true;
                    owner.failures.AddRange(errors);
                }
                owner.StartCloseIfReady();
                if (errors.Count > 1)
                {
                    throw new AggregateException("Native root birth and return failed.", errors);
                }

                throw;
            }
            finally { lock (owner.gate) { owner.calls--; owner.CompleteIfDrained(); } owner.StartCloseIfReady(); }
        }
        private readonly List<object> failedBirths = [];
        internal Task Close()
        {
            lock (gate)
            {
                closing = true;
                closeRequested = true;
            }
            StartCloseIfReady();
            return CpuClosure;
        }
        private void StartCloseIfReady()
        {
            lock (gate)
            {
                if (!closing || !closeRequested || installing || calls != 0 || closeStarted)
                {
                    return;
                }

                closeStarted = true;
            }
            lock (gate)
            {
                if (protectedDisposals.Count != 0)
                {
                    CompleteIfDrained();
                    return;
                }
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
            catch (Exception error) { lock (gate) { failures.Add(error); unpatched = true; CompleteIfDrained(); } }
        }
        private void CompleteIfDrained()
        {
            if (!closing || calls != 0)
            {
                return;
            }

            if (protectedDisposals.Count != 0)
            {
                completion.TrySetException(new AggregateException("Native sources retained without normal graph retirement; safety hooks remain installed.", failures));
                return;
            }
            if (!unpatched && failures.Count != 0)
            {
                completion.TrySetException(new AggregateException("Native root callbacks failed before final hook return.", failures));
                return;
            }
            if (!unpatched)
            {
                return;
            }

            if (failures.Count != 0)
            {
                completion.TrySetException(new AggregateException("Native root callback cleanup failed.", failures));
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
