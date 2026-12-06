using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FileSources;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.VideoEffects;
using YMM4ColorManagementPlugin.Integration.Sources.FileInputs;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Project.Items;
using YMM4ColorManagementPlugin.Integration.Sources;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate
{
    internal interface IPrefetchPreparation : IDisposable
    {
        void Prepare(CancellationToken cancellation);
    }

    /// <summary>タスクと準備済みソースは YMM4 が所有します。
    /// 素材の先読みを、フレームの権限が必要な色処理・エフェクトの実行から切り離します。</summary>
    internal sealed class NativePrefetchPreparationConnection(Func<object, IVideoItem, bool> accepts, Func<VideoInputPolicy> videoPolicy,
        Func<object, IVideoItem, IPrefetchPreparation?>? capturePreparation = null, Func<bool>? capturePreview = null) : IDisposable
    {
        private static readonly object bindingGate = new();
        private static NativePrefetchPreparationConnection? active;
        [ThreadStatic] private static Preparation? preparing;
        private sealed class Preparation(NativePrefetchPreparationConnection owner, IVideoItem item,
            VideoInputPolicy? policy, bool isPreview)
        {
            internal readonly NativePrefetchPreparationConnection Owner = owner;
            internal readonly IVideoItem Item = item;
            internal readonly VideoInputPolicy? Policy = policy;
            internal readonly bool IsPreview = isPreview;
            internal object? Video;
        }
        private readonly object gate = new();
        private readonly Func<object, IVideoItem, bool> acceptsItem = accepts;
        private readonly Func<VideoInputPolicy> captureVideoPolicy = videoPolicy;
        private readonly Func<object, IVideoItem, IPrefetchPreparation?>? captureCpuPreparation = capturePreparation;
        private readonly CancellationTokenSource cancellation = new();
        internal static VideoInputPolicy? PreparedVideoPolicy => preparing?.Video is not null ? preparing.Policy : null;
        internal static CancellationToken PreparedCancellation => preparing?.Owner.cancellation.Token ?? default;
        internal static bool IsPreviewPreparation => preparing is { Video: not null, IsPreview: true };
        private readonly Func<bool>? isPreview = capturePreview;
        private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.NativePrefetchPreparation");
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int tasks; private bool closing, stopping, installed;
        internal static long StartedForTests, CompletedForTests, FailedForTests, DeferredEffectsForTests, RawVideoFramesForTests;
        internal static long DeferredItemUpdatesForTests;
        internal static long OptionalPreparationFailuresForTests;
        internal Task CpuClosure => completion.Task;
        private static readonly Type root = TimelineRootUpdateConnection.ResolveConstructor().DeclaringType!;
        private static readonly Type effected = EffectedSourceInputConnection.ResolveTarget().DeclaringType!.Assembly
            .GetType("YukkuriMovieMaker.Player.Video.EffectedItemSource", true)!;
        private static readonly MethodInfo preparationDelegate = NativeDelegateResolver.UniqueTarget(ResolvePrefetch(),
            method => method.ReturnType == effected && !method.IsStatic && method.GetParameters().Length == 0, "source prefetch");
        private static readonly Type closure = preparationDelegate.DeclaringType!;
        private static readonly Type jimaku = effected.Assembly.GetType("YukkuriMovieMaker.Player.Video.Items.JimakuSource", true)!;
        private static readonly PropertyInfo effectedSource = effected.GetProperty("Source", BindingFlags.Instance | BindingFlags.Public)
            ?? throw new NotSupportedException("Native prepared source boundary changed.");
        private static readonly FieldInfo closureItem = RequireField(closure, "item", typeof(IVideoItem));
        private static readonly FieldInfo effectedItem = RequireField(effected, "item", typeof(IVideoItem));
        private static FieldInfo RequireField(Type? type, string name, Type expected)
        {
            var field = type?.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return field is not null && field.FieldType == expected ? field : throw new NotSupportedException("Native prefetch field changed: " + name);
        }
        internal static MethodInfo ResolvePrefetch() => root.GetMethod("PrefetchResources", BindingFlags.NonPublic | BindingFlags.Instance,
            [typeof(int), typeof(TimelineSourceUsage)]) ?? throw new NotSupportedException("Native prefetch signature changed.");
        internal static MethodInfo ResolveEffects() => effected.GetMethod("UpdateEffects", BindingFlags.NonPublic | BindingFlags.Instance,
            [typeof(TimelineItemSourceDescription)]) ?? throw new NotSupportedException("Native preparation effect signature changed.");
        internal static MethodInfo ResolveUpdate() => effected.GetMethod("Update", BindingFlags.Public | BindingFlags.Instance,
            [typeof(TimelineItemSourceDescription)]) is { ReturnType: var result } method && result == typeof(void) ? method
            : throw new NotSupportedException("Native preparation item update signature changed.");
        private static readonly MethodInfo run = typeof(Task).GetMethods().Single(m => m.Name == nameof(Task.Run) && m.IsGenericMethodDefinition
            && m.GetParameters() is [var p] && p.ParameterType.IsGenericType && p.ParameterType.GetGenericTypeDefinition() == typeof(Func<>)
            && p.ParameterType.GenericTypeArguments[0].IsGenericParameter).MakeGenericMethod(effected);
        internal void Install()
        {
            lock (bindingGate)
            {
                if (active is not null)
                {
                    throw new InvalidOperationException("Native prefetch already owned.");
                }

                active = this;
            }
            try
            {
                var target = ResolvePrefetch();
                var effects = ResolveEffects();
                var update = ResolveUpdate();
                if (Harmony.GetPatchInfo(target)?.Owners.Count > 0 || Harmony.GetPatchInfo(effects)?.Owners.Count > 0 || Harmony.GetPatchInfo(update)?.Owners.Count > 0)
                {
                    throw new NotSupportedException("Foreign native prefetch patch.");
                }

                harmony.Patch(target, transpiler: new HarmonyMethod(typeof(NativePrefetchPreparationConnection), nameof(Rewrite)));
                harmony.Patch(effects, prefix: new HarmonyMethod(typeof(NativePrefetchPreparationConnection), nameof(UpdateEffects)));
                harmony.Patch(update, prefix: new HarmonyMethod(typeof(NativePrefetchPreparationConnection), nameof(UpdateItem)));
                lock (gate)
                {
                    installed = true;
                }
            }
            catch { lock (gate) { installed = true; closing = true; } StopIfDrained(); throw; }
        }
        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var found = code.Where(c => c.Calls(run)).ToArray();
            if (found.Length != 1)
            {
                throw new NotSupportedException("Native prefetch Task.Run shape changed.");
            }

            var owner = new CodeInstruction(OpCodes.Ldarg_0);
            owner.labels.AddRange(found[0].labels);
            found[0].labels.Clear();
            owner.blocks.AddRange(found[0].blocks);
            found[0].blocks.Clear();
            code.Insert(code.IndexOf(found[0]), owner);
            found[0].operand = typeof(NativePrefetchPreparationConnection).GetMethod(nameof(RunPrepared), BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(effected);
            return code;
        }
        private static Task<T> RunPrepared<T>(Func<T> callback, object nativeRoot)
        {
            NativePrefetchPreparationConnection? owner;
            lock (bindingGate)
            {
                owner = active;
            }

            if (owner is null || callback.Target?.GetType() != closure
                || callback.Method != preparationDelegate
                || closureItem.GetValue(callback.Target) is not IVideoItem item || !owner.acceptsItem(nativeRoot, item))
            {
                return Task.Run(callback);
            }

            var itemType = item.GetType();
            var media = itemType == typeof(ImageItem) || itemType == typeof(VideoItem);
            var policy = media ? owner.captureVideoPolicy() : null;
            var subtitle = itemType == typeof(VoiceItem);
            var preview = (itemType == typeof(VideoItem) || subtitle) && owner.isPreview?.Invoke() == true;
            var preparation = media || subtitle && preview ? owner.captureCpuPreparation?.Invoke(nativeRoot, item) : null;
            lock (owner.gate)
            {
                if (owner.closing)
                {
                    preparation?.Dispose();
                    throw new ObjectDisposedException(nameof(NativePrefetchPreparationConnection));
                }
                owner.tasks++;
            }
            try
            {
                // 特定できた標準タスクだけを抑止する。ほかの作業や前景の呼び出しには適用しない。
                // フレーム、トークン、色の発行権限は先読みに渡さない。
                if (ExecutionContext.IsFlowSuppressed())
                {
                    return Task.Run(() => owner.Prepare(callback, item, policy, preparation, preview));
                }

                using (ExecutionContext.SuppressFlow())
                {
                    return Task.Run(() => owner.Prepare(callback, item, policy, preparation, preview));
                }
            }
            catch { try { preparation?.Dispose(); } finally { owner.ReturnTask(); } throw; }
        }
        private T Prepare<T>(Func<T> callback, IVideoItem item, VideoInputPolicy? policy, IPrefetchPreparation? preparation, bool preview)
        {
            var prior = preparing;
            preparing = new(this, item, policy, preview);
            Interlocked.Increment(ref StartedForTests);
            try
            {
                T result;
                using (preparation)
                {
                    result = callback();
                    try
                    {
                        if (preparation is not null && !cancellation.IsCancellationRequested
                            && (item.GetType() != typeof(VoiceItem) || IsPreparedStockSubtitle(result, item)))
                        {
                            preparation.Prepare(cancellation.Token);
                        }
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                    catch (Exception error)
                    {
                        Interlocked.Increment(ref OptionalPreparationFailuresForTests);
                        System.Diagnostics.Trace.TraceWarning("Optional input preparation failed: {0}", error);
                    }
                }
                Interlocked.Increment(ref CompletedForTests);
                return result;
            }
            catch { Interlocked.Increment(ref FailedForTests); throw; }
            finally { preparing = prior; ReturnTask(); }
        }
        private static bool UpdateEffects(object __instance)
        {
            if (preparing is null || __instance.GetType() != effected || !ReferenceEquals(effectedItem.GetValue(__instance), preparing.Item))
            {
                return true;
            }

            Interlocked.Increment(ref DeferredEffectsForTests);
            return false;
        }
        private static bool UpdateItem(object __instance)
        {
            if (preparing is not { } current || __instance.GetType() != effected
                || !ReferenceEquals(effectedItem.GetValue(__instance), current.Item)
                || current.Item.GetType() == typeof(ImageItem) || current.Item.GetType() == typeof(VideoItem))
            {
                return true;
            }
            // 確認済みの標準 VoiceItem ソースが更新するのは字幕のグラフだけ。
            // この準備はバックグラウンドの標準経路に残す。
            // UpdateEffects は、受け付け済みの前景コールバックまでアイテム処理器の生成・実行を保留する。
            if (current.Item.GetType() == typeof(VoiceItem) && IsPreparedStockSubtitle(__instance, current.Item))
            {
                return true;
            }
            // SDK の初回生成でも、未更新のアイテムを前景のループへ渡す。
            // 対象の生成素材・合成アイテムの初回 Update を保留する。
            // エフェクトも子ルートも、受け付け済みの前景コールバックで初回の処理を行う。
            Interlocked.Increment(ref DeferredItemUpdatesForTests);
            return false;
        }
        private static bool IsPreparedStockSubtitle(object? source, IVideoItem item)
            => source?.GetType() == effected && ReferenceEquals(effectedItem.GetValue(source), item)
                && effectedSource.GetValue(source)?.GetType() == jimaku;
        internal static IDisposable? EnterVideo(object native)
        {
            if (preparing is not { } current || current.Item.GetType() != typeof(VideoItem)
                || !ReferenceEquals(NativeVideoSourceBoundary.Item.GetValue(native), current.Item))
            {
                return null;
            }

            if (current.Video is not null)
            {
                throw new InvalidOperationException("Native preparation Video Update reentered.");
            }

            current.Video = native;
            return new VideoScope(current);
        }
        private sealed class VideoScope(Preparation current) : IDisposable
        {
            private readonly int thread = Environment.CurrentManagedThreadId; private bool closed;
            public void Dispose()
            {
                if (closed)
                {
                    return;
                }

                if (thread != Environment.CurrentManagedThreadId || !ReferenceEquals(preparing, current))
                {
                    throw new InvalidOperationException("Native preparation video escaped worker.");
                }

                closed = true;
                current.Video = null;
            }
        }
        internal static bool OwnsCachedVideo(object cached) => preparing?.Video is { } video
            && ReferenceEquals(NativeVideoSourceBoundary.Source.GetValue(video), cached);
        internal static void RecordRawVideo() => Interlocked.Increment(ref RawVideoFramesForTests);
        private void ReturnTask()
        {
            lock (gate)
            {
                tasks--;
            }

            StopIfDrained();
        }
        internal Task Close()
        {
            lock (gate)
            {
                if (!closing)
                {
                    closing = true;
                    cancellation.Cancel();
                }
            }
            StopIfDrained();
            return completion.Task;
        }
        private void StopIfDrained()
        {
            lock (gate)
            {
                if (!closing || tasks != 0 || stopping)
                {
                    return;
                }

                stopping = true;
            }
            try
            {
                if (installed)
                {
                    harmony.UnpatchAll(harmony.Id);
                }

                lock (bindingGate)
                {
                    if (ReferenceEquals(active, this))
                    {
                        active = null;
                    }
                }
                cancellation.Dispose();
                completion.TrySetResult();
            }
            catch (Exception error) { completion.TrySetException(error); }
        }
        public void Dispose() => Close();
    }
}
