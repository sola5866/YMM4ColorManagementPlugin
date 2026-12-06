using YMM4ColorManagementPlugin.PluginApi.Effects;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.VideoEffects
{
    /// <summary>ネイティブのファクトリーフックと CPU コールバックを所有します。処理器とフレームの状態は各所有者が管理します。
    /// 採用側は所有付きのラッパーを返すまで元の処理器を借ります。失敗時は元の処理器をこの接続に残します。
    /// 正常に返った場合だけ、所有権を一度移します。</summary>
    internal sealed class EffectFactoryConnection : IDisposable
    {
        // 同じ処理器が、すでに別の有効な接続に所有されている場合がある。
        // この呼び出しでは採用を拒否し、別の接続が所有する処理器は破棄しない。
        internal sealed class ProcessorAlreadyOwnedException() : NotSupportedException("Native factory returned an already owned processor.");
        internal sealed class OriginalConsumedException(Exception cause) : Exception("Effect adapter consumed the standard processor before Host admission failed.", cause);
        private static readonly object connectionGate = new();
        private static readonly Dictionary<long, EffectFactoryConnection> bindings = [];
        private static readonly List<object> failedReturns = [];
        private static EffectFactoryConnection? current;
        private static long nextBinding;
        [ThreadStatic] private static int factoryDepth;
        [ThreadStatic] private static IVideoEffect? standardFactoryEffect;
        private static readonly MethodInfo factoryContract = typeof(IVideoEffect).GetMethod(nameof(IVideoEffect.CreateVideoEffect),
            [typeof(IGraphicsDevicesAndContext)]) ?? throw new MissingMethodException(nameof(IVideoEffect.CreateVideoEffect));
        internal static bool IsNestedFactory => factoryDepth > 1;
        internal static bool IsDelegatedFactoryRequest(IVideoEffect effect) =>
            standardFactoryEffect is not null && !ReferenceEquals(standardFactoryEffect, effect);
        private readonly object gate = new();
        private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.EffectFactories");
        private readonly Func<IVideoEffect, IGraphicsDevicesAndContext, IVideoEffectProcessor, IVideoEffectProcessor> adopt;
        private readonly Action<IVideoEffectProcessor>? rejectedReleased;
        private readonly Func<bool>? recoverEffectEnumeration;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly long binding;
        private readonly MethodInfo createAtCallSite;
        private int calls, reportedEnumerationRecovery;
        private bool installing, closing, closeStarted, claimed, unpatched, ready;
        private Exception? fault;
        internal Task CpuClosure => completion.Task;

        internal bool AreNativeCallSitesReady
        {
            get
            {
                lock (gate)
                {
                    return ready && !closing;
                }
            }
        }

        internal EffectFactoryConnection(Func<IVideoEffect, IGraphicsDevicesAndContext, IVideoEffectProcessor, IVideoEffectProcessor> adopt,
            Action<IVideoEffectProcessor>? rejectedReleased = null, Func<bool>? recoverEffectEnumeration = null)
        {
            this.adopt = adopt ?? throw new ArgumentNullException(nameof(adopt));
            this.rejectedReleased = rejectedReleased;
            this.recoverEffectEnumeration = recoverEffectEnumeration;
            binding = Interlocked.Increment(ref nextBinding);
            createAtCallSite = BuildNativeCall(binding);
        }

        internal void Install()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (installing || claimed)
                {
                    throw new InvalidOperationException("Effect factories already active.");
                }

                installing = true;
            }
            try
            {
                lock (connectionGate)
                {
                    if (current is not null)
                    {
                        throw new InvalidOperationException("Another Host owns effect factories.");
                    }

                    bindings.Add(binding, this);
                    current = this;
                    claimed = true;
                }
                if (recoverEffectEnumeration is not null)
                {
                    InstallEffectEnumerationRecovery();
                }

                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closing, this);
                    ready = true;
                }
            }
            catch (Exception error) { lock (gate) { closing = true; fault ??= error; } throw; }
            finally { lock (gate) { installing = false; } StartCloseIfReady(); }
        }

        internal void RewriteNativeCall(IEnumerable<CodeInstruction> instructions)
        {
            var sites = instructions.Where(instruction => instruction.Calls(factoryContract)).ToArray();
            if (sites is not [var create] || create.opcode != OpCodes.Callvirt)
            {
                throw new NotSupportedException("The native effect update has no unique processor creation call.");
            }

            // 呼び出し位置と評価順は標準のまま。選択済みの処理器だけを現在のカラーマネジメント更新へ渡す。
            create.opcode = OpCodes.Call;
            create.operand = createAtCallSite;
        }

        private const int InsufficientEffectBuffer = unchecked((int)0x8007007A);

        private void InstallEffectEnumerationRecovery()
        {
            var target = typeof(ID2D1Factory1).GetMethod(nameof(ID2D1Factory1.GetRegisteredEffects), Type.EmptyTypes);
            if (target?.ReturnType != typeof(Guid[]) || Harmony.GetPatchInfo(target)?.Owners.Count > 0)
            {
                return;
            }

            harmony.Patch(target, finalizer: new HarmonyMethod(typeof(EffectFactoryConnection), nameof(RecoverEffectEnumeration)));
        }

        private static Exception? RecoverEffectEnumeration(ID2D1Factory1 __instance, Exception? __exception, ref Guid[] __result)
        {
            if (__exception is not SharpGenException { HResult: InsufficientEffectBuffer })
            {
                return __exception;
            }

            EffectFactoryConnection? owner;
            lock (connectionGate)
            {
                owner = current;
            }

            if (owner?.recoverEffectEnumeration?.Invoke() != true)
            {
                return __exception;
            }

            lock (owner.gate)
            {
                if (owner.closing)
                {
                    return __exception;
                }

                owner.calls++;
            }
            try
            {
                var effects = RetryEffectEnumeration(__instance.GetRegisteredEffects);
                if (effects is null)
                {
                    return __exception;
                }

                __result = effects;
                if (Interlocked.Exchange(ref owner.reportedEnumerationRecovery, 1) == 0)
                {
                    try
                    {
                        Log.Default.Write("Color Management recovered Direct2D effect enumeration after HRESULT 0x8007007A.");
                    }
                    catch (Exception loggingError) { System.Diagnostics.Debug.WriteLine(loggingError); }
                }
                return null;
            }
            catch (Exception retryFailure)
            {
                return new AggregateException("Direct2D effect enumeration and its retry failed.", __exception, retryFailure);
            }
            finally { lock (owner.gate) { owner.calls--; owner.CompleteIfDrained(); } }
        }

        internal delegate void ReadEffectIds(Guid[] buffer, int capacity, out int returned, out int registered);

        internal static Guid[]? RetryEffectEnumeration(ReadEffectIds read)
        {
            read([], 0, out _, out var capacity);
            // 件数取得と一覧取得の間にも、ネイティブ側で登録される場合がある。
            const int maximumAttempts = 3;
            capacity = checked(capacity + 16);
            for (var attempt = 0; attempt < maximumAttempts; attempt++)
            {
                var effects = new Guid[capacity];
                var registered = capacity;
                try
                {
                    read(effects, capacity, out var returned, out registered);
                    if (returned != effects.Length)
                    {
                        Array.Resize(ref effects, returned);
                    }

                    return effects;
                }
                catch (SharpGenException error) when (error.HResult == InsufficientEffectBuffer && registered > capacity)
                {
                    capacity = Math.Max(registered, checked(capacity * 2));
                }
            }
            return null;
        }

        private static MethodInfo BuildNativeCall(long exact)
        {
            var method = new DynamicMethod("EffectFactory_" + exact, typeof(IVideoEffectProcessor),
                [typeof(IVideoEffect), typeof(IGraphicsDevicesAndContext)], typeof(EffectFactoryConnection), true);
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldc_I8, exact);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, typeof(EffectFactoryConnection).GetMethod(nameof(DispatchNativeCall), BindingFlags.Static | BindingFlags.NonPublic)!);
            il.Emit(OpCodes.Ret);
            return method;
        }

        private static IVideoEffectProcessor DispatchNativeCall(long exact, IVideoEffect effect, IGraphicsDevicesAndContext graphics)
        {
            EffectFactoryConnection? owner;
            lock (connectionGate)
            {
                bindings.TryGetValue(exact, out owner);
            }

            // 受付前・返却後の標準更新では同じファクトリーを直接呼ぶ。
            return owner is null ? effect.CreateVideoEffect(graphics) : owner.CreateSelectedProcessor(effect, graphics);
        }

        private IVideoEffectProcessor CreateSelectedProcessor(IVideoEffect effect, IGraphicsDevicesAndContext graphics)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                calls++;
            }
            factoryDepth++;
            IVideoEffectProcessor? original = null;
            IVideoEffectProcessor? owned = null;
            try
            {
                var previousEffect = standardFactoryEffect;
                standardFactoryEffect = effect;
                try
                {
                    // 外部ファクトリー内の標準処理器はその外部実装が所有する。
                    original = owned = effect.CreateVideoEffect(graphics) ?? throw new InvalidOperationException("Native factory returned no processor.");
                }
                finally { standardFactoryEffect = previousEffect; }

                owned = adopt(effect, graphics, original) ?? throw new InvalidOperationException("Factory adopter returned no processor.");
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closing, this);
                    return owned;
                }
            }
            catch (Exception error)
            {
                if (error is ProcessorAlreadyOwnedException)
                {
                    owned = null;
                }

                if (error is OriginalConsumedException && original is not null)
                {
                    owned = null;
                    rejectedReleased?.Invoke(original);
                }
                if (owned is not null)
                {
                    try
                    {
                        owned.Dispose();
                        if (ReferenceEquals(owned, original))
                        {
                            rejectedReleased?.Invoke(original!);
                        }
                    }
                    catch (Exception cleanup) { lock (connectionGate) { failedReturns.Add(owned); } throw new AggregateException(error, cleanup); }
                }
                throw;
            }
            finally
            {
                factoryDepth--;
                lock (gate)
                {
                    calls--;
                    CompleteIfDrained();
                }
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
            catch (Exception error) { lock (gate) { fault = fault is null ? error : new AggregateException(fault, error); } completion.TrySetException(fault); }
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
            if (fault is null)
            {
                completion.TrySetResult();
            }
            else
            {
                completion.TrySetException(fault);
            }
        }
        public void Dispose() => Close();
    }
}
