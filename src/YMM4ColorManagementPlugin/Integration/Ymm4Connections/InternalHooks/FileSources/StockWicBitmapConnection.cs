using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.HostLifecycle;
using YMM4ColorManagementPlugin.Integration.Sources.FileInputs;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using HarmonyLib;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Bindings.ImageAcquisition;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;
using YMM4ColorManagementPlugin.Integration.Sources;
using YMM4ColorManagementPlugin.Rendering.DirectX;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FileSources
{
    /// <summary>標準画像ファクトリーが実際に選んだプロバイダーの呼び出しを観測します。
    /// プロバイダーの順序を維持し、管理原画を持つビットマップは素材を開くたびに取得し直します。</summary>
    internal sealed class StockWicBitmapConnection : IDisposable
    {
        private static readonly object bindingGate = new(); private static readonly Dictionary<long, StockWicBitmapConnection> bindings = [];
        private static StockWicBitmapConnection? active; private static long nextBinding;
        private readonly object gate = new(); private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.StockWic");
        private readonly StockBitmapProvenance provenance;
        private readonly ConditionalWeakTable<IImageFileSourcePlugin, object> providerGates = new();
        private readonly Func<string, YMM4ColorManagementPlugin.PluginApi.Bindings.ImageAcquisition.OriginalImageAcquisition?>? acquireOriginal;
        private readonly Func<IImageFileSourcePlugin, IGraphicsDevicesAndContext, string, ID2D1Bitmap?>? createPublicOriginal;
        private readonly AsyncLocal<Invocation?> mainInvocation = new();
        private readonly Func<bool> admissionOpen;
        private readonly Func<IGraphicsDevicesAndContext, Func<bool>> captureReceiver;
        internal bool IsSelectedMainCreation(object provider, object graphics, string path)
            => mainInvocation.Value is { Closed: false } call && call.Thread == Environment.CurrentManagedThreadId &&
                ReferenceEquals(call.MainProvider, provider) && ReferenceEquals(call.Graphics, graphics) && call.Path == path;
        internal object CreateMain(object provider, object graphics, string path,
            Func<Func<(ID2D1Bitmap Bitmap, OriginalImageAcquisition Original, StockBitmapProvenance.PreparedOriginal? Prepared)>> admit)
        {
            var call = mainInvocation.Value ?? throw new InvalidOperationException("Image input has no native factory scope.");
            if (!ReferenceEquals(call.MainProvider, provider) || !ReferenceEquals(call.Graphics, graphics) || call.Path != path || call.Thread != Environment.CurrentManagedThreadId || call.Connected || call.Closed)
            {
                throw new InvalidOperationException("Image input factory scope differs or was consumed.");
            }

            Func<(ID2D1Bitmap Bitmap, OriginalImageAcquisition Original, StockBitmapProvenance.PreparedOriginal? Prepared)> create;
            lock (gate)
            {
                if (closing || !admissionOpen())
                {
                    throw new NativeOwnerRetiredException("Image generation is stopping.");
                }

                create = admit();
                call.Connected = true;
            }
            var result = create();
            call.MainBitmap = result.Bitmap;
            call.Original = result.Original;
            call.Prepared = result.Prepared;
            call.OriginalRequested = true;
            return result.Bitmap;
        }
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Exception> failures = [];
        private readonly List<ID2D1Bitmap> failedReturns = [];
        internal Action<ID2D1Bitmap>? BeforeObserveForTests
        {
            get; set;
        }
        internal Action<ID2D1Bitmap>? DisposeFailedReturnForTests
        {
            get; set;
        }
        private long binding; private int calls; private bool installing, closing, closeStarted, claimed, unpatched;
        private MethodInfo factoryCall = null!; private Type wicType = null!;
        private static readonly Type bitmapResource = typeof(IImageFileSource).Assembly.GetType("YukkuriMovieMaker.Plugin.BitmapResource", true)!;
        private static readonly PropertyInfo resourceBitmap = bitmapResource.GetProperty("Bitmap", BindingFlags.Instance | BindingFlags.Public)
            ?? throw new NotSupportedException("Stock bitmap resource getter unavailable.");
        internal Task CpuClosure => completion.Task;
        internal StockWicBitmapConnection(StockBitmapProvenance provenance,
            Func<string, OriginalImageAcquisition?>? acquireOriginal = null, Func<bool>? admissionOpen = null,
            Func<IGraphicsDevicesAndContext, Func<bool>>? captureReceiver = null,
            Func<IImageFileSourcePlugin, IGraphicsDevicesAndContext, string, ID2D1Bitmap?>? createPublicOriginal = null)
        {
            this.provenance = provenance;
            this.acquireOriginal = acquireOriginal;
            this.admissionOpen = admissionOpen ?? (() => true);
            this.captureReceiver = captureReceiver ?? (_ => () => true);
            this.createPublicOriginal = createPublicOriginal;
        }
        internal void Install()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (installing || claimed)
                {
                    throw new InvalidOperationException("Stock WIC observer already active.");
                }

                installing = true;
            }
            try
            {
                // PluginLoader はインスタンス一覧を公開する前に各プラグインを生成する。
                // 既に読み込まれたアセンブリの一覧から対象ファクトリーを特定する。
                // 初期化中の ImageFileSourcePlugins へ再入しない。
                var assemblies = PluginAssemblyLoader.Assemblies.ToArray();
                var targets = new List<MethodInfo>();
                // プラグインの生成や列挙をせず、確認済みの標準プロバイダーを見つける。
                // 他のパッチがある場合は従来どおり拒否する。フックは標準ファクトリーの実際の呼び出し箇所に限定する。
                // その箇所には、先に成功した外部プロバイダーの呼び出しも含まれる。
                foreach (var (name, required) in new[]{
                    ("YukkuriMovieMaker.Plugin.FileSource.WIC.WICImageFileSourcePlugin",true),
                    ("YukkuriMovieMaker.Plugin.FileSource.Psd.PsdFileSourcePlugin",false),
                    ("YukkuriMovieMaker.Plugin.FileSource.Svg.SvgWICImageFileSourcePlugin",false)})
                {
                    var candidates = assemblies.Select(assembly => assembly.GetType(name, false)).OfType<Type>().ToArray();
                    if (!required && candidates.Length == 0)
                    {
                        continue;
                    }

                    if (candidates.Length != 1)
                    {
                        throw new NotSupportedException("Unique stock image factory type unavailable: " + name);
                    }

                    var type = candidates[0];
                    if (required)
                    {
                        wicType = type;
                    }

                    var target = type.GetMethod("CreateBitmap", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly, null, [typeof(IGraphicsDevicesAndContext), typeof(string)], null);
                    if (target is null || target.ReturnType != typeof(ID2D1Bitmap) || target.IsAbstract || target.IsGenericMethod)
                    {
                        throw new NotSupportedException("Stock image factory signature changed: " + name);
                    }

                    targets.Add(target);
                }
                var factory = typeof(ImageFileSourceFactory).GetMethod(nameof(ImageFileSourceFactory.Create), [typeof(IGraphicsDevices), typeof(string)]);
                if (factory is null || !factory.IsStatic || factory.ReturnType != typeof(IImageFileSource))
                {
                    throw new NotSupportedException("Standard image factory signature changed.");
                }

                lock (bindingGate)
                {
                    if (active is not null)
                    {
                        throw new InvalidOperationException("Another Host owns stock WIC provenance.");
                    }

                    if (targets.Append(factory).Any(target => Harmony.GetPatchInfo(target)?.Owners.Count > 0))
                    {
                        throw new NotSupportedException("Foreign stock image factory patch.");
                    }

                    binding = checked(++nextBinding);
                    bindings.Add(binding, this);
                    active = this;
                    claimed = true;
                }
                factoryCall = CreateFactoryCallback(binding);
                harmony.Patch(factory, transpiler: new HarmonyMethod(typeof(StockWicBitmapConnection), nameof(FactoryTranspiler)));
                var dispose = bitmapResource.GetMethod("Dispose", BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(bool)], null);
                if (dispose is null || dispose.ReturnType != typeof(void) || !dispose.IsVirtual || dispose.IsAbstract || dispose.IsGenericMethod
                    || resourceBitmap.PropertyType != typeof(ID2D1Bitmap) || resourceBitmap.GetMethod is not { IsPublic: true })
                {
                    throw new NotSupportedException("Stock bitmap resource lifetime contract changed.");
                }

                if (Harmony.GetPatchInfo(dispose)?.Owners.Count > 0)
                {
                    throw new NotSupportedException("Foreign stock bitmap resource patch.");
                }

                harmony.Patch(dispose, prefix: new HarmonyMethod(typeof(StockWicBitmapConnection), nameof(ResourceDisposePrefix)));
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closing, this);
                }
            }
            catch { lock (gate) { closing = true; } Close(); throw; }
            finally { lock (gate) { installing = false; } StartClose(); }
        }
        private static IEnumerable<CodeInstruction> FactoryTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var target = typeof(IImageFileSourcePlugin).GetMethod(nameof(IImageFileSourcePlugin.CreateBitmap), [typeof(IGraphicsDevicesAndContext), typeof(string)])
                ?? throw new NotSupportedException("Standard image provider call unavailable.");
            var codes = instructions.Select(code => new CodeInstruction(code)).ToList();
            var calls = codes.Where(code => code.Calls(target)).ToArray();
            if (calls.Length != 1)
            {
                throw new NotSupportedException("Standard image factory provider call count changed.");
            }

            MethodInfo callback;
            lock (bindingGate)
            {
                callback = active?.factoryCall ?? throw new InvalidOperationException("Image factory observation has no owner.");
            }

            calls[0].opcode = OpCodes.Call;
            calls[0].operand = callback;

            var cacheMethod = typeof(CacheProvider).GetMethod(nameof(CacheProvider.TryGetValue))!.MakeGenericMethod(bitmapResource);
            var lookup = codes.FindIndex(code => code.Calls(cacheMethod));
            if (lookup < 1 || lookup + 1 >= codes.Count || codes.FindLastIndex(code => code.Calls(cacheMethod)) != lookup
                || (codes[lookup - 1].opcode != OpCodes.Ldloca_S && codes[lookup - 1].opcode != OpCodes.Ldloca)
                || (codes[lookup + 1].opcode != OpCodes.Brfalse_S && codes[lookup + 1].opcode != OpCodes.Brfalse))
            {
                throw new NotSupportedException("Standard image factory cache boundary changed.");
            }

            var reuse = typeof(StockWicBitmapConnection).GetMethod(nameof(ReuseCachedBitmap),
                BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(bitmapResource);
            var resource = codes[lookup - 1];
            codes.InsertRange(lookup + 1, [new(resource.opcode, resource.operand), new(OpCodes.Call, reuse)]);
            return codes;
        }
        private static bool ReuseCachedBitmap<T>(bool found, ref T? resource) where T : class, IDisposable
        {
            if (!found || resource is null)
            {
                return false;
            }

            StockWicBitmapConnection? owner;
            lock (bindingGate)
            {
                owner = active;
            }

            if (owner is null || resourceBitmap.GetValue(resource) is not ID2D1Bitmap bitmap
                || !owner.provenance.RequiresFreshRead(bitmap))
            {
                return true;
            }

            // 原画を管理した画像と標準 WIC に委ねた画像は、開き直すときに現在のファイルで判断し直す。
            var retired = resource;
            resource = null;
            retired.Dispose();
            return false;
        }

        private static MethodInfo CreateFactoryCallback(long exact)
        {
            var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("StockImageFactoryCallbacks_" + exact), AssemblyBuilderAccess.RunAndCollect);
            var type = assembly.DefineDynamicModule("Callbacks").DefineType("Callbacks", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            var callbackType = typeof(Func<IImageFileSourcePlugin, IGraphicsDevicesAndContext, string, ID2D1Bitmap>);
            var callback = type.DefineField("Call", callbackType, FieldAttributes.Public | FieldAttributes.Static);
            var method = type.DefineMethod("InvokeProvider", MethodAttributes.Public | MethodAttributes.Static, typeof(ID2D1Bitmap), [typeof(IImageFileSourcePlugin), typeof(IGraphicsDevicesAndContext), typeof(string)]);
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, callback);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Callvirt, callbackType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Ret);
            var created = type.CreateType()!;
            created.GetField("Call")!.SetValue(null, new Func<IImageFileSourcePlugin, IGraphicsDevicesAndContext, string, ID2D1Bitmap?>((provider, devices, path) => InvokeProvider(exact, provider, devices, path)));
            return created.GetMethod("InvokeProvider")!;
        }
        private static ID2D1Bitmap? InvokeProvider(long exact, IImageFileSourcePlugin provider, IGraphicsDevicesAndContext devices, string path)
        {
            var state = Begin(exact, provider, devices, path);
            ID2D1Bitmap? bitmap = null;
            Exception? failure = null;
            var previous = state.Owner.mainInvocation.Value;
            state.Graphics = devices;
            state.Owner.mainInvocation.Value = state;
            try
            {
                try
                {
                    bitmap = state.Owner.createPublicOriginal?.Invoke(provider, devices, path);
                    if (bitmap is null)
                    {
                        state.Owner.CaptureStockOriginal(state, provider, path);
                        if (provider is IColorImageOutput output)
                        {
                            // 並行読込みで別の画像の色情報を拾わないよう、標準生成と報告を一組にする。
                            lock (state.Owner.providerGates.GetValue(provider, static _ => new object()))
                            {
                                bitmap = provider.CreateBitmap(devices, path);
                                state.OutputColor = output.OutputColor;
                            }
                        }
                        else
                        {
                            bitmap = provider.CreateBitmap(devices, path);
                        }
                    }
                }
                catch (OriginalImageRequiresStandardDecoderException error) when (provider is IOriginalImageFileSource)
                {
                    // 原画を取り直さず、ここで得た標準ビットマップを同じ生成の結果にする。
                    state.StandardWicReason = error.Message;
                    var stock = PluginLoader.ImageFileSourcePlugins.FirstOrDefault(candidate => candidate.GetType() == state.Owner.wicType);
                    bitmap = stock?.CreateBitmap(devices, path);
                }
            }
            catch (Exception error) { failure = error; }
            finally { state.Owner.mainInvocation.Value = previous; }
            var (result, observedError) = Finalizer(state, devices, bitmap, failure);
            if (observedError is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(observedError).Throw();
            }

            return result;
        }
        internal sealed class Invocation(StockWicBitmapConnection owner)
        {
            internal readonly StockWicBitmapConnection Owner = owner; internal bool Closed, OriginalRequested;
            internal IImageFileSourcePlugin? MainProvider; internal IGraphicsDevicesAndContext? Graphics; internal string? Path;
            internal ColorOutputInfo? OutputColor;
            internal ID2D1Bitmap? MainBitmap; internal bool Connected; internal readonly int Thread = Environment.CurrentManagedThreadId;
            internal System.IO.FileStream? File;
            internal YMM4ColorManagementPlugin.PluginApi.Bindings.ImageAcquisition.OriginalImageAcquisition? Original;
            internal string? OriginalFailure;
            internal string? StandardWicReason;
            internal StockBitmapProvenance.PreparedOriginal? Prepared;
            internal Func<bool>? ReceiverCurrent;
        }
        private static Invocation Begin(long exact, IImageFileSourcePlugin provider, IGraphicsDevicesAndContext devices, string path)
        {
            StockWicBitmapConnection owner;
            lock (bindingGate)
            {
                owner = bindings.TryGetValue(exact, out var found) ? found : throw new ObjectDisposedException(nameof(StockWicBitmapConnection));
            }

            Invocation invocation;
            lock (owner.gate)
            {
                if (owner.closing || !owner.admissionOpen())
                {
                    throw new NativeOwnerRetiredException("Image generation is stopping.");
                }

                invocation = new Invocation(owner)
                {
                    Path = path,
                    MainProvider = provider,
                    ReceiverCurrent = owner.captureReceiver(devices),
                };
                owner.calls++;
            }
            return invocation;
        }

        private void CaptureStockOriginal(Invocation invocation, IImageFileSourcePlugin provider, string path)
        {
            // 確認済みの WIC デコーダーに限って原画を取得する。
            // PSD、SVG と標準出力の出所は、任意の原画取得機能の利用可否や失敗から独立して扱う。
            if (provider.GetType() == wicType)
            {
                invocation.OriginalRequested = true;
                try
                {
                    if (acquireOriginal is null)
                    {
                        throw new InvalidOperationException("original-image-capture-unconfigured");
                    }

                    invocation.File = new(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Read);
                    invocation.Original = acquireOriginal(path);
                    invocation.OriginalRequested = invocation.Original is not null;
                }
                catch (OriginalImageRequiresStandardDecoderException error)
                {
                    invocation.OriginalRequested = false;
                    invocation.StandardWicReason = error.Message;
                }
                catch (Exception error) { invocation.OriginalFailure = error.GetType().Name + ":" + error.Message; }
            }
        }
        private static (ID2D1Bitmap?, Exception?) Finalizer(Invocation? __state, IGraphicsDevicesAndContext __0, ID2D1Bitmap? __result, Exception? __exception)
        {
            if (__state is null || __state.Closed)
            {
                return (__result, __exception);
            }

            __state.Closed = true;
            var owner = __state.Owner;
            var observedOriginal = false;
            try
            {
                if (__state.MainBitmap is not null && !ReferenceEquals(__result, __state.MainBitmap))
                {
                    throw new InvalidOperationException("Main image factory changed its adopted bitmap.");
                }

                if (__exception is null && __result is not null)
                {
                    RequireResultOwner(__state);
                    owner.BeforeObserveForTests?.Invoke(__result);
                    owner.provenance.Observe(__result, __0, __state.OriginalRequested
                        ? StockBitmapProvenance.InputKind.OriginalRequired : StockBitmapProvenance.InputKind.StandardCompleted,
                        __state.Path, __state.StandardWicReason, __state.OutputColor);
                    if (__state.OriginalRequested)
                    {
                        try
                        {
                            owner.provenance.ObserveOriginal(__result, __state.Original, __state.OriginalFailure, __state.Prepared);
                            observedOriginal = true;
                            __state.Original = null;
                            __state.Prepared = null;
                        }
                        catch (Exception error)
                        {
                            lock (owner.gate)
                            {
                                owner.failures.Add(error);
                            }

                            if (__state.Connected)
                            {
                                throw;
                            }
                        }
                    }
                    RequireResultOwner(__state);
                }
                return (__result, __exception);
            }
            catch (Exception error)
            {
                var errors = new List<Exception> { error };
                if (__exception is not null)
                {
                    errors.Insert(0, __exception);
                }

                if (observedOriginal && __result is not null)
                {
                    try
                    {
                        owner.provenance.ReleaseOriginal(__result);
                    }
                    catch (Exception cleanup)
                    {
                        errors.Add(cleanup);
                        lock (owner.gate)
                        {
                            owner.failures.Add(cleanup);
                        }
                    }
                }
                // 新しいビットマップはまだ BitmapResource へ渡っていない。
                // finalizer で失敗した場合はビットマップの解放を試み、解放にも失敗した場合は参照を保持する。
                if (__result is not null)
                {
                    try
                    {
                        if (owner.DisposeFailedReturnForTests is { } dispose)
                        {
                            dispose(__result);
                        }
                        else
                        {
                            __result.Dispose();
                        }
                    }
                    catch (Exception cleanup) { errors.Add(cleanup); lock (owner.gate) { owner.failedReturns.Add(__result); owner.failures.AddRange(errors); owner.closing = true; } }
                }

                return (null, errors.Count == 1 ? error : new AggregateException("Stock WIC observation and bitmap return failed.", errors));
            }
            finally
            {
                if (__state.MainBitmap is not null && !ReferenceEquals(__result, __state.MainBitmap))
                {
                    try
                    {
                        __state.MainBitmap.Dispose();
                    }
                    catch (Exception error)
                    {
                        lock (owner.gate)
                        {
                            owner.failures.Add(error);
                        }
                    }
                }

                try
                {
                    __state.Prepared?.Dispose();
                }
                catch (Exception error)
                {
                    lock (owner.gate)
                    {
                        owner.failures.Add(error);
                    }
                }
                try
                {
                    __state.Original?.Dispose();
                }
                catch (Exception error)
                {
                    lock (owner.gate)
                    {
                        owner.failures.Add(error);
                    }
                }
                try
                {
                    __state.File?.Dispose();
                }
                catch (Exception error)
                {
                    lock (owner.gate)
                    {
                        owner.failures.Add(error);
                    }
                }
                lock (owner.gate)
                {
                    owner.calls--;
                    owner.CompleteIfDrained();
                }
                owner.StartClose();
            }
        }
        private static void RequireResultOwner(Invocation state)
        {
            if (state.ReceiverCurrent?.Invoke() != true)
            {
                throw new NativeOwnerRetiredException("The image receiver closed before adopting the bitmap.");
            }
        }

        private static void ResourceDisposePrefix(object __instance)
        {
            StockWicBitmapConnection? owner;
            lock (bindingGate)
            {
                owner = active;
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
                if (resourceBitmap.GetValue(__instance) is ID2D1Bitmap bitmap)
                {
                    owner.provenance.ReleaseOriginal(bitmap);
                }
            }
            catch (Exception error)
            {
                lock (owner.gate)
                {
                    owner.failures.Add(error);
                }
            }
            finally { lock (owner.gate) { owner.calls--; owner.CompleteIfDrained(); } owner.StartClose(); }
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
                if (!closing || installing || calls != 0 || closeStarted)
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
                completion.TrySetException(new AggregateException("Stock WIC bitmap return failed.", failures));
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
