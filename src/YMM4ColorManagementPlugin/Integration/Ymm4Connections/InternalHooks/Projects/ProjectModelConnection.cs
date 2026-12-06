using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using HarmonyLib;
using YMM4ColorManagementPlugin.Integration.Projects;
using YMM4ColorManagementPlugin.Integration.Settings;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.Projects
{
    /// <summary>ネイティブのプロジェクトとの対応を観測します。元の操作と資源は YMM4 が所有します。
    /// 受け付けた Open のコールバックは、実行中のタスクが終了するまで待ちます。</summary>
    internal sealed class ProjectModelConnection : IDisposable
    {
        private static readonly object connectionGate = new();
        private static readonly Dictionary<long, ProjectModelConnection> bindings = [];
        private static ProjectModelConnection? current;
        private static long nextBinding;
        private readonly object gate = new();
        private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.ProjectModel");
        private readonly Action<object, VideoInfo, Func<bool>> created;
        private readonly Action<object, Project, Func<bool>> loaded;
        private readonly Action<object> closed;
        private readonly Func<object, Project, Func<bool>, IDisposable>? prepare;
        private readonly Action<int>? afterPatch;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long binding;
        private MethodInfo ownerClosePrefix = null!, ownerCloseFinalizer = null!;
        private MethodInfo openPrefix = null!, openPostfix = null!, openFinalizer = null!;
        private int calls;
        private bool installing, installed, claimed, closing, closeStarted, unpatched;
        private readonly List<Exception> failures = [];
        private readonly List<OwnerCloseCall> failedOwners = [];
        private sealed class ModelCall
        {
            internal long Version; internal bool Closed;
        }
        private readonly ConditionalWeakTable<object, ModelCall> modelCalls = new();
        private static readonly Type ownerType = typeof(Project).Assembly.GetType("YukkuriMovieMaker.ViewModels.MainViewModel", true)!;
        private static readonly FieldInfo ownerModel = ownerType.GetField("model", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new NotSupportedException("Native Window owner model correspondence absent.");
        private sealed class OwnerCloseCall(ProjectModelConnection owner, object native)
        {
            internal readonly ProjectModelConnection Owner = owner;
            internal readonly object Native = native;
            internal Exception? ObserverFailure;
            internal bool Ended;
        }
        internal Task CpuClosure => completion.Task;
        internal ProjectModelConnection(Ymm4ProjectAdapter adapter, NewProjectColorSettings? newProjectSettings = null)
            : this((model, _, admission) => adapter.BindNewModel(model, admission, newProjectSettings),
                (model, project, admission) => adapter.BindLoadedModel(model, project, admission, newProjectSettings),
                adapter.CloseModel, prepare: adapter.PrepareLoad) { }
        internal ProjectModelConnection(Action<object, VideoInfo> created, Action<object, Project> loaded, Action<object> closed)
            : this((model, info, _) => created(model, info), (model, project, _) => loaded(model, project), closed)
        {
            ArgumentNullException.ThrowIfNull(created);
            ArgumentNullException.ThrowIfNull(loaded);
        }
        internal ProjectModelConnection(Action<object, VideoInfo, Func<bool>> created, Action<object, Project, Func<bool>> loaded, Action<object> closed, Action<int>? afterPatch = null, Func<object, Project, Func<bool>, IDisposable>? prepare = null)
        {
            this.created = created ?? throw new ArgumentNullException(nameof(created));
            this.loaded = loaded ?? throw new ArgumentNullException(nameof(loaded));
            this.closed = closed ?? throw new ArgumentNullException(nameof(closed));
            this.afterPatch = afterPatch;
            this.prepare = prepare;
        }
        internal static MethodInfo[] ResolveTargets()
        {
            var assembly = typeof(Project).Assembly;
            var type = assembly.GetType("YukkuriMovieMaker.Project.MainModel", true)!;
            var open = type.GetMethod("OpenProjectAsync", BindingFlags.Instance | BindingFlags.Public, null, [typeof(string), typeof(Project), typeof(YukkuriMovieMaker.Commons.ProgressMessage)], null);
            var create = type.GetMethod("CreateNewProject", BindingFlags.Instance | BindingFlags.Public, null, [typeof(VideoInfo), typeof(TimelineVerticalLine)], null);
            var close = type.GetMethod("DisposeCore", BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            var ownerClose = ownerType.GetMethod("Dispose", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
            if (open is null || open.ReturnType != typeof(Task) || create is null || create.ReturnType != typeof(void) || close is null || !close.IsPrivate || close.ReturnType != typeof(void)
                || ownerClose is null || ownerClose.ReturnType != typeof(void) || (ownerClose.IsVirtual && !ownerClose.IsFinal) || !ownerModel.IsPrivate || !ownerModel.IsInitOnly || ownerModel.FieldType != type)
            {
                throw new NotSupportedException("Native model signatures unavailable.");
            }

            return [create, open, close, ownerClose];
        }
        internal void Install()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (installed || installing)
                {
                    throw new InvalidOperationException("Model hook already connected.");
                }

                installing = true;
            }
            try
            {
                var targets = ResolveTargets();
                lock (connectionGate)
                {
                    if (current is not null)
                    {
                        throw new InvalidOperationException("Another Host owns native model callbacks.");
                    }

                    if (targets.Any(target => Harmony.GetPatchInfo(target)?.Owners.Count > 0))
                    {
                        throw new NotSupportedException("Foreign native model patch.");
                    }

                    binding = checked(++nextBinding);
                    bindings.Add(binding, this);
                    current = this;
                    claimed = true;
                }
                (ownerClosePrefix, ownerCloseFinalizer) = OwnerCallbacks(binding);
                (openPrefix, openPostfix, openFinalizer) = OpenCallbacks(binding);
                harmony.Patch(targets[0], postfix: new HarmonyMethod(typeof(ProjectModelConnection), nameof(CreateNewPostfix)));
                afterPatch?.Invoke(1);
                harmony.Patch(targets[1], prefix: new HarmonyMethod(typeof(ProjectModelConnection), nameof(CreateOpenPrefix)), postfix: new HarmonyMethod(typeof(ProjectModelConnection), nameof(CreateOpenPostfix)), finalizer: new HarmonyMethod(typeof(ProjectModelConnection), nameof(CreateOpenFinalizer)));
                afterPatch?.Invoke(2);
                harmony.Patch(targets[2], prefix: new HarmonyMethod(typeof(ProjectModelConnection), nameof(CreateClosePrefix)));
                afterPatch?.Invoke(3);
                harmony.Patch(targets[3], prefix: new HarmonyMethod(typeof(ProjectModelConnection), nameof(CreateOwnerClosePrefix)),
                    finalizer: new HarmonyMethod(typeof(ProjectModelConnection), nameof(CreateOwnerCloseFinalizer)));
                afterPatch?.Invoke(4);
                lock (gate)
                {
                    installed = true;
                    ObjectDisposedException.ThrowIf(closing, this);
                }
            }
            catch { lock (gate) { closing = true; } throw; }
            finally { lock (gate) { installing = false; } StartCloseIfReady(); }
        }
        internal static MethodInfo ResolveNewImageTarget()
        {
            var type = typeof(Project).Assembly.GetType("YukkuriMovieMaker.Project.MainModel", true)!;
            var method = type.GetMethod("AddImageItem", BindingFlags.Instance | BindingFlags.Public, null, [typeof(int), typeof(int), typeof(string)], null);
            if (method is null || method.ReturnType != typeof(int) || method.IsVirtual)
            {
                throw new NotSupportedException("native-image-add-signature");
            }

            return method;
        }
        private static long CurrentBinding()
        {
            lock (connectionGate)
            {
                return current?.binding ?? throw new InvalidOperationException("Model patch factory has no owner.");
            }
        }
        private static MethodInfo Factory(string name, Type result, Type[] parameters, string[] names, string callback)
        {
            var exact = CurrentBinding();
            var method = new DynamicMethod(name + exact, result, parameters, typeof(ProjectModelConnection), true);
            for (var i = 0; i < names.Length; i++)
            {
                method.DefineParameter(i + 1, ParameterAttributes.None, names[i]);
            }

            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldc_I8, exact);
            for (var i = 0; i < parameters.Length; i++)
            {
                il.Emit(OpCodes.Ldarg, i);
            }

            il.Emit(OpCodes.Call, typeof(ProjectModelConnection).GetMethod(callback, BindingFlags.Static | BindingFlags.NonPublic)!);
            il.Emit(OpCodes.Ret);
            return method;
        }
        private static MethodInfo CreateNewPostfix(MethodBase originalMethod) => Factory("ModelNew_", typeof(void), [typeof(object), typeof(VideoInfo)], ["__instance", "info"], nameof(OnNew));
        private static MethodInfo CreateOpenPrefix(MethodBase originalMethod)
        {
            lock (connectionGate)
            {
                return current?.openPrefix ?? throw new InvalidOperationException("Native Open prefix owner absent.");
            }
        }
        private static MethodInfo CreateOpenPostfix(MethodBase originalMethod)
        {
            lock (connectionGate)
            {
                return current?.openPostfix ?? throw new InvalidOperationException("Native Open postfix owner absent.");
            }
        }
        private static MethodInfo CreateOpenFinalizer(MethodBase originalMethod)
        {
            lock (connectionGate)
            {
                return current?.openFinalizer ?? throw new InvalidOperationException("Native Open finalizer owner absent.");
            }
        }
        private static MethodInfo CreateClosePrefix(MethodBase originalMethod) => Factory("ModelClose_", typeof(void), [typeof(object)], ["__instance"], nameof(OnClose));
        private static MethodInfo CreateOwnerClosePrefix(MethodBase originalMethod)
        {
            lock (connectionGate)
            {
                return current?.ownerClosePrefix ?? throw new InvalidOperationException("Native Window prefix owner absent.");
            }
        }
        private static MethodInfo CreateOwnerCloseFinalizer(MethodBase originalMethod)
        {
            lock (connectionGate)
            {
                return current?.ownerCloseFinalizer ?? throw new InvalidOperationException("Native Window finalizer owner absent.");
            }
        }
        private static (MethodInfo, MethodInfo) OwnerCallbacks(long exact)
        {
            // Harmony は宣言型ごとに __state を共有する。
            // 別々の DynamicMethod を使わず、両方のコールバックを導入ごとの同じ型に置く。
            var assembly = AssemblyBuilder.DefineDynamicAssembly(new("ModelOwnerCallbacks_" + exact), AssemblyBuilderAccess.RunAndCollect);
            var type = assembly.DefineDynamicModule("Callbacks").DefineType("Callbacks", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            var beginType = typeof(Func<object, object>);
            var endType = typeof(Func<object, Exception, Exception>);
            var begin = type.DefineField("Begin", beginType, FieldAttributes.Public | FieldAttributes.Static);
            var end = type.DefineField("End", endType, FieldAttributes.Public | FieldAttributes.Static);
            var prefix = type.DefineMethod("Prefix", MethodAttributes.Public | MethodAttributes.Static, typeof(void), [typeof(object), typeof(object).MakeByRefType()]);
            prefix.DefineParameter(1, ParameterAttributes.None, "__instance");
            prefix.DefineParameter(2, ParameterAttributes.None, "__state");
            var il = prefix.GetILGenerator();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldsfld, begin);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, beginType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Stind_Ref);
            il.Emit(OpCodes.Ret);
            var finalizer = type.DefineMethod("Finalizer", MethodAttributes.Public | MethodAttributes.Static, typeof(Exception), [typeof(object), typeof(Exception)]);
            finalizer.DefineParameter(1, ParameterAttributes.None, "__state");
            finalizer.DefineParameter(2, ParameterAttributes.None, "__exception");
            il = finalizer.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, end);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, endType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Ret);
            var created = type.CreateType()!;
            created.GetField("Begin")!.SetValue(null, new Func<object, object?>(native => { object? state = null; OnOwnerClosing(exact, native, ref state); return state; }));
            created.GetField("End")!.SetValue(null, new Func<object?, Exception?, Exception?>((state, error) => OnOwnerClosed(exact, state, error)));
            return (created.GetMethod("Prefix")!, created.GetMethod("Finalizer")!);
        }
        private static (MethodInfo, MethodInfo, MethodInfo) OpenCallbacks(long exact)
        {
            // Harmony の __state を共有するため、prefix、postfix、finalizer を同じ宣言型に置く。
            var type = AssemblyBuilder.DefineDynamicAssembly(new("ModelOpenCallbacks_" + exact), AssemblyBuilderAccess.RunAndCollect)
                .DefineDynamicModule("Callbacks").DefineType("Callbacks", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            var beginType = typeof(Func<object, Project, object>);
            var endType = typeof(Func<object, Task, Task>);
            var failureType = typeof(Func<object, Exception, Exception>);
            var begin = type.DefineField("Begin", beginType, FieldAttributes.Public | FieldAttributes.Static);
            var end = type.DefineField("End", endType, FieldAttributes.Public | FieldAttributes.Static);
            var failure = type.DefineField("Failure", failureType, FieldAttributes.Public | FieldAttributes.Static);
            var prefix = type.DefineMethod("Prefix", MethodAttributes.Public | MethodAttributes.Static, typeof(void), [typeof(object), typeof(Project), typeof(object).MakeByRefType()]);
            prefix.DefineParameter(1, ParameterAttributes.None, "__instance");
            prefix.DefineParameter(2, ParameterAttributes.None, "project");
            prefix.DefineParameter(3, ParameterAttributes.None, "__state");
            var il = prefix.GetILGenerator();
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldsfld, begin);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, beginType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Stind_Ref);
            il.Emit(OpCodes.Ret);
            var postfix = type.DefineMethod("Postfix", MethodAttributes.Public | MethodAttributes.Static, typeof(void), [typeof(object), typeof(Task).MakeByRefType()]);
            postfix.DefineParameter(1, ParameterAttributes.None, "__state");
            postfix.DefineParameter(2, ParameterAttributes.None, "__result");
            il = postfix.GetILGenerator();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldsfld, end);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldind_Ref);
            il.Emit(OpCodes.Callvirt, endType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Stind_Ref);
            il.Emit(OpCodes.Ret);
            var finalizer = type.DefineMethod("Finalizer", MethodAttributes.Public | MethodAttributes.Static, typeof(Exception), [typeof(object), typeof(Exception)]);
            finalizer.DefineParameter(1, ParameterAttributes.None, "__state");
            finalizer.DefineParameter(2, ParameterAttributes.None, "__exception");
            il = finalizer.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, failure);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, failureType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Ret);
            var actual = type.CreateType()!;
            actual.GetField("Begin")!.SetValue(null, new Func<object, Project, object?>((model, project) => BeginOpen(exact, model, project)));
            actual.GetField("End")!.SetValue(null, new Func<object?, Task, Task>(CompleteOpen));
            actual.GetField("Failure")!.SetValue(null, new Func<object?, Exception?, Exception?>(FailOpen));
            return (actual.GetMethod("Prefix")!, actual.GetMethod("Postfix")!, actual.GetMethod("Finalizer")!);
        }
        private static ProjectModelConnection? TryEnter(long exact)
        {
            ProjectModelConnection owner;
            lock (connectionGate)
            {
                if (!bindings.TryGetValue(exact, out var accepted))
                {
                    return null;
                }

                owner = accepted;
            }
            lock (owner.gate)
            {
                if (owner.closing)
                {
                    return null;
                }

                owner.calls++;
            }
            return owner;
        }
        private long ObserveOperation(object model)
        {
            lock (gate)
            {
                var call = modelCalls.GetValue(model, _ => new());
                var version = checked(call.Version + 1);
                Volatile.Write(ref call.Version, version);
                return version;
            }
        }
        private Func<bool> Admission(object model, long version)
        {
            ModelCall call;
            lock (gate)
            {
                call = modelCalls.GetValue(model, _ => new());
            }
            // ネイティブとの対応を表すフィールドだけを読む。
            // アダプターはこの所有者のロックを取らず、自身の更新ロック内で条件を確認する。
            return () => !Volatile.Read(ref closing) && !Volatile.Read(ref call.Closed) && Volatile.Read(ref call.Version) == version;
        }
        private void Exit()
        {
            lock (gate)
            {
                calls--;
                CompleteIfDrained();
            }
        }
        private static void OnNew(long exact, object model, VideoInfo info)
        {
            var owner = TryEnter(exact);
            if (owner is null)
            {
                return;
            }

            try
            {
                var version = owner.ObserveOperation(model);
                lock (owner.gate)
                {
                    ObjectDisposedException.ThrowIf(owner.modelCalls.GetValue(model, _ => new()).Closed, model);
                }

                owner.created(model, info, owner.Admission(model, version));
            }
            finally { owner.Exit(); }
        }
        private static void OnClose(long exact, object model)
        {
            ProjectModelConnection? owner;
            lock (connectionGate)
            {
                bindings.TryGetValue(exact, out owner);
            }

            if (owner is null)
            {
                return; // 以前の接続の prefix からも、YMM4 側の破棄を続行できるようにする。
            }

            lock (owner.gate)
            {
                if (owner.closing)
                {
                    return;
                }

                owner.calls++;
                var call = owner.modelCalls.GetValue(model, _ => new());
                if (call.Closed)
                {
                    owner.calls--;
                    return;
                }
                Volatile.Write(ref call.Closed, true);
                Volatile.Write(ref call.Version, checked(call.Version + 1));
            }
            try
            {
                owner.closed(model);
            }
            catch (Exception error)
            {
                lock (owner.gate)
                {
                    owner.failures.Add(error);
                    owner.closing = true;
                }
            }
            finally { owner.Exit(); owner.StartCloseIfReady(); }
        }
        // 終了キャンセルの判定後に、Window.Closed がこのネイティブ所有者の Dispose を呼ぶ。
        // キャンセルの可能性がある Closing や RaiseClosedEvent 自体は監視しない。
        // ネイティブ本体も CPU 終了確認に含める。監視側が失敗しても本体は実行する。
        private static void OnOwnerClosing(long exact, object native, ref object? state)
        {
            var owner = TryEnter(exact);
            if (owner is null)
            {
                return;
            }

            var call = new OwnerCloseCall(owner, native);
            state = call;
            try
            {
                if (native.GetType() != ownerType || ownerModel.GetValue(native) is not { } model)
                {
                    throw new InvalidOperationException("Exact native Window owner/model required.");
                }

                bool notify;
                lock (owner.gate)
                {
                    var observed = owner.modelCalls.GetValue(model, _ => new());
                    notify = !observed.Closed;
                    if (notify)
                    {
                        Volatile.Write(ref observed.Closed, true);
                        Volatile.Write(ref observed.Version, checked(observed.Version + 1));
                    }
                }
                if (notify)
                {
                    owner.closed(model);
                }
            }
            catch (Exception error)
            {
                call.ObserverFailure = error;
                owner.RecordOwnerFailure(call, error);
            }
        }
        private static Exception? OnOwnerClosed(long exact, object? state, Exception? nativeError)
        {
            if (state is not OwnerCloseCall call || call.Ended)
            {
                return nativeError;
            }

            call.Ended = true;
            var owner = call.Owner;
            try
            {
                if (owner.binding != exact)
                {
                    throw new InvalidOperationException("Native Window close binding differs.");
                }

                if (nativeError is not null)
                {
                    owner.RecordOwnerFailure(call, nativeError);
                }
            }
            finally { owner.Exit(); owner.StartCloseIfReady(); }
            // ネイティブ呼び出し元には、元の処理の結果を返す。
            // ここで監視側の失敗を投げると、Dispose 後の App の Window.Closed 後片付けが飛ばされる。
            // 中核には CpuClosure ですべての原因を伝え、所有者を保持させる。
            return nativeError;
        }
        private void RecordOwnerFailure(OwnerCloseCall call, Exception error)
        {
            lock (gate)
            {
                failures.Add(error);
                if (!failedOwners.Contains(call))
                {
                    failedOwners.Add(call);
                }

                closing = true;
            }
        }
        private sealed class OpenCall(ProjectModelConnection owner, object model, Project project, long version)
        {
            internal readonly ProjectModelConnection Owner = owner;
            internal readonly object Model = model; internal readonly Project Project = project; internal readonly long Version = version;
            internal IDisposable? Preparation; internal bool HandedOff, Returned;
            internal void Return()
            {
                if (Returned)
                {
                    return;
                }

                Returned = true;
                try
                {
                    Preparation?.Dispose();
                }
                catch (Exception error) { lock (Owner.gate) { Owner.failures.Add(error); } throw; }
                finally { Owner.Exit(); }
            }
        }
        private static object? BeginOpen(long exact, object model, Project project)
        {
            var owner = TryEnter(exact);
            if (owner is null)
            {
                return null;
            }

            OpenCall? call = null;
            try
            {
                call = new(owner, model, project, owner.ObserveOperation(model));
                var admission = owner.Admission(model, call.Version);
                if (!admission())
                {
                    throw new InvalidOperationException("Native model callback is no longer current.");
                }

                call.Preparation = owner.prepare?.Invoke(model, project, admission);
                return call;
            }
            catch (Exception primary)
            {
                try
                {
                    if (call is null)
                    {
                        owner.Exit();
                    }
                    else
                    {
                        call.Return();
                    }
                }
                catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                throw;
            }
        }
        private static Task CompleteOpen(object? state, Task native)
        {
            if (state is not OpenCall call)
            {
                return native;
            }

            ArgumentNullException.ThrowIfNull(native);
            var promise = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            call.HandedOff = true;
            _ = call.Owner.CompleteOpenAsync(native, call, promise);
            return promise.Task;
        }
        private static Exception? FailOpen(object? state, Exception? error)
        {
            if (state is not OpenCall { HandedOff: false } call)
            {
                return error;
            }

            try
            {
                call.Return();
            }
            catch (Exception cleanup) { return error is null ? cleanup : new AggregateException(error, cleanup); }
            return error;
        }
        private async Task CompleteOpenAsync(Task native, OpenCall open, TaskCompletionSource promise)
        {
            Exception? failure = null;
            CancellationToken canceled = default;
            bool wasCanceled = false;
            try
            {
                await native.ConfigureAwait(false);
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closing, this);
                    var call = modelCalls.GetValue(open.Model, _ => new());
                    ObjectDisposedException.ThrowIf(call.Closed, open.Model);
                    if (call.Version != open.Version)
                    {
                        throw new InvalidOperationException("Native model operation superseded.");
                    }
                }
                loaded(open.Model, open.Project, Admission(open.Model, open.Version));
            }
            catch (OperationCanceledException error) when (native.IsCanceled) { wasCanceled = true; canceled = error.CancellationToken; }
            catch (Exception error) { failure = error; }
            finally
            {
                try
                {
                    open.Return();
                }
                catch (Exception cleanup) { failure = failure is null ? cleanup : new AggregateException(failure, cleanup); }
            }
            if (native.IsFaulted)
            {
                promise.TrySetException(native.Exception!.InnerExceptions);
            }
            else if (wasCanceled)
            {
                promise.TrySetCanceled(canceled);
            }
            else if (failure is not null)
            {
                promise.TrySetException(failure);
            }
            else
            {
                promise.TrySetResult();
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
            catch (Exception failure) { lock (gate) { failures.Add(failure); unpatched = true; CompleteIfDrained(); } }
        }
        private void CompleteIfDrained()
        {
            if (!closing || !unpatched || calls != 0)
            {
                return;
            }

            if (failures.Count != 0)
            {
                completion.TrySetException(new AggregateException("Native model callback closure failed.", failures.ToArray()));
                return;
            } // 後片付けを確認できない場合はアダプターを保持する。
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
