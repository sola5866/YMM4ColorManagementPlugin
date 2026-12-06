using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate;
using YMM4ColorManagementPlugin.Integration.FileWriter.FrameDelivery;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.ExceptionServices;
using HarmonyLib;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Project;
using YMM4ColorManagementPlugin.ColorPipeline.Export.Execution;
using YMM4ColorManagementPlugin.Integration.Composition;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FileWriter
{
    /// <summary>ネイティブのファイルとコールバックを対応付けます。確定済みの書き出し操作はパイプラインが所有します。
    /// 標準出力への変換、借用、GPU の完了確認クエリーは描画層が担当します。</summary>
    internal sealed partial class NativeWriterConnection : IDisposable
    {
        private readonly WorkingRgbFrameDelivery frameDelivery;
        private readonly HostComposition host;
        private readonly NativeTimelineCompositionConnection generated;
        internal NativeWriterConnection(HostComposition host, NativeTimelineCompositionConnection generated)
        {
            this.host = host;
            frameDelivery = new WorkingRgbFrameDelivery(host, gate);
            this.generated = generated;
        }
        private static readonly object ownersGate = new();
        private static readonly Dictionary<long, NativeWriterConnection> owners = [];
        private static long next; private static NativeWriterConnection? active;
        private readonly object gate = new(); private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.Writer");
        private readonly List<(MethodBase Target, MethodInfo Callback)> patches = [];
        private readonly List<Exception> failures = [];
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long binding; private int calls; private bool closing, installing, unpatched;
        private MethodInfo? tail;
        internal static Action<string>? NativeDrawForTests
        {
            get; set;
        }
        internal static Action? BeforeGpuPollForTests
        {
            get; set;
        }
        private static readonly Lazy<MethodInfo> rootUpdate = new(() => TimelineRootUpdateConnection.ResolveTargets().Update);
        private static MethodInfo RootUpdate => rootUpdate.Value;
        private static readonly AsyncLocal<RenderCall?> drawing = new();
        private sealed record RenderCall(object Source, ID2D1Image Image, int Thread)
        {
            internal bool Drawing;
        }
        private static readonly Type type = typeof(Project).Assembly.GetType("YukkuriMovieMaker.VideoFileWriter.VideoFileWriter", true)!;
        private static readonly FieldInfo scene = type.GetField("scene", BindingFlags.Instance | BindingFlags.NonPublic)!;
        private static readonly FieldInfo devices = type.GetField("devicesAndContext", BindingFlags.Instance | BindingFlags.NonPublic)!;
        internal Task CpuClosure => completion.Task;
        internal static int RetainedOwnersForTests
        {
            get
            {
                lock (ownersGate)
                {
                    return owners.Count;
                }
            }
        }
        internal static (MethodInfo Create, MethodInfo Render) ResolveTargets()
        {
            var root = RootUpdate;
            var create = type.GetMethod("CreateFileAsync", [typeof(ProgressMessage), typeof(CancellationToken)]);
            var render = type.GetMethod("Render", BindingFlags.Instance | BindingFlags.NonPublic, null, [root.DeclaringType!, typeof(ID2D1Bitmap), typeof(int)], null);
            if (create is null || create.ReturnType != typeof(Task) || render is null || render.ReturnType != typeof(void)
                || scene.FieldType != typeof(Scene) || devices.FieldType != typeof(IGraphicsDevicesAndContext))
            {
                throw new NotSupportedException("Exact native Writer boundary absent.");
            }

            return (create, render);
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
                NativeDelegateResolver.RequireUnpatched(NativeDelegateResolver.Body(targets.Create));
                var loop = ResolveVideoLoop();
                var video = ValidateVideoLaunch(NativeDelegateResolver.Instructions(loop), targets.Render);
                NativeDelegateResolver.RequireUnpatched(video);
                lock (ownersGate)
                {
                    if (active is not null || new[] { targets.Create, targets.Render, loop, ResolveCommandLineTarget() }.Any(target => Harmony.GetPatchInfo(target)?.Owners.Count > 0))
                    {
                        throw new NotSupportedException("Foreign native Writer connection.");
                    }

                    binding = ++next;
                    owners.Add(binding, this);
                    active = this;
                }
                Patch(targets.Render, typeof(NativeWriterConnection).GetMethod(nameof(Rewrite), BindingFlags.Static | BindingFlags.NonPublic)!, "transpiler");
                InstallVideoReadback(video);
                Patch(loop, typeof(NativeWriterConnection).GetMethod(nameof(RewriteLoop), BindingFlags.Static | BindingFlags.NonPublic)!, "transpiler");
                var standin = new DynamicMethod("WriterDrawingTail_" + binding, typeof(void), [typeof(object), typeof(object), typeof(ID2D1Bitmap), typeof(int)], typeof(NativeWriterConnection), true);
                var body = standin.GetILGenerator();
                body.Emit(OpCodes.Newobj, typeof(NotSupportedException).GetConstructor(Type.EmptyTypes)!);
                body.Emit(OpCodes.Throw);
                tail = harmony.CreateReversePatcher(targets.Render, new HarmonyMethod(standin)).Patch(HarmonyReversePatchType.Snapshot);
                Patch(targets.Render, typeof(NativeWriterConnection).GetMethod(nameof(RenderPrefixFactory), BindingFlags.Static | BindingFlags.NonPublic)!, "prefix");
                var callbacks = CreateCallbacks();
                Patch(targets.Create, callbacks.Prefix, "prefix");
                Patch(targets.Create, callbacks.Postfix, "postfix");
                Patch(targets.Create, callbacks.Finalizer, "finalizer");
                InstallCommandLine();
                InstallWriterFactories();
            }
            catch (Exception error) { lock (gate) { failures.Add(error); closing = true; } throw; }
            finally { lock (gate) { installing = false; } StartClose(); }
        }
        private void Patch(MethodBase target, MethodInfo callback, string kind)
        {
            patches.Add((target, callback));
            var method = new HarmonyMethod(callback);
            if (kind == "prefix")
            {
                harmony.Patch(target, prefix: method);
            }
            else if (kind == "postfix")
            {
                harmony.Patch(target, postfix: method);
            }
            else if (kind == "finalizer")
            {
                harmony.Patch(target, finalizer: method);
            }
            else
            {
                harmony.Patch(target, transpiler: method);
            }
        }
        private MethodInfo Prefix(bool render)
        {
            var method = new DynamicMethod((render ? "WriterRender_" : "WriterCreate_") + binding, render ? typeof(bool) : typeof(void),
                render ? [typeof(object), typeof(object[])] : [typeof(object), typeof(Invocation).MakeByRefType()], typeof(NativeWriterConnection), true);
            method.DefineParameter(1, ParameterAttributes.None, "__instance");
            method.DefineParameter(2, ParameterAttributes.None, render ? "__args" : "__state");
            var il = method.GetILGenerator();
            if (!render)
            {
                il.Emit(OpCodes.Ldarg_1);
            }

            il.Emit(OpCodes.Ldc_I8, binding);
            il.Emit(OpCodes.Ldarg_0);
            if (render)
            {
                il.Emit(OpCodes.Ldarg_1);
            }

            il.Emit(OpCodes.Call, typeof(NativeWriterConnection).GetMethod(render ? nameof(Render) : nameof(Begin), BindingFlags.Static | BindingFlags.NonPublic)!);
            if (!render)
            {
                il.Emit(OpCodes.Stind_Ref);
            }

            il.Emit(OpCodes.Ret);
            return method;
        }
        private static MethodInfo RenderPrefixFactory(MethodBase originalMethod)
        {
            lock (ownersGate)
            {
                return (active ?? throw new InvalidOperationException("Writer owner absent.")).Prefix(true);
            }
        }
        private static MethodInfo CreatePrefixFactory(MethodBase originalMethod)
        {
            lock (ownersGate)
            {
                return (active ?? throw new InvalidOperationException("Writer owner absent.")).Prefix(false);
            }
        }
        private (MethodInfo Prefix, MethodInfo Postfix, MethodInfo Finalizer) CreateCallbacks()
        {
            // 状態を持つ三つのパッチを、同じ実在する宣言型に置く。
            // DynamicMethod には宣言型がないため、Harmony が __state の格納先を対応付けられない。
            var type = AssemblyBuilder.DefineDynamicAssembly(new("WriterCallbacks_" + binding), AssemblyBuilderAccess.RunAndCollect).DefineDynamicModule("Callbacks").DefineType("Callbacks", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            var begin = type.DefineField("Begin", typeof(Func<object, CancellationToken, object>), FieldAttributes.Public | FieldAttributes.Static);
            var created = type.DefineField("Created", typeof(Func<object, CancellationToken, Task, Task>), FieldAttributes.Public | FieldAttributes.Static);
            var progress = type.DefineField("Progress", typeof(Func<object, object, ProgressMessage, ProgressMessage>), FieldAttributes.Public | FieldAttributes.Static);
            var failed = type.DefineField("Failed", typeof(Func<object, Exception, Exception>), FieldAttributes.Public | FieldAttributes.Static);
            var prefix = type.DefineMethod("Prefix", MethodAttributes.Public | MethodAttributes.Static, typeof(void), [typeof(object), typeof(CancellationToken), typeof(object).MakeByRefType(), typeof(ProgressMessage).MakeByRefType()]);
            prefix.DefineParameter(1, ParameterAttributes.None, "__instance");
            prefix.DefineParameter(2, ParameterAttributes.None, "__1");
            prefix.DefineParameter(3, ParameterAttributes.None, "__state");
            prefix.DefineParameter(4, ParameterAttributes.None, "__0");
            var il = prefix.GetILGenerator();
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldsfld, begin);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, begin.FieldType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Stind_Ref);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldsfld, progress);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldind_Ref);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldind_Ref);
            il.Emit(OpCodes.Callvirt, progress.FieldType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Stind_Ref);
            il.Emit(OpCodes.Ret);
            var postfix = type.DefineMethod("Postfix", MethodAttributes.Public | MethodAttributes.Static, typeof(void), [typeof(object), typeof(CancellationToken), typeof(Task).MakeByRefType()]);
            postfix.DefineParameter(1, ParameterAttributes.None, "__state");
            postfix.DefineParameter(2, ParameterAttributes.None, "__1");
            postfix.DefineParameter(3, ParameterAttributes.None, "__result");
            il = postfix.GetILGenerator();
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldsfld, created);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldind_Ref);
            il.Emit(OpCodes.Callvirt, created.FieldType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Stind_Ref);
            il.Emit(OpCodes.Ret);
            var finalizer = type.DefineMethod("Finalizer", MethodAttributes.Public | MethodAttributes.Static, typeof(Exception), [typeof(object), typeof(Exception)]);
            finalizer.DefineParameter(1, ParameterAttributes.None, "__state");
            finalizer.DefineParameter(2, ParameterAttributes.None, "__exception");
            il = finalizer.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, failed);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, failed.FieldType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Ret);
            var result = type.CreateType()!;
            var exact = binding;
            result.GetField("Begin")!.SetValue(null, new Func<object, CancellationToken, object?>((native, cancellation) => BeginWithCancellation(exact, native, cancellation)));
            result.GetField("Progress")!.SetValue(null, new Func<object?, object, ProgressMessage, ProgressMessage>(AttachProgress));
            result.GetField("Created")!.SetValue(null, new Func<object?, CancellationToken, Task, Task>((state, cancellation, task) => CreatedTask(state as Invocation, task, cancellation)));
            result.GetField("Failed")!.SetValue(null, new Func<object?, Exception?, Exception?>((state, error) => CreateFailed(state as Invocation, error)));
            return (result.GetMethod("Prefix")!, result.GetMethod("Postfix")!, result.GetMethod("Finalizer")!);
        }
        private static NativeWriterConnection Enter(long id)
        {
            NativeWriterConnection owner;
            lock (ownersGate)
            {
                if (!owners.TryGetValue(id, out owner!))
                {
                    throw new ObjectDisposedException(nameof(NativeWriterConnection));
                }
            }

            lock (owner.gate)
            {
                ObjectDisposedException.ThrowIf(owner.closing, owner);
                owner.calls++;
            }
            return owner;
        }
        private void Exit()
        {
            lock (gate)
            {
                calls--;
                Complete();
            }
            StartClose();
        }
        private static Invocation? Begin(long id, object native)
            => BeginWithCancellation(id, native, CancellationToken.None);
        private static Invocation? BeginWithCancellation(long id, object native, CancellationToken cancellation)
        {
            var owner = Enter(id);
            IDisposable? commandLineProject = null;
            try
            {
                if (!owner.host.FeatureAdmissionOpen)
                {
                    throw new ObjectDisposedException(nameof(NativeWriterConnection));
                }

                var observed = (Scene)scene.GetValue(native)!;
                var root = observed.Timeline.VideoInfo;
                commandLineProject = owner.TakeCommandLineProject(observed.Scenes);
                if (!owner.host.Projects.TryGetOwner(root, out var project))
                {
                    if (commandLineProject is not null)
                    {
                        throw new InvalidOperationException("CLI prepared Project correspondence closed.");
                    }

                    owner.Exit();
                    return null;
                }
                var frozen = owner.host.Projects.CaptureOperation(project!, root, observed.Scenes.Timelines.Select(t => t.VideoInfo));
                var writer = owner.host.Identities.Get(native);
                return new(owner, writer, owner.host.Exports.StartStandardOperation(writer, frozen, cancellation), commandLineProject);
            }
            catch (Exception error)
            {
                try
                {
                    commandLineProject?.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                finally { owner.Exit(); }
                throw;
            }
        }
        private sealed class Invocation(NativeWriterConnection owner, HostObjectId writer, ExportOperationCoordinator.Scope scope, IDisposable? commandLineProject)
        {
            internal NativeWriterConnection Owner => owner;
            internal ProgressScope? Progress;
            private bool restored;
            internal void Restore()
            {
                if (restored)
                {
                    return;
                }

                restored = true;
                scope.Dispose();
            }
            internal async Task Observe(Task task, CancellationToken cancellation)
            {
                Exception? failure = null;
                var observing = owner.host.Exports.ObserveCompletionAsync(writer, task, cancellation);
                // 呼び出し元へ返すタスクは、Writer の処理すべてが終了するまで待つ。
                // この接続の CPU 受付は、後続のデバイス終了ガードより先に閉じる。
                try
                {
                    await task.ConfigureAwait(false);
                }
                catch { /* ネイティブ側の失敗とキャンセルは observing の結果で扱う。 */ }
                var cpuClosed = false;
                try
                {
                    await scope.Operation.CpuClosure.ConfigureAwait(false);
                    cpuClosed = true;
                }
                catch (Exception cleanup) { failure = cleanup; }
                if (cpuClosed)
                {
                    try
                    {
                        owner.frameDelivery.ReleaseCapturePool(writer);
                    }
                    catch (Exception cleanup) { failure = failure is null ? cleanup : new AggregateException(failure, cleanup); }
                    try
                    {
                        commandLineProject?.Dispose();
                    }
                    catch (Exception cleanup) { failure = failure is null ? cleanup : new AggregateException(failure, cleanup); }
                }
                // CPU の終了確認に失敗した場合は接続の失敗として保持し、ネイティブの資源は解放しない。
                // Writer 全体の終了確認は別に残るため、そのタスクの結果も待つ。
                if (failure is not null)
                {
                    lock (owner.gate)
                    {
                        owner.failures.Add(failure);
                    }
                }

                try
                {
                    owner.Exit();
                }
                catch (Exception cleanup) { failure = failure is null ? cleanup : new AggregateException(failure, cleanup); }
                try
                {
                    await observing.ConfigureAwait(false);
                }
                catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
                try
                {
                    if (failure is null)
                    {
                        Progress?.Success();
                    }
                    else
                    {
                        Progress?.Fail(failure);
                    }
                }
                catch (Exception notification) { failure = failure is null ? notification : new AggregateException(failure, notification); }
                finally { Progress?.Dispose(); }
                if (failure is not null)
                {
                    ExceptionDispatchInfo.Capture(failure).Throw();
                }
            }
        }

        private static void Created(Invocation? __state, CancellationToken __1, ref Task __result)
        {
            __result = CreatedTask(__state, __result, __1);
        }
        private static Task CreatedTask(Invocation? invocation, Task native, CancellationToken cancellation)
        {
            if (invocation is null)
            {
                return native;
            }

            try
            {
                invocation.Restore();
            }
            catch (Exception restore) { return invocation.Observe(DrainAfterRestoreFailure(native, restore), cancellation); }
            return invocation.Observe(native, cancellation);
        }
        private static async Task DrainAfterRestoreFailure(Task native, Exception restore)
        {
            try
            {
                await native.ConfigureAwait(false);
            }
            catch (Exception error) { throw new AggregateException(restore, error); }
            ExceptionDispatchInfo.Capture(restore).Throw();
        }
        private static Exception? CreateFailed(Invocation? __state, Exception? __exception)
        {
            if (__state is null || __exception is null)
            {
                return __exception;
            }

            try
            {
                __state.Restore();
                __state.Observe(Task.FromException(__exception), default).GetAwaiter().GetResult();
                return __exception;
            }
            catch (Exception cleanup) { return new AggregateException(__exception, cleanup); }
        }
        private static bool Render(long id, object native, object[] arguments)
        {
            var owner = Enter(id);
            CancellationToken canonicalCancellation = default;
            WriterSession? acceptedSession = null;
            try
            {
                if (!owner.host.Exports.TryGetCurrent(out _))
                {
                    return true;
                }

                owner.host.Exports.RequireCurrent(owner.host.Identities.Get(native));
                var source = arguments[0];
                var target = (ID2D1Bitmap)arguments[1];
                var index = (int)arguments[2];
                var observed = (Scene)scene.GetValue(native)!;
                var graphics = (IGraphicsDevicesAndContext)devices.GetValue(native)!;
                if (target.PixelFormat.Format != Vortice.DXGI.Format.B8G8R8A8_UNorm || target.PixelFormat.AlphaMode != Vortice.DCommon.AlphaMode.Premultiplied)
                {
                    throw new InvalidOperationException("Standard native Writer requires BGRA8 premultiplied target.");
                }

                var operation = owner.host.Exports.RequireCurrentOperation();
                var writerSession = acceptedSession = operation.Session;
                void UpdateRoot() => Invoke(RootUpdate, source, [observed.Timeline.VideoInfo.GetTimeFrom(index), TimelineSourceUsage.Exporting]);
                if (writerSession is not null)
                {
                    canonicalCancellation = operation.Cancellation;
                    owner.generated.UpdateForWriterCapture(source, UpdateRoot);
                }
                else
                {
                    UpdateRoot();
                }

                var sourceId = owner.host.Identities.Get(source);
                CompositeFrameInfo? info = null;
                var borrowNativeGraph = writerSession is not null
                    && owner.host.Presenter.TryGetNativePreviewMetadata(sourceId, out info) == CompositeFrameStatus.Success;
                var status = borrowNativeGraph ? CompositeFrameStatus.Success : owner.host.Presenter.TryGetCurrentFrame(sourceId, out info);
                if (status != CompositeFrameStatus.Success)
                {
                    if (owner.generated.AllowsNativeOutput(source))
                    {
                        Consume((ID2D1Image)Invoke(RootUpdate.DeclaringType!.GetProperty("Output")!.GetMethod!, source, [])!);
                        return false;
                    }
                    throw new InvalidOperationException("Writer completed frame unavailable: " + status);
                }
                if (writerSession is not null)
                {
                    Exception? primary = null;
                    try
                    {
                        if (!owner.generated.TryGetCanvas(source, info!.Info.Frame, out var writerCanvas))
                        {
                            throw new InvalidOperationException("Writer completed canvas unavailable.");
                        }

                        if (!nativeFacades.TryGetValue(writerSession, out var facade))
                        {
                            throw new InvalidOperationException("Managed Writer native facade absent.");
                        }

                        owner.frameDelivery.Deliver(facade, operation, writerSession, sourceId, info, writerCanvas, target, index, borrowNativeGraph, graphics);
                    }
                    catch (Exception error) { primary = error; throw; }
                    finally
                    {
                        if (borrowNativeGraph)
                        {
                            try
                            {
                                owner.generated.RetireWriterGraph(source, info!);
                            }
                            catch (Exception cleanup) when (primary is not null) { throw new AggregateException(primary, cleanup); }
                        }
                    }
                    return false;
                }
                if (!owner.generated.TryGetCanvas(source, info!.Info.Frame, out var canvas))
                {
                    throw new InvalidOperationException("Writer completed canvas unavailable.");
                }

                status = owner.host.StandardSdr!.TryDraw(sourceId, canvas, graphics, Consume, out var submission, writerTarget: target);
                void Consume(ID2D1Image image)
                {
                    if (drawing.Value is not null)
                    {
                        throw new InvalidOperationException("Nested native Writer Draw.");
                    }

                    var context = graphics.DeviceContext;
                    using var previous = context.Target;
                    var transform = context.Transform;
                    var controls = context.RenderingControls;
                    var blend = context.PrimitiveBlend;
                    var call = new RenderCall(source, image, Environment.CurrentManagedThreadId);
                    drawing.Value = call;
                    var errors = new List<Exception>();
                    try
                    {
                        Invoke(owner.tail!, null, [native, source, target, index]);
                    }
                    catch (Exception error) { errors.Add(error); }
                    finally
                    {
                        if (call.Drawing)
                        {
                            try
                            {
                                EndNativeDraw(context).CheckError();
                            }
                            catch (Exception error) { errors.Add(error); }
                        }

                        drawing.Value = null;
                        foreach (var restore in new Action[] { () => context.Target = previous, () => context.Transform = transform, () => context.RenderingControls = controls, () => context.PrimitiveBlend = blend })
                        {
                            try
                            {
                                restore();
                            }
                            catch (Exception error) { errors.Add(error); }
                        }
                    }
                    if (errors.Count == 1)
                    {
                        ExceptionDispatchInfo.Capture(errors[0]).Throw();
                    }

                    if (errors.Count > 1)
                    {
                        throw new AggregateException(errors);
                    }
                }
                if (status != CompositeFrameStatus.Success || submission is null)
                {
                    throw new InvalidOperationException("Writer standard delivery rejected: " + status);
                }

                if (!owner.TryRetainForLegacyReadback(target, submission))
                {
                    owner.CompleteStandardDelivery(submission);
                }
                return false;
            }
            catch (Exception error)
            {
                try
                {
                    acceptedSession?.Abort(error);
                }
                catch (Exception cleanup)
                {
                    lock (owner.gate)
                    {
                        owner.failures.Add(cleanup);
                    }

                    throw new AggregateException(error, cleanup);
                }
                throw;
            }
            finally { owner.Exit(); }
        }
        private static object? Invoke(MethodInfo method, object? target, object?[] args)
        {
            try
            {
                return method.Invoke(target, args);
            }
            catch (TargetInvocationException error) when (error.InnerException is not null) { ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
        }
        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions)
        {
            var codes = instructions.Select(c => new CodeInstruction(c)).ToArray();
            var update = RootUpdate;
            var getter = update.DeclaringType!.GetProperty("Output")!.GetMethod!;
            var updates = 0;
            var getters = 0;
            var ends = 0;
            for (var i = 0; i < codes.Length; i++)
            {
                var c = codes[i];
                if (Equals(c.operand, update))
                {
                    c.opcode = OpCodes.Call;
                    c.operand = typeof(NativeWriterConnection).GetMethod(nameof(UpdateOnce), BindingFlags.Static | BindingFlags.NonPublic)!;
                    updates++;
                }
                if (Equals(c.operand, getter))
                {
                    c.opcode = OpCodes.Call;
                    c.operand = typeof(NativeWriterConnection).GetMethod(nameof(ReadOutput), BindingFlags.Static | BindingFlags.NonPublic)!;
                    getters++;
                }
                if (c.operand is MethodInfo begin && begin.Name == "BeginDraw")
                {
                    c.opcode = OpCodes.Call;
                    c.operand = typeof(NativeWriterConnection).GetMethod(nameof(BeginNativeDraw), BindingFlags.Static | BindingFlags.NonPublic)!;
                }
                if (c.operand is MethodInfo m && m.Name == "EndDraw" && m.ReturnType == typeof(SharpGen.Runtime.Result) && codes[i + 1].opcode == OpCodes.Pop)
                {
                    c.opcode = OpCodes.Call;
                    c.operand = typeof(NativeWriterConnection).GetMethod(nameof(EndNativeDraw), BindingFlags.Static | BindingFlags.NonPublic)!;
                    codes[i + 1].opcode = OpCodes.Call;
                    codes[i + 1].operand = typeof(NativeWriterConnection).GetMethod(nameof(CheckDraw), BindingFlags.Static | BindingFlags.NonPublic)!;
                    ends++;
                }
            }
            if (updates != 1 || getters != 1 || ends != 1)
            {
                throw new NotSupportedException("Native Writer drawing tail changed.");
            }

            return codes;
        }
        private static IEnumerable<CodeInstruction> RewriteLoop(IEnumerable<CodeInstruction> instructions)
        {
            var codes = instructions.Select(c => new CodeInstruction(c)).ToArray();
            var run = typeof(Task).GetMethod(nameof(Task.Run), [typeof(Action)])!;
            var calls = codes.Select((code, index) => (code, index)).Where(x => Equals(x.code.operand, run)).ToArray();
            _ = ValidateVideoLaunch(codes, ResolveTargets().Render);
            long exact;
            lock (ownersGate)
            {
                exact = active?.binding ?? throw new InvalidOperationException("Writer loop owner absent.");
            }

            var call = new DynamicMethod("WriterVideoTask_" + exact, typeof(Task), [typeof(Action)], typeof(NativeWriterConnection), true);
            var il = call.GetILGenerator();
            il.Emit(OpCodes.Ldc_I8, exact);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, typeof(NativeWriterConnection).GetMethod(nameof(RunVideo), BindingFlags.Static | BindingFlags.NonPublic)!);
            il.Emit(OpCodes.Ret);
            calls[0].code.operand = call;
            return codes;
        }
        internal static MethodInfo ResolveVideoLoop()
        {
            var targets = ResolveTargets();
            return NativeDelegateResolver.UniqueTarget(targets.Create, candidate =>
                NativeDelegateResolver.Instructions(candidate).Count(c => c.Calls(typeof(Task).GetMethod(nameof(Task.Run), [typeof(Action)])!)) == 2
                && NativeDelegateResolver.Targets(candidate).Any(child => NativeDelegateResolver.Instructions(child).Any(c => c.Calls(targets.Render))), "Writer video/audio launch");
        }
        internal static MethodInfo ValidateVideoLaunch(IReadOnlyList<CodeInstruction> codes, MethodInfo render)
        {
            var run = typeof(Task).GetMethod(nameof(Task.Run), [typeof(Action)])!;
            var calls = codes.Select((c, i) => (c, i)).Where(x => x.c.Calls(run)).ToArray();
            if (calls.Length != 2 || calls[0].i < 13)
            {
                throw new NotSupportedException("Native Writer task launch count changed.");
            }

            var at = calls[0].i;
            var ctor = typeof(Action).GetConstructor([typeof(object), typeof(IntPtr)])!;
            // 最初の Task は、同じキャッシュ済み Action か、そこへ新たに代入された Action を実行する。
            // ローカル変数とフィールドは実際の IL から特定する。
            var cache = codes[at - 2].operand as FieldInfo;
            var local = LocalIndex(codes[at - 3], store: true);
            var owner = LocalIndex(codes[at - 13], store: false);
            if (codes[at - 6].opcode != OpCodes.Ldftn || codes[at - 6].operand is not MethodInfo video
                || NativeDelegateResolver.Instructions(video).Count(c => c.Calls(render)) != 1
                || codes[at - 5].opcode != OpCodes.Newobj || !Equals(codes[at - 5].operand, ctor) || codes[at - 4].opcode != OpCodes.Dup
                || codes[at - 2].opcode != OpCodes.Stfld || cache?.FieldType != typeof(Action) || local < 0 || LocalIndex(codes[at - 1], false) != local
                || codes[at - 12].opcode != OpCodes.Ldfld || !Equals(codes[at - 12].operand, cache) || codes[at - 11].opcode != OpCodes.Dup
                || codes[at - 10].opcode != OpCodes.Brtrue && codes[at - 10].opcode != OpCodes.Brtrue_S
                || codes[at - 10].operand is not Label target || !codes[at].labels.Contains(target) || codes[at - 9].opcode != OpCodes.Pop
                || owner < 0 || LocalIndex(codes[at - 8], false) != owner || LocalIndex(codes[at - 7], false) != owner
                || codes.Count(c => c.opcode == OpCodes.Stfld && Equals(c.operand, cache)) != 1
                || Enumerable.Range(at - 12, 12).Any(i => codes[i].blocks.Count != 0 || codes[i].labels.Count != 0))
            {
                throw new NotSupportedException("Native Writer video Action/cache data flow changed.");
            }

            return video;
        }
        private static int LocalIndex(CodeInstruction code, bool store)
        {
            var special = store ? new[] { OpCodes.Stloc_0, OpCodes.Stloc_1, OpCodes.Stloc_2, OpCodes.Stloc_3 } : new[] { OpCodes.Ldloc_0, OpCodes.Ldloc_1, OpCodes.Ldloc_2, OpCodes.Ldloc_3 };
            for (var i = 0; i < special.Length; i++)
            {
                if (code.opcode == special[i])
                {
                    return i;
                }
            }

            if (code.opcode != (store ? OpCodes.Stloc : OpCodes.Ldloc) && code.opcode != (store ? OpCodes.Stloc_S : OpCodes.Ldloc_S))
            {
                return -1;
            }

            return code.operand switch
            {
                LocalBuilder local => local.LocalIndex,
                LocalVariableInfo local => local.LocalIndex,
                int value => value,
                byte value => value,
                _ => -1
            };
        }
        private static Task RunVideo(long exact, Action video)
        {
            var owner = Enter(exact);
            try
            {
                if (!owner.host.Exports.TryGetCurrent(out _))
                {
                    return Task.Run(video);
                }
                // ネイティブの外側ループは同期して順番に実行される。
                // 全フレームの GPU 命令発行と完了確認は、その実行スレッドで行う。
                // Task の失敗は従来どおりネイティブの WaitAll と後片付けに伝える。
                try
                {
                    if (owner.nativeLegacyReadbackInstalled)
                    {
                        owner.RunStandardVideo(video);
                    }
                    else
                    {
                        video();
                    }
                    return Task.CompletedTask;
                }
                catch (Exception error) { return Task.FromException(error); }
            }
            finally { owner.Exit(); }
        }
        private static void CheckDraw(SharpGen.Runtime.Result result) => result.CheckError();
        private static void BeginNativeDraw(ID2D1RenderTarget target)
        {
            target.BeginDraw();
            if (drawing.Value is { } current)
            {
                current.Drawing = true;
                NativeDrawForTests?.Invoke("begin");
            }
        }
        private static SharpGen.Runtime.Result EndNativeDraw(ID2D1RenderTarget target)
        {
            if (drawing.Value is { } current)
            {
                current.Drawing = false;
            }

            try
            {
                return target.EndDraw();
            }
            finally { NativeDrawForTests?.Invoke("end"); }
        }
        private static void UpdateOnce(object source, TimeSpan time, TimelineSourceUsage usage)
        {
            if (drawing.Value is { } current)
            {
                if (!ReferenceEquals(current.Source, source) || current.Thread != Environment.CurrentManagedThreadId)
                {
                    throw new InvalidOperationException("Writer Update escaped its consumer.");
                }

                return;
            }
            Invoke(RootUpdate, source, [time, usage]);
        }
        private static ID2D1Image ReadOutput(object source)
        {
            if (drawing.Value is { } current)
            {
                if (!ReferenceEquals(current.Source, source) || current.Thread != Environment.CurrentManagedThreadId)
                {
                    throw new InvalidOperationException("Writer image escaped its consumer.");
                }

                NativeDrawForTests?.Invoke("output");
                return current.Image;
            }
            return (ID2D1Image)Invoke(RootUpdate.DeclaringType!.GetProperty("Output")!.GetMethod!, source, [])!;
        }
        internal Task Close()
        {
            lock (gate)
            {
                closing = true;
            }

            CloseCommandLineProjects();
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
                Complete();
            }
        }
        private void Complete()
        {
            if (!closing || !unpatched || calls != 0)
            {
                return;
            }

            if (failures.Count != 0)
            {
                completion.TrySetException(new AggregateException(failures));
                return;
            }
            lock (ownersGate)
            {
                owners.Remove(binding);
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
