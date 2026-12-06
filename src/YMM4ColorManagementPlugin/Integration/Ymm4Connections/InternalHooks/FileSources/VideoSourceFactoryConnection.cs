using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.HostLifecycle;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using HarmonyLib;
using YMM4ColorManagementPlugin.ColorPipeline.Input.Sessions.Video;
using YMM4ColorManagementPlugin.Integration.Composition.Adapters;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FileSources
{
    /// <summary>YMM4 が選んだ動画プロバイダーへ接続し、標準ブラシのキャッシュは別に扱います。</summary>
    internal sealed class VideoSourceFactoryConnection : IDisposable
    {
        internal const string HarmonyId = "YMM4ColorManagementPlugin.Integration.VideoSourceFactory";
        internal sealed record Origin(long HostGeneration, object Plugin, object? Adapter, IGraphicsDevicesAndContext Graphics, ExecutionContextStamp? SourceContext = null, VideoInputSourceSignal? Signal = null)
        {
            internal bool Managed => Adapter is not null;
        }
        private static readonly object bindingsGate = new();
        private static readonly Dictionary<long, VideoSourceFactoryConnection> bindings = [];
        private static readonly ConditionalWeakTable<IVideoFileSource, Origin> origins = new();
        private static readonly List<(VideoSourceFactoryConnection Connection, object Source)> failedReturns = [];
        private static VideoSourceFactoryConnection? active;
        private static long nextBinding;
        private readonly object gate = new();
        private readonly Harmony harmony = new(HarmonyId);
        private readonly Func<VideoSourceCreationOwner> owner;
        private readonly Func<VideoInputPolicy> policy;
        private readonly Func<IGraphicsDevicesAndContext, Func<bool>> captureReceiver;
        private readonly Func<bool> admissionOpen;
        [ThreadStatic] private static bool standardBrushFactory;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Exception> failures = [];
        private readonly long generation;
        private long binding;
        private int calls;
        private bool closing, installed, installing, unpatched, claimed;
        private MethodInfo callback = null!;
        private MethodInfo target = null!;
        private MethodInfo? bitmapBrushTarget;
        internal Task CpuClosure => completion.Task;
        internal VideoSourceFactoryConnection(long generation, Func<VideoSourceCreationOwner> owner, Func<VideoInputPolicy> policy,
            Func<IGraphicsDevicesAndContext, Func<bool>>? captureReceiver = null, Func<bool>? admissionOpen = null)
        {
            this.generation = generation;
            this.owner = owner;
            this.policy = policy;
            this.captureReceiver = captureReceiver ?? (_ => () => true);
            this.admissionOpen = admissionOpen ?? (() => true);
        }

        internal int PrepareAdapters(IEnumerable<IPlugin> plugins)
        {
            var available = plugins.ToArray();
            return available.OfType<IVideoFileSourcePlugin>().Count(plugin =>
            {
                var contract = typeof(IColorManagedVideoFileSourceAdapter<>).MakeGenericType(plugin.GetType());
                return ColorManagedAdapterDispatcher.FindEmbedded(plugin.GetType(), contract) is not null || available.Any(contract.IsInstanceOfType);
            });
        }

        private static T InvokeAdapter<T>(Type contract, string method, object adapter, params object[] arguments)
        {
            try
            {
                return (T)contract.GetMethod(method)!.Invoke(adapter, arguments)!;
            }
            catch (TargetInvocationException error) when (error.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                throw;
            }
        }

        internal static bool TryGetOrigin(IVideoFileSource source, out Origin? origin) => origins.TryGetValue(source, out origin);
        internal void Install()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (installed || installing)
                {
                    throw new InvalidOperationException("Source factory already installed.");
                }

                installing = true;
            }
            try
            {
                target = typeof(VideoFileSourceFactory).GetMethod(nameof(VideoFileSourceFactory.Create), [typeof(IGraphicsDevices), typeof(string)])
                    ?? throw new NotSupportedException("Standard video factory signature changed.");
                if (!target.IsStatic || target.ReturnType != typeof(IVideoFileSource))
                {
                    throw new NotSupportedException("Standard video factory return changed.");
                }

                lock (bindingsGate)
                {
                    if (active is not null)
                    {
                        throw new InvalidOperationException("Another Host owns the source factory callsite.");
                    }

                    if (Harmony.GetPatchInfo(target)?.Owners.Count > 0)
                    {
                        throw new NotSupportedException("Foreign video factory patch.");
                    }

                    binding = checked(++nextBinding);
                    bindings.Add(binding, this);
                    active = this;
                    claimed = true;
                }
                callback = CreateCallback(binding);
                harmony.Patch(target, transpiler: new HarmonyMethod(typeof(VideoSourceFactoryConnection), nameof(Transpiler)));
                var brush = ResolveBitmapBrushUpdate();
                NativeDelegateResolver.RequireUnpatched(brush);
                bitmapBrushTarget = brush;
                harmony.Patch(brush, transpiler: new HarmonyMethod(typeof(VideoSourceFactoryConnection), nameof(RewriteBitmapBrushFactory)));
                lock (gate)
                {
                    installed = true;
                    ObjectDisposedException.ThrowIf(closing, this);
                }
            }
            catch { lock (gate) { closing = true; } throw; }
            finally { lock (gate) { installing = false; } FinishClose(); }
        }
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var call = typeof(IVideoFileSourcePlugin).GetMethod(nameof(IVideoFileSourcePlugin.CreateVideoFileSource), [typeof(IGraphicsDevicesAndContext), typeof(string)])!;
            var codes = instructions.Select(code => new CodeInstruction(code)).ToList();
            var creator = codes.FindIndex(code => code.Calls(call));
            if (creator <= 0 || codes.FindLastIndex(code => code.Calls(call)) != creator || codes[creator - 1].opcode != OpCodes.Ldarg_1)
            {
                throw new NotSupportedException("Standard video provider call changed.");
            }

            var cachedConstructors = new List<int>();
            var cacheLookup = -1;
            for (var index = 0; index < codes.Count; index++)
            {
                var instruction = codes[index];
                if (instruction.opcode == OpCodes.Newobj && instruction.operand is ConstructorInfo constructor
                    && constructor.DeclaringType == typeof(CachedVideoFileSource))
                {
                    cachedConstructors.Add(index);
                }

                if (instruction.operand is MethodInfo method && method.DeclaringType == typeof(CacheProvider)
                    && method.Name == nameof(CacheProvider.TryGetValue))
                {
                    if (cacheLookup >= 0)
                    {
                        throw new NotSupportedException("Standard video cache lookup repeated.");
                    }

                    cacheLookup = index;
                }
            }
            if (cacheLookup < 2 || cachedConstructors is not [var hit, var created] || hit < 2 || created < 4
                || codes[0].labels.Count != 0 || codes[0].blocks.Count != 0)
            {
                throw new NotSupportedException("Standard video cache boundaries changed.");
            }

            int[] cachedKeys = [cacheLookup - 2, hit - 2, created - 4];
            if (cachedKeys.Any(index => codes[index].opcode != OpCodes.Ldarg_1)
                || codes.Count(code => code.opcode == OpCodes.Ldarg_1) != 4)
            {
                throw new NotSupportedException("Standard video cache and provider path arguments changed.");
            }

            var key = generator.DeclareLocal(typeof(string));
            var selectedPolicy = generator.DeclareLocal(typeof(VideoInputPolicy));
            foreach (var index in cachedKeys)
            {
                codes[index].opcode = OpCodes.Ldloc;
                codes[index].operand = key;
            }
            MethodInfo selected;
            lock (bindingsGate)
            {
                selected = active?.callback ?? throw new InvalidOperationException("Video factory has no binding.");
            }

            codes[creator].opcode = OpCodes.Call;
            codes[creator].operand = selected;
            var loadPolicy = new CodeInstruction(OpCodes.Ldloc, selectedPolicy);
            loadPolicy.MoveLabelsFrom(codes[creator]);
            loadPolicy.MoveBlocksFrom(codes[creator]);
            codes.Insert(creator, loadPolicy);
            codes.InsertRange(0,
            [
                new(OpCodes.Call, typeof(VideoSourceFactoryConnection).GetMethod(nameof(GetNativePolicy), BindingFlags.Static | BindingFlags.NonPublic)),
                new(OpCodes.Stloc, selectedPolicy),
                new(OpCodes.Ldarg_1),
                new(OpCodes.Ldloc, selectedPolicy),
                new(OpCodes.Call, typeof(VideoSourceFactoryConnection).GetMethod(nameof(GetNativeCacheKey), BindingFlags.Static | BindingFlags.NonPublic)),
                new(OpCodes.Stloc, key)
            ]);
            return codes;
        }

        private static VideoInputPolicy GetNativePolicy()
        {
            VideoSourceFactoryConnection? connection;
            lock (bindingsGate)
            {
                connection = active;
            }

            if (connection is null || !connection.admissionOpen())
            {
                throw new NativeOwnerRetiredException("Video generation is stopping.");
            }

            return connection.policy();
        }

        // 一回の標準ファクトリー呼出しで確定した経路を、検索・返却キーと生成で共有する。
        // 実際の素材パスは変えず、パスに含められない NUL で用途と管理入力を区別する。
        private static string GetNativeCacheKey(string path, VideoInputPolicy selected)
            => standardBrushFactory ? "\0YMM4ColorManagement.BitmapBrush\0" + path
                : selected.ManagedPipelineEnabled ? "\0YMM4ColorManagement.ManagedVideo\0" + path : path;

        internal static MethodInfo ResolveBitmapBrushUpdate()
        {
            var type = typeof(YukkuriMovieMaker.Project.Scene).Assembly.GetType("YukkuriMovieMaker.Brush.BitmapBrushSource", throwOnError: true)!;
            var update = type.GetMethod("Update", [typeof(YukkuriMovieMaker.Player.Video.TimelineItemSourceDescription)]);
            return update?.ReturnType == typeof(bool) ? update
                : throw new NotSupportedException("Standard bitmap brush Update signature changed.");
        }

        private static IEnumerable<CodeInstruction> RewriteBitmapBrushFactory(IEnumerable<CodeInstruction> instructions)
        {
            var factory = typeof(VideoFileSourceFactory).GetMethod(nameof(VideoFileSourceFactory.Create), [typeof(IGraphicsDevices), typeof(string)])!;
            var codes = instructions.Select(code => new CodeInstruction(code)).ToArray();
            var calls = codes.Where(code => code.Calls(factory)).ToArray();
            if (calls is not [var call])
            {
                throw new NotSupportedException("Standard bitmap brush video selection changed.");
            }

            call.opcode = OpCodes.Call;
            call.operand = typeof(VideoSourceFactoryConnection).GetMethod(nameof(CreateForFileRead), BindingFlags.Static | BindingFlags.NonPublic);
            return codes;
        }

        internal static IVideoFileSource? CreateForFileRead(IGraphicsDevices graphics, string path)
        {
            // 素材を直接描く利用側は、VideoItem 用の借用を発行する入口を通らない。
            var previous = standardBrushFactory;
            standardBrushFactory = true;
            try
            {
                return VideoFileSourceFactory.Create(graphics, path);
            }
            finally { standardBrushFactory = previous; }
        }
        private static MethodInfo CreateCallback(long exact)
        {
            var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("VideoSourceFactoryCallbacks_" + exact), AssemblyBuilderAccess.RunAndCollect);
            var type = assembly.DefineDynamicModule("Callbacks").DefineType("Callbacks", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            // 別アセンブリで生成する呼出し口には内部の入力方針型を公開しない。
            var delegateType = typeof(Func<IVideoFileSourcePlugin, IGraphicsDevicesAndContext, string, object, IVideoFileSource>);
            var field = type.DefineField("Call", delegateType, FieldAttributes.Public | FieldAttributes.Static);
            var method = type.DefineMethod("InvokeProvider", MethodAttributes.Public | MethodAttributes.Static, typeof(IVideoFileSource), [typeof(IVideoFileSourcePlugin), typeof(IGraphicsDevicesAndContext), typeof(string), typeof(object)]);
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, field);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Callvirt, delegateType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Ret);
            var created = type.CreateType()!;
            created.GetField("Call")!.SetValue(null, new Func<IVideoFileSourcePlugin, IGraphicsDevicesAndContext, string, object, IVideoFileSource?>((plugin, graphics, path, selected) => Invoke(exact, plugin, graphics, path, (VideoInputPolicy)selected)));
            return created.GetMethod("InvokeProvider")!;
        }
        private static IVideoFileSource? Invoke(long exact, IVideoFileSourcePlugin plugin, IGraphicsDevicesAndContext graphics, string path, VideoInputPolicy selected)
        {
            VideoSourceFactoryConnection connection;
            lock (bindingsGate)
            {
                if (!bindings.TryGetValue(exact, out connection!))
                {
                    throw new ObjectDisposedException("Video factory generation");
                }
            }

            lock (connection.gate)
            {
                if (connection.closing || !connection.admissionOpen())
                {
                    throw new NativeOwnerRetiredException("Video generation is stopping.");
                }

                connection.calls++;
            }
            try
            {
                return connection.Create(plugin, graphics, path, selected);
            }
            finally { lock (connection.gate) { connection.calls--; } connection.FinishClose(); }
        }
        private IVideoFileSource? Create(IVideoFileSourcePlugin plugin, IGraphicsDevicesAndContext graphics, string path, VideoInputPolicy requestedPolicy)
        {
            var selected = ColorManagedAdapterDispatcher.Find(typeof(IColorManagedVideoFileSourceAdapter<>), plugin.GetType());
            var standardContract = typeof(IColorManagedStandardVideoFileSourceAdapter<>).MakeGenericType(plugin.GetType());
            var standardAdapter = selected is not null && standardContract.IsInstanceOfType(selected);
            if (standardBrushFactory || !requestedPolicy.ManagedPipelineEnabled || selected is null)
            {
                if (standardAdapter)
                {
                    return CreateStandard(plugin, graphics, path, requestedPolicy, selected!, standardContract);
                }

                var standard = plugin.CreateVideoFileSource(graphics, path);
                if (standard is not null)
                {
                    RecordStandard(standard, new(generation, plugin, null, graphics));
                }

                return standard;
            }
            var scopes = owner();
            if (scopes.Generation != generation || requestedPolicy.Generation != generation)
            {
                throw new InvalidOperationException("Video factory context belongs to another Host generation.");
            }

            if (!scopes.TryBegin(plugin, selected, graphics, requestedPolicy, out var factory, captureReceiver(graphics)))
            {
                throw new NativeOwnerRetiredException("Video generation is stopping.");
            }

            using (factory)
            {
                IVideoFileSource? source = null;
                try
                {
                    var contract = typeof(IColorManagedVideoFileSourceAdapter<>).MakeGenericType(plugin.GetType());
                    source = InvokeAdapter<IVideoFileSource?>(contract,
                        nameof(IColorManagedVideoFileSourceAdapter<IVideoFileSourcePlugin>.CreateVideoFileSource),
                        selected, plugin, graphics, path, factory!.Context);
                    if (source is null)
                    {
                        factory!.RequireSafeFallback();
                        if (standardAdapter)
                        {
                            return null;
                        }

                        var standard = plugin.CreateVideoFileSource(graphics, path);
                        if (standard is not null)
                        {
                            RecordStandard(standard, new(generation, plugin, null, graphics));
                        }

                        return standard;
                    }
                    lock (bindingsGate)
                    {
                        if (origins.TryGetValue(source, out _))
                        {
                            throw new VideoSourceCreationOwner.SourceAlreadyOwnedException();
                        }
                    }

                    if (source is not IColorManagedVideoFileSource managed)
                    {
                        RetainFailure(source, new InvalidOperationException("Selected video adapter returned no managed source contract."));
                        factory!.Context.TrackCleanup(Task.FromException(new InvalidOperationException("Returned video source has no cleanup proof.")));
                        throw new InvalidOperationException("Selected video adapter returned an incompatible source.");
                    }
                    if (!factory!.TryAdopt(managed))
                    {
                        throw new NativeOwnerRetiredException("Video generation ended before it could adopt the source.");
                    }

                    var sourceContext = managed.SourceContext;
                    var signal = managed.SourceSignal;
                    if (!sourceContext.IsValid || signal is null)
                    {
                        throw new InvalidOperationException("Managed source context or facts are unavailable.");
                    }

                    DirectXVideoFrameFactory.RequireNativeContext(graphics.DeviceContext, sourceContext);
                    var signalSnapshot = new VideoInputSourceSignal
                    {
                        StorageId = signal.StorageId,
                        BitDepth = signal.BitDepth,
                        Primaries = signal.Primaries,
                        Transfer = signal.Transfer,
                        Matrix = signal.Matrix,
                        Range = signal.Range,
                        ReferenceWhiteNits = signal.ReferenceWhiteNits,
                        NominalPeakNits = signal.NominalPeakNits
                    };
                    if (!factory!.ReceiverCurrent)
                    {
                        throw new NativeOwnerRetiredException("The video receiver closed during result validation.");
                    }

                    Record(source, new(generation, plugin, selected, graphics, sourceContext, signalSnapshot));
                    var accepted = source;
                    source = null;
                    return accepted;
                }
                catch (Exception primary)
                {
                    if (source is not null && primary is not VideoSourceCreationOwner.SourceAlreadyOwnedException)
                    {
                        try
                        {
                            source.Dispose();
                        }
                        catch (Exception cleanup)
                        {
                            RetainFailure(source, cleanup);
                            factory!.Context.TrackCleanup(Task.FromException(cleanup));
                            throw new AggregateException(primary, cleanup);
                        }
                    }
                    var cancellation = factory!.Context.CancellationToken;
                    if (primary is OperationCanceledException canceled && canceled.CancellationToken == cancellation &&
                        cancellation.IsCancellationRequested)
                    {
                        throw new NativeOwnerRetiredException("The video receiver canceled the pending file source.", primary);
                    }

                    throw;
                }
            }
        }
        private IVideoFileSource? CreateStandard(IVideoFileSourcePlugin plugin, IGraphicsDevicesAndContext graphics,
            string path, VideoInputPolicy request, object adapter, Type contract)
        {
            if (!owner().TryBegin(plugin, adapter, graphics, request, out var factory, captureReceiver(graphics)))
            {
                throw new NativeOwnerRetiredException("Video generation is stopping.");
            }

            using (factory)
            {
                var result = InvokeAdapter<(IVideoFileSource Source, Task Completion)?>(contract,
                    nameof(IColorManagedStandardVideoFileSourceAdapter<IVideoFileSourcePlugin>.CreateStandardVideoFileSource),
                    adapter, plugin, graphics, path, factory!.Context);
                if (result is not { } opened)
                {
                    factory.RequireSafeFallback();
                    return null;
                }

                var source = opened.Source;
                try
                {
                    ArgumentNullException.ThrowIfNull(source);
                    ArgumentNullException.ThrowIfNull(opened.Completion);
                    if (!factory.TryAdoptStandard(source, () => opened.Completion))
                    {
                        throw new NativeOwnerRetiredException("The standard video receiver closed before adopting the source.");
                    }

                    Record(source, new(generation, plugin, null, graphics));
                    return source;
                }
                catch (VideoSourceCreationOwner.SourceAlreadyOwnedException) { throw; }
                catch (Exception primary)
                {
                    try
                    {
                        source?.Dispose();
                    }
                    catch (Exception cleanup)
                    {
                        RetainFailure(source, cleanup);
                        factory.Context.TrackCleanup(Task.FromException(cleanup));
                        throw new AggregateException(primary, cleanup);
                    }
                    throw;
                }
            }
        }

        private void RecordStandard(IVideoFileSource source, Origin origin)
        {
            try
            {
                Record(source, origin);
            }
            catch (Exception primary)
            {
                if (primary is not VideoSourceCreationOwner.SourceAlreadyOwnedException)
                {
                    try
                    {
                        source.Dispose();
                    }
                    catch (Exception cleanup) { RetainFailure(source, cleanup); throw new AggregateException(primary, cleanup); }
                }
                throw;
            }
        }
        private void Record(IVideoFileSource source, Origin origin)
        {
            lock (bindingsGate)
            {
                if (origins.TryGetValue(source, out _))
                {
                    throw new VideoSourceCreationOwner.SourceAlreadyOwnedException();
                }

                origins.Add(source, origin);
            }
        }
        private void RetainFailure(object source, Exception error)
        {
            lock (bindingsGate)
            {
                failedReturns.Add((this, source));
            }

            lock (gate)
            {
                failures.Add(error);
            }
        }
        internal Task Close()
        {
            lock (gate)
            {
                closing = true;
            }

            FinishClose();
            return CpuClosure;
        }
        public void Dispose() => Close();
        private void FinishClose()
        {
            lock (gate)
            {
                if (!closing || installing || calls != 0 || unpatched)
                {
                    return;
                }

                unpatched = true;
                try
                {
                    if (bitmapBrushTarget is { } brush)
                    {
                        harmony.Unpatch(brush, HarmonyPatchType.All, harmony.Id);
                    }
                }
                catch (Exception error) { failures.Add(error); }
                try
                {
                    if (claimed && target is not null)
                    {
                        harmony.Unpatch(target, HarmonyPatchType.All, harmony.Id);
                    }
                }
                catch (Exception error) { failures.Add(error); }
                lock (bindingsGate)
                {
                    bindings.Remove(binding);
                    if (ReferenceEquals(active, this))
                    {
                        active = null;
                    }
                }
                if (failures.Count == 0)
                {
                    completion.TrySetResult();
                }
                else
                {
                    completion.TrySetException(new AggregateException("Video factory callback closure failed.", failures));
                }
            }
        }
    }
}
