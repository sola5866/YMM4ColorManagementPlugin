using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Vortice.Direct2D1;
using HarmonyLib;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Sequences;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Project;
using YMM4ColorManagementPlugin.Integration.VideoEffects;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.VideoEffects
{
    /// <summary>呼び出し元が用意した変換・借用スコープ内で、標準のネイティブ Update をそのまま実行します。
    /// 入力、フレーム、エフェクト、設定の表は各所有者が管理します。</summary>
    internal sealed class EffectedSourceInputConnection : IDisposable
    {
        private static readonly object connectionGate = new();
        private static readonly Dictionary<long, EffectedSourceInputConnection> bindings = [];
        private static EffectedSourceInputConnection? current; private static long nextBinding;
        private readonly object gate = new();
        private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.SourceInput");
        private readonly Func<object, ISourceOutput, bool> accepts;
        private readonly Action<object, ISourceOutput, Action<ISourceOutput>> execute;
        private readonly Action<object, ISourceOutput, NativeEffectSequence, Action<ISourceOutput>>? executeObserved;
        private readonly Action? afterPatch;
        private readonly Func<object, ISourceOutput, ID2D1Image, bool, ID2D1Image>? finalInput;
        private readonly Action<object, bool>? finalCompleted;
        private readonly Action<object>? nativeDisposed;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private MethodInfo? original; private long binding; private int calls;
        private bool installing, installed, claimed, closing, closeStarted, unpatched;
        internal Task CpuClosure => completion.Task;
        internal EffectFactoryConnection? EffectFactories { get; init; }
        internal EffectedSourceInputConnection(Func<object, ISourceOutput, bool> accepts, Action<object, ISourceOutput, Action<ISourceOutput>> execute, Action? afterPatch = null)
        {
            this.accepts = accepts ?? throw new ArgumentNullException(nameof(accepts));
            this.execute = execute ?? throw new ArgumentNullException(nameof(execute));
            this.afterPatch = afterPatch;
        }
        internal EffectedSourceInputConnection(Func<object, ISourceOutput, bool> accepts, Action<object, ISourceOutput, NativeEffectSequence, Action<ISourceOutput>> execute, Action? afterPatch = null,
            Func<object, ISourceOutput, ID2D1Image, bool, ID2D1Image>? finalInput = null, Action<object, bool>? finalCompleted = null, Action<object>? nativeDisposed = null)
            : this(accepts, (_, _, _) => throw new InvalidOperationException("Observed source callback required."), afterPatch)
        {
            executeObserved = execute ?? throw new ArgumentNullException(nameof(execute));
            this.finalInput = finalInput;
            this.finalCompleted = finalCompleted;
            this.nativeDisposed = nativeDisposed;
        }
        internal static MethodInfo ResolveTarget()
        {
            var assembly = typeof(Project).Assembly;
            var type = assembly.GetType("YukkuriMovieMaker.Player.Video.EffectedSourceOutput", true)!;
            var target = type.GetMethod("Update", BindingFlags.Instance | BindingFlags.Public);
            if (target is null || target.ReturnType != typeof(void) || target.IsStatic || target.GetParameters() is not { Length: 6 } p
                || p[0].ParameterType != typeof(int) || p[1].ParameterType != typeof(int) || p[2].ParameterType != typeof(ISourceOutput)
                || p[3].ParameterType.FullName != "YukkuriMovieMaker.Player.Video.TimelineItemSourceDescription"
                || p[4].ParameterType != typeof(List<>).MakeGenericType(assembly.GetType("YukkuriMovieMaker.Player.Video.TimeSourceAndEffectPair", true)!) || p[5].ParameterType != typeof(bool))
            {
                throw new NotSupportedException("Native effected source Update signature unavailable.");
            }

            return target;
        }
        internal void Install()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (installed || installing)
                {
                    throw new InvalidOperationException("Source input hook already active.");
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
                        throw new InvalidOperationException("Another Host owns native source input.");
                    }

                    if (Harmony.GetPatchInfo(target)?.Owners.Count > 0)
                    {
                        throw new NotSupportedException("Foreign effected source patch.");
                    }

                    binding = checked(++nextBinding);
                    bindings.Add(binding, this);
                    current = this;
                    claimed = true;
                }
                var parameters = new[] { target.DeclaringType! }.Concat(target.GetParameters().Select(p => p.ParameterType)).ToArray();
                var standin = new DynamicMethod("NativeSourceOriginal_" + binding, typeof(void), parameters, typeof(EffectedSourceInputConnection), true);
                var il = standin.GetILGenerator();
                il.Emit(OpCodes.Newobj, typeof(NotSupportedException).GetConstructor(Type.EmptyTypes)!);
                il.Emit(OpCodes.Throw);
                var rewriteUpdate = finalInput is not null || EffectFactories is not null;
                if (rewriteUpdate)
                {
                    harmony.Patch(target, transpiler: new HarmonyMethod(typeof(EffectedSourceInputConnection), nameof(RewriteUpdate)));
                }
                if (finalInput is not null)
                {
                    var dispose = typeof(YukkuriMovieMaker.Player.Video.Effects.VideoEffectProcessorBase).GetMethod("Dispose", BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(bool)], null)
                        ?? throw new NotSupportedException("Native drawing processor disposal boundary missing");
                    harmony.Patch(dispose, finalizer: new HarmonyMethod(typeof(EffectedSourceInputConnection), nameof(OutputDisposed)));
                }
                original = harmony.CreateReversePatcher(target, new HarmonyMethod(standin)).Patch(rewriteUpdate ? HarmonyReversePatchType.Snapshot : HarmonyReversePatchType.Original);
                harmony.Patch(target, prefix: new HarmonyMethod(typeof(EffectedSourceInputConnection), nameof(CreatePrefix)));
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
        // 4.56.1.0 の IL では、出力は local1 にある。
        // 一回だけの PreRenderOutput 比較は、エフェクト処理の後、DrawingEffect の SetInput・Update の前にある。
        private static IEnumerable<CodeInstruction> RewriteUpdate(IEnumerable<CodeInstruction> instructions)
        {
            EffectedSourceInputConnection owner;
            lock (connectionGate)
            {
                owner = current ?? throw new InvalidOperationException("Source Update has no owner.");
            }

            var code = instructions.Select(x => new CodeInstruction(x)).ToList();
            owner.EffectFactories?.RewriteNativeCall(code);
            if (owner.finalInput is null)
            {
                return code;
            }

            var getter = ResolveTarget().DeclaringType!.GetProperty("PreRenderOutput")!.GetMethod!;
            var sites = code.Select((c, i) => (c, i)).Where(x => x.c.Calls(getter)).Select(x => x.i).ToArray();
            if (sites.Length != 1 || sites[0] < 1 || code[sites[0] - 1].opcode != OpCodes.Ldarg_0 || code[sites[0] + 1].opcode != OpCodes.Ldloc_1)
            {
                throw new NotSupportedException("Final DrawingEffect local/comparison boundary changed");
            }

            var at = sites[0] - 1;
            var added = new[]{new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldarg_3),new CodeInstruction(OpCodes.Ldloc_1),new CodeInstruction(OpCodes.Ldarg_S,(byte)6),
                new CodeInstruction(OpCodes.Call,typeof(EffectedSourceInputConnection).GetMethod(nameof(BeforeDrawing),BindingFlags.Static|BindingFlags.NonPublic)!),new CodeInstruction(OpCodes.Stloc_1)};
            added[0].labels.AddRange(code[at].labels);
            code[at].labels.Clear();
            code.InsertRange(at, added);
            return code;
        }
        private static ID2D1Image BeforeDrawing(object native, ISourceOutput source, ID2D1Image image, bool applyItemTransform)
        {
            EffectedSourceInputConnection? owner;
            lock (connectionGate)
            {
                owner = current;
            }

            return owner?.finalInput?.Invoke(native, source, image, applyItemTransform) ?? image;
        }
        private static Exception? OutputDisposed(object __instance, bool disposing, Exception? __exception)
        {
            if (!disposing)
            {
                return __exception;
            }

            EffectedSourceInputConnection? owner;
            lock (connectionGate)
            {
                owner = current;
            }

            try
            {
                owner?.nativeDisposed?.Invoke(__instance);
            }
            catch (Exception error) { return __exception is null ? error : new AggregateException(__exception, error); }
            return __exception;
        }
        private static MethodInfo CreatePrefix(MethodBase originalMethod)
        {
            long exact;
            lock (connectionGate)
            {
                exact = current?.binding ?? throw new InvalidOperationException("Source input prefix has no owner.");
            }

            var method = new DynamicMethod("NativeSourceInput_" + exact, typeof(bool), [typeof(object), typeof(object[])], typeof(EffectedSourceInputConnection), true);
            method.DefineParameter(1, ParameterAttributes.None, "__instance");
            method.DefineParameter(2, ParameterAttributes.None, "__args");
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldc_I8, exact);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, typeof(EffectedSourceInputConnection).GetMethod(nameof(Dispatch), BindingFlags.Static | BindingFlags.NonPublic)!);
            il.Emit(OpCodes.Ret);
            return method;
        }
        private static bool Dispatch(long exact, object native, object[] args)
        {
            EffectedSourceInputConnection? owner;
            lock (connectionGate)
            {
                bindings.TryGetValue(exact, out owner);
            }

            if (owner is null)
            {
                throw new ObjectDisposedException(nameof(EffectedSourceInputConnection));
            }

            lock (owner.gate)
            {
                ObjectDisposedException.ThrowIf(owner.closing, owner);
                owner.calls++;
            }
            try
            {
                var input = args[2] as ISourceOutput ?? throw new ArgumentException("Native source input absent.");
                var accepted = owner.accepts(native, input);
                lock (owner.gate)
                {
                    ObjectDisposedException.ThrowIf(owner.closing, owner);
                }

                if (!accepted)
                {
                    return true;
                }

                var invoked = false;
                var open = true;
                var thread = Environment.CurrentManagedThreadId;
                NativeEffectSequence? sequence = null;
                try
                {
                    if (owner.executeObserved is not null)
                    {
                        sequence = new(args[4], () => { lock (owner.gate) { ObjectDisposedException.ThrowIf(owner.closing, owner); } }, (bool)args[5]);
                    }

                    if (sequence is null)
                    {
                        owner.execute(native, input, Original);
                    }
                    else
                    {
                        owner.executeObserved!(native, input, sequence, Original);
                    }

                    void Original(ISourceOutput replacement)
                    {
                        if (Environment.CurrentManagedThreadId != thread || !open || invoked)
                        {
                            throw new InvalidOperationException("Native source original callback escaped, repeated or changed thread.");
                        }

                        lock (owner.gate)
                        {
                            ObjectDisposedException.ThrowIf(owner.closing, owner);
                        }

                        invoked = true;
                        sequence?.RequireOriginalListCurrent();
                        var parameters = new object[args.Length + 1];
                        parameters[0] = native;
                        Array.Copy(args, 0, parameters, 1, args.Length);
                        parameters[3] = replacement;
                        var succeeded = false;
                        try
                        {
                            try
                            {
                                owner.original!.Invoke(null, parameters);
                                succeeded = true;
                            }
                            catch (TargetInvocationException error) when (error.InnerException is not null) { ExceptionDispatchInfo.Capture(error.InnerException).Throw(); }
                        }
                        finally { owner.finalCompleted?.Invoke(native, succeeded); }
                        lock (owner.gate)
                        {
                            ObjectDisposedException.ThrowIf(owner.closing, owner);
                        }

                        sequence?.RequireOriginalListCurrent();
                    }
                }
                finally { open = false; sequence?.Dispose(); }
                if (!invoked)
                {
                    throw new InvalidOperationException("Managed source input did not execute standard native Update.");
                }

                return false;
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
            catch (Exception error) { completion.TrySetException(error); }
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
