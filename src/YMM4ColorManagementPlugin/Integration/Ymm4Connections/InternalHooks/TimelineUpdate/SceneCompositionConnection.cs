using YMM4ColorManagementPlugin.PluginApi.Frames;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using HarmonyLib;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate
{
    internal interface INativeSceneCompositionScope : IDisposable
    {
        ID2D1Image ReadChild(IDrawable child);
        void Complete();
        void Fault(Exception cause);
    }

    /// <summary>SceneSource の Update と、そこで子の Output を読む二つの箇所に接続します。
    /// コールバックは導入ごとに固定し、同じ宣言型でスコープ状態を共有します。</summary>
    internal sealed class SceneCompositionConnection(Func<object, TimelineItemSourceDescription, INativeSceneCompositionScope?> begin, bool composite = false) : IDisposable
    {
        private static readonly object nativeGate = new(); private static readonly Dictionary<MethodBase, SceneCompositionConnection> active = []; private static long nextCallbacks;
        private readonly object gate = new(); private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.SceneComposition" + (composite ? ".Composite" : ".Scene"));
        private readonly bool isComposite = composite;
        // SDK は ExecutionContext を継承したワーカーで、入れ子のアイテムループを始める場合がある。
        // コールバックの権限は、その呼び出しを実行するスレッドにだけ属する。
        private readonly ThreadLocal<Invocation?> current = new(); private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Invocation> failed = []; private bool installing, installed, claimed, closing, closeStarted, unpatched; private int calls;
        private MethodInfo read = null!;
        internal Task CpuClosure => completion.Task;
        internal bool HasUnmanagedCall => current.Value is { Scope: null };
        private static readonly Type nativeType = typeof(Project).Assembly.GetType("YukkuriMovieMaker.Player.Video.Items.SceneSource", true)!;
        internal static readonly FieldInfo ChildSource = Field("sceneSource", typeof(ITimelineSource));
        internal static readonly FieldInfo SelectedSceneId = Field("sceneId", typeof(Guid));
        private static readonly FieldInfo item = Field("sceneItem", typeof(SceneItem)), graphics = Field("devices", typeof(IGraphicsDevicesAndContext)), disposed = Field("disposedValue", typeof(bool));
        private static readonly FieldInfo produced = Field("output", typeof(Project).Assembly.GetType("YukkuriMovieMaker.Player.Video.SourceOutput", true)!);
        private static readonly FieldInfo emptyBitmap = Field("emptyBitmap", typeof(ID2D1Bitmap1)), emptyOutput = Field("emptyOutput", produced.FieldType);
        private static readonly MethodInfo output = typeof(IDrawable).GetProperty("Output")!.GetMethod!;
        private static readonly Type compositeType = typeof(Project).Assembly.GetType("YukkuriMovieMaker.Player.Video.Items.CompositeSource", true)!;
        internal static readonly FieldInfo CompositeChild = compositeType.GetField("source", BindingFlags.Instance | BindingFlags.NonPublic)!;
        private static readonly FieldInfo compositeItem = compositeType.GetField("item", BindingFlags.Instance | BindingFlags.NonPublic)!;
        private static readonly FieldInfo compositeGraphics = compositeType.GetField("devices", BindingFlags.Instance | BindingFlags.NonPublic)!;
        private static readonly FieldInfo compositeOutput = compositeType.GetField("output", BindingFlags.Instance | BindingFlags.NonPublic)!;
        private static readonly FieldInfo compositeEffect = compositeType.GetField("effect", BindingFlags.Instance | BindingFlags.NonPublic)!;
        private static readonly FieldInfo compositeEffectOutput = compositeType.GetField("effectOutput", BindingFlags.Instance | BindingFlags.NonPublic)!;
        private static readonly MethodInfo compositeGetter = TimelineRootUpdateConnection.ResolveTargets().Update.DeclaringType!.GetProperty("Output")!.GetMethod!;
        private static FieldInfo Field(string name, Type type)
        {
            var field = nativeType.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            return field is { IsPrivate: true } && field.FieldType == type ? field : throw new NotSupportedException("Native Scene field differs: " + name);
        }
        internal static MethodInfo ResolveTarget(bool composite = false)
        {
            var method = (composite ? compositeType : nativeType).GetMethod("Update", BindingFlags.Public | BindingFlags.Instance, null, [typeof(TimelineItemSourceDescription)], null);
            if (composite && (CompositeChild.FieldType != compositeGetter.DeclaringType || compositeItem.FieldType != typeof(GroupItem) || compositeGraphics.FieldType != typeof(IGraphicsDevicesAndContext)
                || compositeOutput.FieldType != typeof(ISourceOutput) || compositeEffect.FieldType != typeof(Vortice.Direct2D1.Effects.AffineTransform2D) || compositeEffectOutput.FieldType != typeof(ID2D1Image)))
            {
                throw new NotSupportedException("Composite native fields differ.");
            }

            if (method is null || method.ReturnType != typeof(void) || PatchProcessor.GetCurrentInstructions(method).Count(i => i.opcode == OpCodes.Callvirt && Equals(i.operand, composite ? compositeGetter : output)) != 2)
            {
                throw new NotSupportedException("Native Scene Update/Output sites differ.");
            }

            return method;
        }
        internal static SceneItem ObserveItem(object native)
        {
            if (!nativeType.IsInstanceOfType(native) || (bool)disposed.GetValue(native)!)
            {
                throw new InvalidOperationException("Native Scene source is unknown or closed.");
            }

            return (SceneItem)item.GetValue(native)!;
        }
        internal static IGraphicsDevicesAndContext ObserveGraphics(object native) => (IGraphicsDevicesAndContext)graphics.GetValue(native)!;
        internal static GroupItem ObserveCompositeItem(object native)
        {
            if (!compositeType.IsInstanceOfType(native))
            {
                throw new InvalidOperationException("Native composite source differs.");
            }

            return (GroupItem)compositeItem.GetValue(native)!;
        }
        internal static IGraphicsDevicesAndContext ObserveCompositeGraphics(object native) => (IGraphicsDevicesAndContext)compositeGraphics.GetValue(native)!;
        internal static ISourceOutput ObserveCompositeOutput(object native) => (ISourceOutput)(compositeOutput.GetValue(native) ?? throw new InvalidOperationException("Composite output absent."));
        internal static void RequireCompositeGraph(object native, nint expectedInput, ISourceOutput actual)
        {
            if (!ReferenceEquals(ObserveCompositeOutput(native), actual) || compositeEffect.GetValue(native) is not Vortice.Direct2D1.Effects.AffineTransform2D effect
                || compositeEffectOutput.GetValue(native) is not ID2D1Image image || image.NativePointer == 0 || actual.Output.NativePointer != image.NativePointer)
            {
                throw new InvalidOperationException("Composite completed graph changed.");
            }

            using var input = effect.GetInput(0);
            using var output = effect.Output;
            if (input.NativePointer != expectedInput || output.NativePointer != image.NativePointer)
            {
                throw new InvalidOperationException("Composite affine graph does not use its exact Canonical child copy.");
            }
        }
        internal static ISourceOutput ObserveOutput(object native)
        {
            if (!nativeType.IsInstanceOfType(native))
            {
                throw new InvalidOperationException("Native Scene source differs.");
            }

            return produced.GetValue(native) as ISourceOutput ?? throw new InvalidOperationException("Native Scene output absent.");
        }
        // 調査済みのネイティブコンストラクターは、ゼロの 4 バイトから不変の 1×1 ビットマップを作る。
        // ID を解決できないという理由だけで、出力が空だとは判定しない。
        internal static ISourceOutput ObserveEmptyOutput(object native)
        {
            if (!nativeType.IsInstanceOfType(native) || ChildSource.GetValue(native) is not null || produced.GetValue(native) is not null ||
                emptyOutput.GetValue(native) is not ISourceOutput output || emptyBitmap.GetValue(native) is not ID2D1Bitmap1 bitmap ||
                !ReferenceEquals(output.Output, bitmap) || bitmap.NativePointer == 0 || bitmap.PixelSize.Width != 1 || bitmap.PixelSize.Height != 1 ||
                bitmap.PixelFormat.Format != Vortice.DXGI.Format.B8G8R8A8_UNorm || bitmap.PixelFormat.AlphaMode != Vortice.DCommon.AlphaMode.Premultiplied)
            {
                throw new InvalidOperationException("Native Scene empty output provenance changed.");
            }

            return output;
        }
        internal void Install()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (installing || installed)
                {
                    throw new InvalidOperationException("Scene composition already active.");
                }

                installing = true;
            }
            try
            {
                var target = ResolveTarget(isComposite);
                MethodInfo prefix, finalizer;
                lock (nativeGate)
                {
                    if (active.ContainsKey(target) || Harmony.GetPatchInfo(target)?.Owners.Count > 0)
                    {
                        throw new NotSupportedException("Foreign Scene composition patch.");
                    }

                    active.Add(target, this);
                    claimed = true;
                    (prefix, finalizer, read) = Callbacks(checked(++nextCallbacks));
                }
                harmony.Patch(target, prefix: new HarmonyMethod(prefix), transpiler: new HarmonyMethod(typeof(SceneCompositionConnection), nameof(Transpile)), finalizer: new HarmonyMethod(finalizer));
                lock (gate)
                {
                    installed = true;
                    ObjectDisposedException.ThrowIf(closing, this);
                }
            }
            catch { lock (gate) { closing = true; } throw; }
            finally { lock (gate) { installing = false; } StartClose(); }
        }
        private (MethodInfo, MethodInfo, MethodInfo) Callbacks(long id)
        {
            var assembly = AssemblyBuilder.DefineDynamicAssembly(new("NativeSceneCallbacks_" + id), AssemblyBuilderAccess.RunAndCollect);
            var type = assembly.DefineDynamicModule("Callbacks").DefineType("Callbacks", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            var beginType = typeof(Func<object, TimelineItemSourceDescription, object>);
            var endType = typeof(Func<object, Exception, Exception>);
            var readType = typeof(Func<IDrawable, ID2D1Image>);
            var bf = type.DefineField("Begin", beginType, FieldAttributes.Public | FieldAttributes.Static);
            var ef = type.DefineField("End", endType, FieldAttributes.Public | FieldAttributes.Static);
            var rf = type.DefineField("Read", readType, FieldAttributes.Public | FieldAttributes.Static);
            var prefix = type.DefineMethod("Prefix", MethodAttributes.Public | MethodAttributes.Static, typeof(void), [typeof(object), typeof(TimelineItemSourceDescription), typeof(object).MakeByRefType()]);
            prefix.DefineParameter(1, ParameterAttributes.None, "__instance");
            prefix.DefineParameter(2, ParameterAttributes.None, "__0");
            prefix.DefineParameter(3, ParameterAttributes.None, "__state");
            var il = prefix.GetILGenerator();
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldsfld, bf);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, beginType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Stind_Ref);
            il.Emit(OpCodes.Ret);
            var final = type.DefineMethod("Finalizer", MethodAttributes.Public | MethodAttributes.Static, typeof(Exception), [typeof(object), typeof(Exception)]);
            final.DefineParameter(1, ParameterAttributes.None, "__state");
            final.DefineParameter(2, ParameterAttributes.None, "__exception");
            il = final.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, ef);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, endType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Ret);
            var getter = type.DefineMethod("ReadOutput", MethodAttributes.Public | MethodAttributes.Static, typeof(ID2D1Image), [typeof(IDrawable)]);
            il = getter.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, rf);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, readType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Ret);
            var result = type.CreateType()!;
            result.GetField("Begin")!.SetValue(null, new Func<object, TimelineItemSourceDescription, object>(Begin));
            result.GetField("End")!.SetValue(null, new Func<object?, Exception?, Exception?>((state, error) => ((Invocation?)state)?.Finish(error) ?? error));
            result.GetField("Read")!.SetValue(null, new Func<IDrawable, ID2D1Image>(Read));
            return (result.GetMethod("Prefix")!, result.GetMethod("Finalizer")!, result.GetMethod("ReadOutput")!);
        }
        private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> input, MethodBase original)
            => RewriteInstructions(input, original).Cast<CodeInstruction>();

        // YMM4 の型列挙時に、イテレーターの実装インターフェイスから Harmony を要求しない。
        private static System.Collections.IEnumerable RewriteInstructions(IEnumerable<CodeInstruction> input, MethodBase original)
        {
            MethodInfo read;
            MethodInfo getter;
            lock (nativeGate)
            {
                var owner = active.GetValueOrDefault(original) ?? throw new InvalidOperationException("Scene transpiler owner absent.");
                read = owner.read;
                getter = owner.isComposite ? compositeGetter : output;
            }
            var count = 0;
            foreach (var instruction in input)
            {
                if (instruction.opcode == OpCodes.Callvirt && Equals(instruction.operand, getter))
                {
                    count++;
                    yield return new CodeInstruction(instruction)
                    {
                        opcode = OpCodes.Call,
                        operand = read
                    };
                }
                else
                {
                    yield return instruction;
                }
            }
            if (count != 2)
            {
                throw new NotSupportedException("Scene child Output sites are not exact.");
            }
        }
        private Invocation Begin(object native, TimelineItemSourceDescription description)
        {
            var previous = current.Value;
            for (var prior = previous; prior is not null; prior = prior.Previous)
            {
                if (ReferenceEquals(prior.Native, native) || prior.Thread != Environment.CurrentManagedThreadId)
                {
                    throw new InvalidOperationException("Native Scene composition reentered or flowed across threads.");
                }
            }

            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                calls++;
            }
            var state = new Invocation(this, native, previous);
            current.Value = state;
            try
            {
                state.Scope = begin(native, description);
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closing, this);
                }

                return state;
            }
            catch (Exception primary) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(state.Finish(primary)!).Throw(); throw; }
        }
        private ID2D1Image Read(IDrawable child)
        {
            var scope = current.Value ?? throw new InvalidOperationException("Native Scene Output escaped its invocation.");
            if (scope.Thread != Environment.CurrentManagedThreadId)
            {
                throw new InvalidOperationException("Scene child Output changed thread.");
            }

            return scope.Scope is null ? child.Output : scope.Scope.ReadChild(child);
        }
        private sealed class Invocation(SceneCompositionConnection owner, object native, Invocation? previous)
        {
            internal readonly object Native = native; internal readonly Invocation? Previous = previous; internal readonly int Thread = Environment.CurrentManagedThreadId;
            internal INativeSceneCompositionScope? Scope; private bool closed;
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
                    if (Thread != Environment.CurrentManagedThreadId || !ReferenceEquals(owner.current.Value, this))
                    {
                        CleanupFailure(new InvalidOperationException("Native Scene finalizer changed its thread/scope."));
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
                        catch (Exception error) { CleanupFailure(error); }
                    }

                    try
                    {
                        Scope?.Dispose();
                    }
                    catch (Exception error) { CleanupFailure(error); }
                }
                finally { if (Thread == Environment.CurrentManagedThreadId && ReferenceEquals(owner.current.Value, this)) { owner.current.Value = Previous; } lock (owner.gate) { owner.calls--; owner.CompleteIfDrained(); } owner.StartClose(); }
                return errors.Count > 1 ? new AggregateException("Native Scene update and scope return failed.", errors) : errors.FirstOrDefault();
                void CleanupFailure(Exception error)
                {
                    errors.Add(error);
                    lock (owner.gate)
                    {
                        owner.failed.Add(this);
                        owner.closing = true;
                        owner.completion.TrySetException(new AggregateException(errors));
                    }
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
            if (!closing || !unpatched || calls != 0 || completion.Task.IsFaulted)
            {
                return;
            }

            lock (nativeGate)
            {
                foreach (var pair in active.Where(pair => ReferenceEquals(pair.Value, this)).ToArray())
                {
                    active.Remove(pair.Key);
                }
            }
            completion.TrySetResult();
        }
        public void Dispose() => Close();
    }
}
