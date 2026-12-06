using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.HostLifecycle;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using YMM4ColorManagementPlugin.Integration.Sources;
using YMM4ColorManagementPlugin.Integration.Sources.GeneratedInputs;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineInputs;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.SourceUpdates
{
    internal interface IStockLeafUpdateScope : IDisposable
    {
        void Complete(); void Fault(Exception cause);
    }
    /// <summary>標準の画像・立ち絵の Update が完了した時点を観測します。
    /// バージョンを確認したフックと全 CPU コールバックを所有し、実際の画素情報は呼び出し側に委ねます。</summary>
    internal sealed partial class StockLeafUpdateConnection : IDisposable
    {
        private static readonly object bindingGate = new(); private static readonly Dictionary<long, StockLeafUpdateConnection> bindings = [];
        private static StockLeafUpdateConnection? active; private static long nextBinding;
        private readonly object gate = new(); private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.StockLeaves");
        private readonly Func<object, IStockLeafUpdateScope?> begin; private readonly Action<object> closingLeaf;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Exception> failures = []; private readonly List<object> failedCallbacks = [];
        internal Action<object>? BeforeClosingForTests
        {
            get; set;
        }
        internal Action? AfterResolveClosingForTests
        {
            get; set;
        }
        private int calls; private long binding; private bool installing, installed, closing, closeStarted, claimed, unpatched;
        private MethodInfo prefix = null!, disposePrefix = null!, finalizer = null!;
        internal Task CpuClosure => completion.Task;
        internal StockLeafUpdateConnection(Func<object, IStockLeafUpdateScope?> begin, Action<object> closingLeaf)
        {
            this.begin = begin;
            this.closingLeaf = closingLeaf;
        }
        internal void Install()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (installing || installed)
                {
                    throw new InvalidOperationException("Stock leaf hooks already active.");
                }

                installing = true;
            }
            try
            {
                var targets = NativeStockLeafObservation.Boundaries;
                var spectrum = updateSpectrum is null ? null : ResolveSpectrumUpdate();
                var text = beginText is null ? null : NativeGeneratedTextObservation.ResolveUpdateTarget();
                lock (bindingGate)
                {
                    if (active is not null)
                    {
                        throw new InvalidOperationException("Another Host owns stock leaf callbacks.");
                    }

                    foreach (var target in targets)
                    {
                        if (new[] { target.Update, target.Dispose }.Any(method => Harmony.GetPatchInfo(method)?.Owners.Count > 0))
                        {
                            throw new NotSupportedException("Foreign stock leaf patch.");
                        }
                    }

                    if (spectrum is not null)
                    {
                        NativeDelegateResolver.RequireUnpatched(spectrum);
                    }

                    if (text is not null)
                    {
                        NativeDelegateResolver.RequireUnpatched(text);
                    }

                    binding = checked(++nextBinding);
                    bindings.Add(binding, this);
                    active = this;
                    claimed = true;
                }
                (prefix, disposePrefix, finalizer) = CreateCallbacks(binding);
                foreach (var target in targets)
                {
                    harmony.Patch(target.Update, prefix: new HarmonyMethod(typeof(StockLeafUpdateConnection), nameof(CreatePrefix)),
                        finalizer: new HarmonyMethod(finalizer));
                    harmony.Patch(target.Dispose, prefix: new HarmonyMethod(typeof(StockLeafUpdateConnection), nameof(CreateDisposePrefix)),
                        finalizer: new HarmonyMethod(finalizer));
                }
                if (spectrum is not null)
                {
                    harmony.Patch(spectrum, transpiler: new HarmonyMethod(typeof(StockLeafUpdateConnection), nameof(RewriteSpectrumUpdate)));
                }

                if (text is not null)
                {
                    harmony.Patch(text, transpiler: new HarmonyMethod(typeof(StockLeafUpdateConnection), nameof(RewriteTextSourceUpdate)));
                }

                lock (gate)
                {
                    installed = true;
                    ObjectDisposedException.ThrowIf(closing, this);
                }
            }
            catch { lock (gate) { closing = true; } Close(); throw; }
            finally { lock (gate) { installing = false; } StartClose(); }
        }
        private static MethodInfo CreatePrefix(MethodBase originalMethod)
        {
            lock (bindingGate)
            {
                return active?.prefix ?? throw new InvalidOperationException("Stock leaf hook has no owner.");
            }
        }
        private static MethodInfo CreateDisposePrefix(MethodBase originalMethod)
        {
            lock (bindingGate)
            {
                return active?.disposePrefix ?? throw new InvalidOperationException("Stock leaf hook has no owner.");
            }
        }
        private static (MethodInfo, MethodInfo, MethodInfo) CreateCallbacks(long exact)
        {
            // Harmony は同じ宣言型に属するパッチ間で __state を共有する。
            var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("StockLeafCallbacks_" + exact), AssemblyBuilderAccess.RunAndCollect);
            var type = assembly.DefineDynamicModule("Callbacks").DefineType("Callbacks", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            var beginType = typeof(Func<object, object>);
            var endType = typeof(Func<object, Exception, Exception>);
            foreach (var name in new[] { "Update", "Dispose" })
            {
                var field = type.DefineField(name, beginType, FieldAttributes.Public | FieldAttributes.Static);
                var method = type.DefineMethod(name + "Prefix", MethodAttributes.Public | MethodAttributes.Static, typeof(void), [typeof(object), typeof(object).MakeByRefType()]);
                method.DefineParameter(1, ParameterAttributes.None, "__instance");
                method.DefineParameter(2, ParameterAttributes.None, "__state");
                var il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldsfld, field);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Callvirt, beginType.GetMethod("Invoke")!);
                il.Emit(OpCodes.Stind_Ref);
                il.Emit(OpCodes.Ret);
            }
            var end = type.DefineField("End", endType, FieldAttributes.Public | FieldAttributes.Static);
            var final = type.DefineMethod("Finalizer", MethodAttributes.Public | MethodAttributes.Static, typeof(Exception), [typeof(object), typeof(Exception)]);
            final.DefineParameter(1, ParameterAttributes.None, "__state");
            final.DefineParameter(2, ParameterAttributes.None, "__exception");
            var body = final.GetILGenerator();
            body.Emit(OpCodes.Ldsfld, end);
            body.Emit(OpCodes.Ldarg_0);
            body.Emit(OpCodes.Ldarg_1);
            body.Emit(OpCodes.Callvirt, endType.GetMethod("Invoke")!);
            body.Emit(OpCodes.Ret);
            var created = type.CreateType()!;
            created.GetField("Update")!.SetValue(null, new Func<object, object>(native => Begin(exact, native)));
            created.GetField("Dispose")!.SetValue(null, new Func<object, object?>(native => Closing(exact, native)));
            created.GetField("End")!.SetValue(null, new Func<object?, Exception?, Exception?>((state, cause) => Finalizer((Invocation?)state, cause)));
            return (created.GetMethod("UpdatePrefix")!, created.GetMethod("DisposePrefix")!, created.GetMethod("Finalizer")!);
        }
        private static StockLeafUpdateConnection Resolve(long exact)
        {
            lock (bindingGate)
            {
                return bindings.TryGetValue(exact, out var owner) ? owner : throw new ObjectDisposedException(nameof(StockLeafUpdateConnection));
            }
        }
        internal sealed class Invocation(StockLeafUpdateConnection owner, object native, bool dispose = false)
        {
            internal readonly StockLeafUpdateConnection Owner = owner; internal readonly object Native = native;
            internal readonly bool IsDispose = dispose; internal readonly int Thread = Environment.CurrentManagedThreadId;
            internal IStockLeafUpdateScope? Scope; internal Exception? ObserverFailure; internal bool Closed;
        }
        private static Invocation Begin(long exact, object native, YukkuriMovieMaker.Player.Video.ISource? textSource = null)
        {
            var owner = Resolve(exact);
            lock (owner.gate)
            {
                ObjectDisposedException.ThrowIf(owner.closing, owner);
                owner.calls++;
            }
            var state = new Invocation(owner, native);
            try
            {
                state.Scope = textSource is null ? owner.begin(native) : owner.beginText!(native, textSource);
                lock (owner.gate)
                {
                    ObjectDisposedException.ThrowIf(owner.closing, owner);
                }

                return state;
            }
            catch (Exception error) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(Finalizer(state, error)!).Throw(); throw; }
        }
        private static Exception? Finalizer(Invocation? __state, Exception? __exception)
        {
            if (__state is null || __state.Closed)
            {
                return __exception;
            }

            __state.Closed = true;
            var errors = new List<Exception>();
            if (__exception is not null)
            {
                errors.Add(__exception);
            }

            var owner = __state.Owner;
            if (__state.ObserverFailure is { } observed)
            {
                errors.Add(observed);
            }

            if (__state.IsDispose && __exception is not null)
            {
                FailedCleanup(__exception);
            }

            try
            {
                if (__state.Thread != Environment.CurrentManagedThreadId)
                {
                    throw new InvalidOperationException("Stock leaf finalizer changed thread.");
                }

                if (!__state.IsDispose && __exception is null)
                {
                    lock (owner.gate)
                    {
                        if (owner.closing)
                        {
                            throw new NativeOwnerRetiredException("The source owner closed before publishing the updated leaf.");
                        }
                    }

                    __state.Scope?.Complete();
                }
            }
            catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0)
            {
                try
                {
                    __state.Scope?.Fault(errors[0]);
                }
                catch (Exception error) { FailedCleanup(error); }
            }

            try
            {
                __state.Scope?.Dispose();
            }
            catch (Exception error) { FailedCleanup(error); }
            finally { lock (owner.gate) { owner.calls--; owner.CompleteIfDrained(); } owner.StartClose(); }
            return errors.Count switch
            {
                0 => null,
                1 => errors[0],
                _ => new AggregateException("Stock leaf callback and cleanup failed.", errors)
            };
            void FailedCleanup(Exception error)
            {
                if (!errors.Contains(error))
                {
                    errors.Add(error);
                }

                lock (owner.gate)
                {
                    owner.failures.Add(error);
                    owner.failedCallbacks.Add(__state);
                    owner.closing = true;
                }
            }
        }
        private static Invocation? Closing(long exact, object native)
        {
            StockLeafUpdateConnection? owner;
            lock (bindingGate)
            {
                bindings.TryGetValue(exact, out owner);
            }

            if (owner is null)
            {
                return null;
            }

            owner.AfterResolveClosingForTests?.Invoke();
            bool observe;
            lock (owner.gate)
            {
                if (owner.completion.Task.IsCompleted)
                {
                    return null;
                }

                observe = !owner.closing;
                owner.calls++;
            }
            var state = new Invocation(owner, native, true);
            // 受付終了時にすでに入っていたコールバックも、ネイティブの Dispose は必ず実行する。
            if (observe)
            {
                try
                {
                    owner.BeforeClosingForTests?.Invoke(native);
                    owner.closingLeaf(native);
                }
                catch (Exception error) { state.ObserverFailure = error; lock (owner.gate) { owner.failures.Add(error); owner.failedCallbacks.Add(state); owner.closing = true; } }
            }

            return state;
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
            if (!closing || !unpatched || calls != 0)
            {
                return;
            }

            if (failures.Count != 0)
            {
                completion.TrySetException(new AggregateException("Stock leaf callback cleanup failed.", failures));
                return;
            }
            lock (bindingGate)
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
