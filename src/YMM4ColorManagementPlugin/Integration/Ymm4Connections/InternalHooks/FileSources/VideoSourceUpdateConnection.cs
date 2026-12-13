using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using YMM4ColorManagementPlugin.Integration.Sources.FileInputs;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.Integration.Sources;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FileSources
{
    internal interface INativeVideoUpdateScope : IDisposable
    {
        bool InvokeOriginal => true; void Complete(); void Fault(Exception error);
    }

    internal sealed class NativeVideoOutputBorrowedException() : InvalidOperationException("Video graph is still borrowed.");

    /// <summary>標準 VideoSource とキャッシュの Update の CPU スコープ、および Dispose 通知を扱います。
    /// 導入時に固定したコールバックは、後続の中核には接続できません。</summary>
    internal sealed class VideoSourceUpdateConnection : IDisposable
    {
        private static readonly object bindingGate = new(); private static readonly Dictionary<long, VideoSourceUpdateConnection> bindings = [];
        private static VideoSourceUpdateConnection? active; private static long nextBinding;
        private readonly object gate = new(); private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.VideoSourceUpdates");
        private readonly Func<object, TimelineItemSourceDescription, INativeVideoUpdateScope?> beginVideo;
        private readonly Func<object, TimeSpan, INativeVideoUpdateScope?> beginCached; private readonly Action<object> closingSource;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Exception> failures = []; private readonly List<Invocation> failedCallbacks = [];
        private int calls; private long binding; private bool installing, closing, closeStarted, claimed, unpatched;
        private MethodInfo videoPrefix = null!, cachedPrefix = null!, disposePrefix = null!, finalizer = null!;
        internal Task CpuClosure => completion.Task;
        internal VideoSourceUpdateConnection(Func<object, TimelineItemSourceDescription, INativeVideoUpdateScope?> beginVideo,
            Func<object, TimeSpan, INativeVideoUpdateScope?> beginCached, Action<object> closingSource)
        {
            this.beginVideo = beginVideo;
            this.beginCached = beginCached;
            this.closingSource = closingSource;
        }
        internal void Install()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (installing || claimed)
                {
                    throw new InvalidOperationException("Video source hooks already active.");
                }

                installing = true;
            }
            try
            {
                var targets = new[] { NativeVideoSourceBoundary.VideoUpdate, NativeVideoSourceBoundary.CachedUpdate, NativeVideoSourceBoundary.VideoDispose, NativeVideoSourceBoundary.CachedDispose };
                lock (bindingGate)
                {
                    if (active is not null || targets.Any(method => Harmony.GetPatchInfo(method)?.Owners.Count > 0))
                    {
                        throw new NotSupportedException("Another owner has native video callbacks.");
                    }

                    binding = checked(++nextBinding);
                    bindings.Add(binding, this);
                    active = this;
                    claimed = true;
                }
                (videoPrefix, cachedPrefix, disposePrefix, finalizer) = Callbacks(binding);
                foreach (var target in targets)
                {
                    harmony.Patch(target, prefix: new HarmonyMethod(typeof(VideoSourceUpdateConnection), nameof(Prefix)), finalizer: new HarmonyMethod(finalizer));
                }

                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closing, this);
                }
            }
            catch { Close(); throw; }
            finally { lock (gate) { installing = false; } StartClose(); }
        }
        private static MethodInfo Prefix(MethodBase originalMethod)
        {
            lock (bindingGate)
            {
                var owner = active ?? throw new ObjectDisposedException(nameof(VideoSourceUpdateConnection));
                return originalMethod.Name == "Dispose" ? owner.disposePrefix : originalMethod.DeclaringType == NativeVideoSourceBoundary.Video ? owner.videoPrefix : owner.cachedPrefix;
            }
        }
        private static (MethodInfo, MethodInfo, MethodInfo, MethodInfo) Callbacks(long id)
        {
            var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("VideoCallbacks_" + id), AssemblyBuilderAccess.RunAndCollect);
            var type = assembly.DefineDynamicModule("Callbacks").DefineType("Callbacks", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            var beginType = typeof(Func<object, object, object>);
            var endType = typeof(Func<object, Exception, Exception>);
            var run = type.DefineField("Run", typeof(Func<object, bool>), FieldAttributes.Public | FieldAttributes.Static);
            foreach (var (name, argument) in new[] { ("Video", typeof(TimelineItemSourceDescription)), ("Cached", typeof(TimeSpan)), ("Dispose", typeof(bool)) })
            {
                var field = type.DefineField(name, beginType, FieldAttributes.Public | FieldAttributes.Static);
                var method = type.DefineMethod(name + "Prefix", MethodAttributes.Public | MethodAttributes.Static, typeof(bool), [typeof(object), argument, typeof(object).MakeByRefType()]);
                method.DefineParameter(1, ParameterAttributes.None, "__instance");
                method.DefineParameter(2, ParameterAttributes.None, "__0");
                method.DefineParameter(3, ParameterAttributes.None, "__state");
                var il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldsfld, field);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                if (argument.IsValueType)
                {
                    il.Emit(OpCodes.Box, argument);
                }

                il.Emit(OpCodes.Callvirt, beginType.GetMethod("Invoke")!);
                il.Emit(OpCodes.Stind_Ref);
                il.Emit(OpCodes.Ldsfld, run);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldind_Ref);
                il.Emit(OpCodes.Callvirt, typeof(Func<object, bool>).GetMethod("Invoke")!);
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
            created.GetField("Run")!.SetValue(null, new Func<object?, bool>(state => state is not Invocation invocation
                || !invocation.RejectDispose && invocation.Scope?.InvokeOriginal != false));
            created.GetField("Video")!.SetValue(null, new Func<object, object, object?>((native, arg) => Begin(id, native, arg, false)));
            created.GetField("Cached")!.SetValue(null, new Func<object, object, object?>((native, arg) => Begin(id, native, arg, false)));
            created.GetField("Dispose")!.SetValue(null, new Func<object, object, object?>((native, arg) => Begin(id, native, arg, true)));
            created.GetField("End")!.SetValue(null, new Func<object?, Exception?, Exception?>((state, error) => End((Invocation?)state, error)));
            return (created.GetMethod("VideoPrefix")!, created.GetMethod("CachedPrefix")!, created.GetMethod("DisposePrefix")!, created.GetMethod("Finalizer")!);
        }
        private sealed class Invocation(VideoSourceUpdateConnection owner, bool dispose)
        {
            internal readonly VideoSourceUpdateConnection Owner = owner; internal readonly bool Dispose = dispose; internal readonly int Thread = Environment.CurrentManagedThreadId; internal INativeVideoUpdateScope? Scope; internal Exception? ObserverFailure; internal bool Closed;
            internal bool RejectDispose;
        }
        private static Invocation? Begin(long id, object native, object argument, bool dispose)
        {
            VideoSourceUpdateConnection? owner;
            lock (bindingGate)
            {
                bindings.TryGetValue(id, out owner);
            }

            if (owner is null)
            {
                if (dispose)
                {
                    return null;
                }

                throw new ObjectDisposedException(nameof(VideoSourceUpdateConnection));
            }
            bool observe;
            lock (owner.gate)
            {
                if (dispose && owner.completion.Task.IsCompleted)
                {
                    return null;
                }

                if (!dispose)
                {
                    ObjectDisposedException.ThrowIf(owner.closing, owner);
                }

                observe = !owner.closing;
                owner.calls++;
            }
            var state = new Invocation(owner, dispose);
            try
            {
                if (dispose)
                {
                    if (observe)
                    {
                        owner.closingSource(native);
                    }
                }
                else
                {
                    state.Scope = native.GetType() == NativeVideoSourceBoundary.Video ? owner.beginVideo(native, (TimelineItemSourceDescription)argument) : owner.beginCached(native, (TimeSpan)argument);
                    lock (owner.gate)
                    {
                        ObjectDisposedException.ThrowIf(owner.closing, owner);
                    }
                }
                return state;
            }
            catch (NativeVideoOutputBorrowedException error) when (dispose)
            {
                state.RejectDispose = true;
                state.ObserverFailure = error;
                return state;
            }
            catch (Exception error)
            {
                if (dispose)
                {
                    state.ObserverFailure = error;
                    lock (owner.gate)
                    {
                        owner.failures.Add(error);
                        owner.failedCallbacks.Add(state);
                        owner.closing = true;
                    }
                    return state;
                }
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(End(state, error)!).Throw();
                throw;
            }
        }
        private static Exception? End(Invocation? state, Exception? error)
        {
            if (state is null || state.Closed)
            {
                return error;
            }

            state.Closed = true;
            var owner = state.Owner;
            var errors = new List<Exception>();
            if (error is not null)
            {
                errors.Add(error);
            }

            if (state.ObserverFailure is { } observed)
            {
                errors.Add(observed);
            }

            try
            {
                if (state.Thread != Environment.CurrentManagedThreadId)
                {
                    throw new InvalidOperationException("Native video callback changed thread.");
                }

                if (state.Dispose)
                {
                    if (error is not null)
                    {
                        Failure(error);
                    }
                }
                else
                {
                    lock (owner.gate)
                    {
                        ObjectDisposedException.ThrowIf(owner.closing, owner);
                    }

                    if (error is null)
                    {
                        state.Scope?.Complete();
                    }
                }
            }
            catch (Exception cause) { errors.Add(cause); }
            if (errors.Count != 0)
            {
                try
                {
                    state.Scope?.Fault(errors[0]);
                }
                catch (Exception cause) { Failure(cause); }
            }

            try
            {
                state.Scope?.Dispose();
            }
            catch (Exception cause) { Failure(cause); }
            finally { lock (owner.gate) { owner.calls--; owner.CompleteIfDrained(); } owner.StartClose(); }
            return errors.Count switch
            {
                0 => null,
                1 => errors[0],
                _ => new AggregateException("Native video callback and return failed.", errors)
            };
            void Failure(Exception cause)
            {
                if (!errors.Contains(cause))
                {
                    errors.Add(cause);
                }

                lock (owner.gate)
                {
                    owner.failures.Add(cause);
                    owner.failedCallbacks.Add(state);
                    owner.closing = true;
                }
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
            if (!closing || !unpatched || calls != 0)
            {
                return;
            }

            if (failures.Count != 0)
            {
                completion.TrySetException(new AggregateException("Native video callback closure failed.", failures));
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
