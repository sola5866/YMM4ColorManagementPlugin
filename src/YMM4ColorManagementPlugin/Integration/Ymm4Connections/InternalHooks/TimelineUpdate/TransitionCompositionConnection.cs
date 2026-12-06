using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.ExceptionServices;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.VideoEffects;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Effects;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate
{
    internal interface INativeTransitionBranchScope : INativeSceneCompositionScope
    {
        void UpdateEffects(EffectDescription description, IEnumerable<IVideoEffect> effects);
    }

    internal interface INativeTransitionScope : INativeRootUpdateScope
    {
        INativeTransitionBranchScope BeginBranch(object native);
        void JoinBranches();
        void BeforeSourceUpdate(ITransitionSource source);
    }

    /// <summary>ネイティブのトランジションの親・分岐の呼び出しを対象に接続します。
    /// 選択器、切り抜き、処理器、トランジションはネイティブ側が所有します。
    /// 呼び出し側は同じルートのパイプライン処理と描画側のコピーを借り、フレーム表は既存の所有者に委ねます。</summary>
    internal sealed class TransitionCompositionConnection(
        Func<object, TimelineItemSourceDescription, INativeRootUpdateScope?> beginParent,
        Action requireCurrent) : IDisposable
    {
        private static readonly object nativeGate = new(); private static TransitionCompositionConnection? active;
        private readonly object gate = new(); private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.Transition");
        // 入れ子の SDK アイテムワーカーには、外側の分岐が持つ権限を引き継がせない。
        private readonly ThreadLocal<Invocation?> current = new();
        private readonly ThreadLocal<INativeTransitionScope?> branchParent = new();
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<(MethodBase Target, MethodInfo Callback)> patches = []; private readonly List<Exception> failures = [];
        private readonly ConditionalWeakTable<object, WorkingColorNotice> colorNotices = new();
        private bool closing, installing, unpatched; private int calls;
        private MethodInfo read = null!, runEffects = null!;
        internal Task CpuClosure => completion.Task;
        internal EffectFactoryConnection? EffectFactories { get; init; }
        internal bool HasUnmanagedCall => current.Value is { Scope: null };
        internal static readonly Type ParentType = typeof(Project).Assembly.GetType("YukkuriMovieMaker.Player.Video.Items.TransitionSource", true)!;
        internal static readonly Type BranchType = ParentType.GetNestedType("EffectedTimelineSource", BindingFlags.NonPublic)!;
        private static FieldInfo Field(Type type, string name, Type expected)
        {
            var field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            return field is { IsPrivate: true, IsStatic: false } && field.FieldType == expected ? field : throw new NotSupportedException("Native Transition field differs: " + name);
        }
        private static readonly FieldInfo item = Field(ParentType, "transitionItem", typeof(TransitionItem));
        private static readonly FieldInfo before = Field(ParentType, "effectedBeforeTimelineSource", BranchType), after = Field(ParentType, "effectedAfterTimelineSource", BranchType);
        private static readonly FieldInfo parentOutput = Field(ParentType, "output", typeof(ISourceOutput)), currentOutput = Field(ParentType, "currentOutput", typeof(ID2D1Image));
        private static readonly FieldInfo transition = Field(ParentType, "source", typeof(ITransitionSource));
        private static readonly MethodInfo updateSource = typeof(ITransitionSource).GetMethod(nameof(ITransitionSource.Update),
            [typeof(TimelineItemSourceDescription)]) ?? throw new NotSupportedException("Native transition source Update is unavailable.");
        internal static readonly FieldInfo Child = Field(BranchType, "timelineSource", TimelineRootUpdateConnection.ResolveTargets().Update.DeclaringType!);
        private static readonly FieldInfo graphics = Field(BranchType, "devices", typeof(IGraphicsDevicesAndContext)), crop = Field(BranchType, "cropOutput", typeof(ID2D1Image));
        private static readonly FieldInfo cropEffect = Field(BranchType, "cropEffect", typeof(Vortice.Direct2D1.Effects.Crop));
        private static readonly FieldInfo processors = Field(BranchType, "effectAndProcessors", typeof(List<(IVideoEffect, IVideoEffectProcessor)>));
        private static readonly FieldInfo drawing = Field(BranchType, "drawingEffect", typeof(YukkuriMovieMaker.Player.Video.Effects.DrawingEffect));
        internal static TransitionItem ObserveItem(object native) => (TransitionItem)item.GetValue(native)!;
        internal static object ObserveBefore(object native) => before.GetValue(native)!;
        internal static object ObserveAfter(object native) => after.GetValue(native)!;
        internal static IGraphicsDevicesAndContext ObserveGraphics(object native) => (IGraphicsDevicesAndContext)graphics.GetValue(native)!;
        internal static ID2D1Image ObserveCrop(object native) => (ID2D1Image)crop.GetValue(native)!;
        internal static IVideoEffectProcessor ObserveDrawing(object native) => (IVideoEffectProcessor)drawing.GetValue(native)!;
        internal static List<(IVideoEffect Effect, IVideoEffectProcessor Processor)> ObserveProcessors(object native) => (List<(IVideoEffect, IVideoEffectProcessor)>)processors.GetValue(native)!;
        internal static ISourceOutput ObserveOutput(object native) => (ISourceOutput)(parentOutput.GetValue(native) ?? throw new InvalidOperationException("Native Transition output absent."));
        internal static void RequireCrop(object native, nint childImage)
        {
            var effect = (Vortice.Direct2D1.Effects.Crop)cropEffect.GetValue(native)!;
            using var input = effect.GetInput(0);
            using var output = effect.Output;
            if (input.NativePointer != childImage || output.NativePointer != ObserveCrop(native).NativePointer)
            {
                throw new InvalidOperationException("Transition crop changed its Canonical child.");
            }
        }
        internal static (System.Numerics.Vector4 Rectangle, BorderMode Border, BufferPrecision Precision, bool Cached) ObserveCropDescription(object native, nint childImage)
        {
            RequireCrop(native, childImage);
            var effect = (Vortice.Direct2D1.Effects.Crop)cropEffect.GetValue(native)!;
            return (effect.Rectangle, effect.BorderMode, effect.GetEnumValue<BufferPrecision>((int)Property.Precision), effect.Cached);
        }
        internal static void RequireOutput(object native, ISourceOutput output)
        {
            var source = transition.GetValue(native) as ITransitionSource;
            if (!ReferenceEquals(output, ObserveOutput(native)) || currentOutput.GetValue(native) is not ID2D1Image image || image.NativePointer == 0
                || output.Output.NativePointer != image.NativePointer || source?.Output.NativePointer != image.NativePointer)
            {
                throw new InvalidOperationException("Transition completed graph changed.");
            }
        }

        private sealed class WorkingColorNotice
        {
            internal RgbColorDescription? Color;
            internal double PlacementWhiteNits;
        }

        internal void NotifyWorkingColor(object source, RgbColorDescription color, double placementWhiteNits)
        {
            var notice = colorNotices.GetValue(source, static selected =>
            {
                PluginApiContract.RequireCompatibleAssembly(selected.GetType());
                return new WorkingColorNotice();
            });
            lock (notice)
            {
                if (notice.Color is { } previous && notice.PlacementWhiteNits == placementWhiteNits &&
                    (ReferenceEquals(previous, color) ||
                        previous.Encoding.Equals(color.Encoding) && previous.Pixels == color.Pixels && previous.Semantics == color.Semantics))
                {
                    return;
                }

                if (source is IColorTransitionSource typed)
                {
                    var space = PublicRgbDescription.TryDescribe(color)
                        ?? throw new InvalidOperationException("The transition working color cannot be represented as public RGB.");
                    typed.SetWorkingColorSpace(new(space, placementWhiteNits));
                }
                else
                {
                    ((IColorManagedTransitionSource)source).SetWorkingColor(
                        color.Resolved ?? throw new InvalidOperationException("Transition working color was not resolved."), placementWhiteNits);
                }
                notice.Color = color;
                notice.PlacementWhiteNits = placementWhiteNits;
            }
        }
        internal static (MethodInfo Parent, MethodInfo Branch) ResolveTargets()
        {
            _ = TimelineRootUpdateConnection.ResolveTargets();
            var parent = ParentType.GetMethod("Update", [typeof(TimelineItemSourceDescription)])!;
            var branch = BranchType.GetMethod("Update", [typeof(TimelineItemSourceDescription), typeof(IEnumerable<IVideoEffect>)])!;
            if (parent is null || branch is null || parent.ReturnType != typeof(void) || branch.ReturnType != typeof(void))
            {
                throw new NotSupportedException("Native Transition signatures differ.");
            }

            ValidateBranch(PatchProcessor.GetOriginalInstructions(branch).ToArray());
            return (parent, branch);
        }
        internal void Install()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                installing = true;
            }
            try
            {
                var targets = ResolveTargets();
                lock (nativeGate)
                {
                    if (active is not null || new[] { targets.Parent, targets.Branch }.Any(target => Harmony.GetPatchInfo(target)?.Owners.Count > 0))
                    {
                        throw new NotSupportedException("Foreign native Transition hook.");
                    }

                    active = this;
                }
                var callbacks = Callbacks();
                read = callbacks.GetMethod("Read")!;
                runEffects = callbacks.GetMethod("RunEffects")!;
                Patch(targets.Parent, callbacks.GetMethod("ParentPrefix")!, "prefix");
                Patch(targets.Parent, callbacks.GetMethod("Finalizer")!, "finalizer");
                Patch(targets.Parent, Method(nameof(RewriteParent)), "transpiler");
                Patch(targets.Branch, callbacks.GetMethod("BranchPrefix")!, "prefix");
                Patch(targets.Branch, callbacks.GetMethod("Finalizer")!, "finalizer");
                Patch(targets.Branch, Method(nameof(RewriteBranch)), "transpiler");
            }
            catch (Exception error) { lock (gate) { closing = true; failures.Add(error); } throw; }
            finally { lock (gate) { installing = false; } StartClose(); }
        }
        private static MethodInfo Method(string name) => typeof(TransitionCompositionConnection).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!;
        private void Patch(MethodBase target, MethodInfo callback, string kind)
        {
            patches.Add((target, callback));
            if (kind == "prefix")
            {
                harmony.Patch(target, prefix: new(callback));
            }
            else if (kind == "finalizer")
            {
                harmony.Patch(target, finalizer: new(callback));
            }
            else
            {
                harmony.Patch(target, transpiler: new(callback));
            }
        }
        private Type Callbacks()
        {
            var type = AssemblyBuilder.DefineDynamicAssembly(new("TransitionCallbacks_" + Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.RunAndCollect).DefineDynamicModule("Callbacks").DefineType("Callbacks", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            var begin = typeof(Func<object, object[], bool, object>);
            var finish = typeof(Func<object, Exception, Exception>);
            var readType = typeof(Func<IDrawable, ID2D1Image>);
            var beginField = type.DefineField("Begin", begin, FieldAttributes.Public | FieldAttributes.Static);
            var endField = type.DefineField("End", finish, FieldAttributes.Public | FieldAttributes.Static);
            var readField = type.DefineField("ReadCallback", readType, FieldAttributes.Public | FieldAttributes.Static);
            var effectsType = typeof(Action<object, EffectDescription, IEnumerable<IVideoEffect>>);
            var effectField = type.DefineField("Effects", effectsType, FieldAttributes.Public | FieldAttributes.Static);
            foreach (var branch in new[] { false, true })
            {
                var method = type.DefineMethod(branch ? "BranchPrefix" : "ParentPrefix", MethodAttributes.Public | MethodAttributes.Static, typeof(void), [typeof(object), typeof(object[]), typeof(object).MakeByRefType()]);
                method.DefineParameter(1, ParameterAttributes.None, "__instance");
                method.DefineParameter(2, ParameterAttributes.None, "__args");
                method.DefineParameter(3, ParameterAttributes.None, "__state");
                var il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldsfld, beginField);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(branch ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Callvirt, begin.GetMethod("Invoke")!);
                il.Emit(OpCodes.Stind_Ref);
                il.Emit(OpCodes.Ret);
            }
            var final = type.DefineMethod("Finalizer", MethodAttributes.Public | MethodAttributes.Static, typeof(Exception), [typeof(object), typeof(Exception)]);
            final.DefineParameter(1, ParameterAttributes.None, "__state");
            final.DefineParameter(2, ParameterAttributes.None, "__exception");
            var body = final.GetILGenerator();
            body.Emit(OpCodes.Ldsfld, endField);
            body.Emit(OpCodes.Ldarg_0);
            body.Emit(OpCodes.Ldarg_1);
            body.Emit(OpCodes.Callvirt, finish.GetMethod("Invoke")!);
            body.Emit(OpCodes.Ret);
            var getter = type.DefineMethod("Read", MethodAttributes.Public | MethodAttributes.Static, typeof(ID2D1Image), [typeof(IDrawable)]);
            body = getter.GetILGenerator();
            body.Emit(OpCodes.Ldsfld, readField);
            body.Emit(OpCodes.Ldarg_0);
            body.Emit(OpCodes.Callvirt, readType.GetMethod("Invoke")!);
            body.Emit(OpCodes.Ret);
            var effect = type.DefineMethod("RunEffects", MethodAttributes.Public | MethodAttributes.Static, typeof(void), [typeof(object), typeof(EffectDescription), typeof(IEnumerable<IVideoEffect>)]);
            body = effect.GetILGenerator();
            body.Emit(OpCodes.Ldsfld, effectField);
            body.Emit(OpCodes.Ldarg_0);
            body.Emit(OpCodes.Ldarg_1);
            body.Emit(OpCodes.Ldarg_2);
            body.Emit(OpCodes.Callvirt, effectsType.GetMethod("Invoke")!);
            body.Emit(OpCodes.Ret);
            var result = type.CreateType()!;
            result.GetField("Begin")!.SetValue(null, new Func<object, object[], bool, object>(Begin));
            result.GetField("End")!.SetValue(null, new Func<object?, Exception?, Exception?>((state, error) => (state as Invocation)?.Finish(error) ?? error));
            result.GetField("ReadCallback")!.SetValue(null, new Func<IDrawable, ID2D1Image>(child => current.Value?.Scope is INativeTransitionBranchScope branch ? branch.ReadChild(child) : child.Output));
            result.GetField("Effects")!.SetValue(null, new Action<object, EffectDescription, IEnumerable<IVideoEffect>>((native, description, effects) =>
            {
                var state = current.Value;
                if (state?.Scope is not INativeTransitionBranchScope branch || !ReferenceEquals(state.Native, native))
                {
                    throw new InvalidOperationException("Transition committed loop has no exact branch.");
                }

                Check();
                branch.UpdateEffects(description, effects);
                Check();
            }));
            return result;
        }
        private Invocation Begin(object native, object[] args, bool branch)
        {
            var previous = current.Value;
            if (previous?.Scope is not null && previous.Thread != Environment.CurrentManagedThreadId)
            {
                throw new InvalidOperationException("Transition managed branch crossed threads.");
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
                if (branch)
                {
                    var parent = branchParent.Value;
                    // コールバック直下の一度だけ使う。分岐の中から始まった別の標準処理へ渡さない。
                    branchParent.Value = null;
                    state.Scope = parent?.BeginBranch(native);
                }
                else
                {
                    state.Scope = beginParent(native, (TimelineItemSourceDescription)args[0]);
                }
                return state;
            }
            catch (Exception error) { ExceptionDispatchInfo.Capture(state.Finish(error)!).Throw(); throw; }
        }
        private void Check()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
            }

            if (current.Value is not { Scope: not null } state || state.Thread != Environment.CurrentManagedThreadId)
            {
                throw new InvalidOperationException("Transition root scope escaped.");
            }

            requireCurrent();
        }
        private static TransitionCompositionConnection Active()
        {
            lock (nativeGate)
            {
                return active ?? throw new ObjectDisposedException(nameof(TransitionCompositionConnection));
            }
        }

        private static bool IsManaged(object native)
            => Active().current.Value is { Scope: not null } state && ReferenceEquals(state.Native, native);

        private static Action<T> WrapBranches<T>(Action<T> callback) => Active().WrapBranchCallback(callback);

        private Action<T> WrapBranchCallback<T>(Action<T> callback)
        {
            if (current.Value?.Scope is not INativeTransitionScope parent)
            {
                return callback;
            }

            Check();
            return value =>
            {
                var previous = branchParent.Value;
                branchParent.Value = parent;
                try { callback(value); }
                finally { branchParent.Value = previous; }
            };
        }

        private static void JoinBranches()
        {
            var owner = Active();
            if (owner.current.Value?.Scope is INativeTransitionScope parent)
            {
                owner.Check();
                parent.JoinBranches();
            }
        }

        private static void UpdateSelectedSource(ITransitionSource source, TimelineItemSourceDescription description)
        {
            if (source is IColorTransitionSource or IColorManagedTransitionSource)
            {
                TransitionCompositionConnection owner;
                lock (nativeGate)
                {
                    owner = active ?? throw new ObjectDisposedException(nameof(TransitionCompositionConnection));
                }

                if (owner.current.Value?.Scope is INativeTransitionScope scope)
                {
                    owner.Check();
                    scope.BeforeSourceUpdate(source);
                    owner.Check();
                }
            }
            source.Update(description);
        }

        private static IEnumerable<CodeInstruction> RewriteParent(IEnumerable<CodeInstruction> instructions)
        {
            var codes = instructions.Select(c => new CodeInstruction(c)).ToList();
            var matches = codes.Select((code, index) => (code, index)).Where(p => p.code.operand is MethodInfo m && m.DeclaringType == typeof(Parallel) && m.Name == "ForEach").ToArray();
            if (matches is not [var match] || ((MethodInfo)match.code.operand).GetParameters().Length != 2 || codes[match.index + 1].opcode != OpCodes.Pop)
            {
                throw new NotSupportedException("Native Transition branch loop differs.");
            }

            var sourceUpdates = codes.Select((code, index) => (code, index)).Where(pair => pair.code.Calls(updateSource)).ToArray();
            if (sourceUpdates is not [var selected] || selected.index <= match.index + 1)
            {
                throw new NotSupportedException("Native Transition source Update does not follow its branches.");
            }

            selected.code.opcode = OpCodes.Call;
            selected.code.operand = Method(nameof(UpdateSelectedSource));
            var nativeLoop = (MethodInfo)match.code.operand;
            var itemType = nativeLoop.GetGenericArguments().Single();
            var parameters = nativeLoop.GetParameters();
            if (parameters[0].ParameterType != typeof(IEnumerable<>).MakeGenericType(itemType)
                || parameters[1].ParameterType != typeof(Action<>).MakeGenericType(itemType))
            {
                throw new NotSupportedException("Native Transition branch callback differs.");
            }

            // 標準の項目、Parallel.ForEach と合流を維持し、各コールバックにだけカラーマネジメントの受付を渡す。
            var wrap = new CodeInstruction(OpCodes.Call, Method(nameof(WrapBranches)).MakeGenericMethod(itemType));
            wrap.labels.AddRange(match.code.labels);
            match.code.labels.Clear();
            codes.Insert(match.index, wrap);
            codes.Insert(match.index + 3, new(OpCodes.Call, Method(nameof(JoinBranches))));
            return codes;
        }
        private static void ValidateBranch(IReadOnlyList<CodeInstruction> code)
        {
            if (code.Count != 249 || code[131].opcode != OpCodes.Ldc_I4_0 || code[181].opcode != OpCodes.Ldarg_1 || code[210].opcode != OpCodes.Ldarg_0 || code[242].opcode != OpCodes.Ldarg_0
                || code[143].operand is not MethodInfo output || output.Name != "get_Output" || !Equals(code[175].operand, output) || code[219].operand is not MethodInfo update || update.Name != "Update"
                || new[] { 131, 181, 210, 242 }.Any(i => code[i].blocks.Count != 0))
            {
                throw new NotSupportedException("Native Transition branch effect body differs.");
            }
        }
        private static IEnumerable<CodeInstruction> RewriteBranch(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
            => RewriteBranchInstructions(instructions, generator).Cast<CodeInstruction>();

        // YMM4 の型列挙が終わってから、Harmony が型付きの命令列を列挙する。
        private static System.Collections.IEnumerable RewriteBranchInstructions(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var codes = instructions.Select(c => new CodeInstruction(c)).ToArray();
            ValidateBranch(codes);
            MethodInfo read, run;
            lock (nativeGate)
            {
                read = active!.read;
                run = active.runEffects;
                active.EffectFactories?.RewriteNativeCall(codes);
            }
            var description = generator.DefineLabel();
            codes[181].labels.Add(description);
            var done = generator.DefineLabel();
            codes[242].labels.Add(done);
            var childGetter = Child.FieldType.GetProperty("Output")!.GetMethod!;
            var reads = 0;
            for (var i = 0; i < codes.Length; i++)
            {
                if (i is 131 or 210)
                {
                    var stock = generator.DefineLabel();
                    var first = new CodeInstruction(OpCodes.Ldarg_0);
                    first.labels.AddRange(codes[i].labels);
                    codes[i].labels.Clear();
                    yield return first;
                    yield return new CodeInstruction(OpCodes.Call, Method(nameof(IsManaged)));
                    yield return new CodeInstruction(OpCodes.Brfalse, stock);
                    if (i == 131)
                    {
                        yield return new CodeInstruction(OpCodes.Br, description);
                    }
                    else
                    {
                        yield return new CodeInstruction(OpCodes.Ldarg_0);
                        yield return new CodeInstruction(OpCodes.Ldloc_1);
                        yield return new CodeInstruction(OpCodes.Ldarg_2);
                        yield return new CodeInstruction(OpCodes.Call, run);
                        yield return new CodeInstruction(OpCodes.Br, done);
                    }
                    codes[i].labels.Add(stock);
                }
                if (Equals(codes[i].operand, childGetter))
                {
                    codes[i].opcode = OpCodes.Call;
                    codes[i].operand = read;
                    reads++;
                }
                yield return codes[i];
            }
            if (reads != 1)
            {
                throw new NotSupportedException("Native Transition child Output differs.");
            }
        }
        private sealed class Invocation(TransitionCompositionConnection owner, object native, Invocation? previous)
        {
            internal object Native => native; internal readonly int Thread = Environment.CurrentManagedThreadId; internal IDisposable? Scope; private bool closed;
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
                        throw new InvalidOperationException("Transition return changed its callback.");
                    }

                    if (original is null)
                    {
                        try
                        {
                            lock (owner.gate)
                            {
                                ObjectDisposedException.ThrowIf(owner.closing, owner);
                            }

                            if (Scope is INativeRootUpdateScope parent)
                            {
                                parent.Complete();
                            }
                            else if (Scope is INativeSceneCompositionScope branch)
                            {
                                branch.Complete();
                            }
                        }
                        catch (Exception error) { errors.Add(error); }
                    }

                    if (errors.Count != 0)
                    {
                        try
                        {
                            if (Scope is INativeRootUpdateScope parent)
                            {
                                parent.Fault(errors[0]);
                            }
                            else if (Scope is INativeSceneCompositionScope branch)
                            {
                                branch.Fault(errors[0]);
                            }
                        }
                        catch (Exception error)
                        {
                            errors.Add(error);
                            lock (owner.gate)
                            {
                                owner.failures.Add(error);
                            }
                        }
                    }

                    try
                    {
                        Scope?.Dispose();
                    }
                    catch (Exception error)
                    {
                        errors.Add(error);
                        lock (owner.gate)
                        {
                            owner.failures.Add(error);
                        }
                    }
                }
                catch (Exception error)
                {
                    errors.Add(error);
                    lock (owner.gate)
                    {
                        owner.failures.Add(error);
                    }
                }
                finally { owner.current.Value = previous; lock (owner.gate) { owner.calls--; } owner.StartClose(); }
                return errors.Count switch
                {
                    0 => null,
                    1 => errors[0],
                    _ => new AggregateException("Transition native callback and return failed.", errors)
                };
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
                if (!closing || installing || unpatched || calls != 0)
                {
                    return;
                }

                unpatched = true;
            }
            try
            {
                foreach (var patch in patches)
                {
                    harmony.Unpatch(patch.Target, patch.Callback);
                }
            }
            catch (Exception error)
            {
                lock (gate)
                {
                    failures.Add(error);
                }
            }
            lock (gate)
            {
                if (failures.Count != 0)
                {
                    completion.TrySetException(new AggregateException(failures));
                }
                else
                {
                    lock (nativeGate)
                    {
                        if (ReferenceEquals(active, this))
                        {
                            active = null;
                        }
                    }

                    completion.TrySetResult();
                }
            }
        }
        public void Dispose() => Close();
    }
}
