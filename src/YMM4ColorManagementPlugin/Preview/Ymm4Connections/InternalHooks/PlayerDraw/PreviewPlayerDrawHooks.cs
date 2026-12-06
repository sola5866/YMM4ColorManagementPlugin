using System.Diagnostics;
using System.Numerics;
using YukkuriMovieMaker.Player.Video;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Preview.Connection;
using YMM4ColorManagementPlugin.Preview.Presentation;
using YMM4ColorManagementPlugin.Preview.Rendering;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Project;

namespace YMM4ColorManagementPlugin.Preview.Ymm4Connections.InternalHooks.PlayerDraw
{
    internal sealed class PreviewPlayerDrawHooks : IDisposable
    {
        private static readonly object pluginGate = new();
        private static PreviewPlayerDrawHooks? active;
        private readonly Harmony bootstrap = new("YMM4ColorManagementPlugin.Preview.Bootstrap");
        private readonly Harmony drawing = new("YMM4ColorManagementPlugin.Preview.Draw");
        private readonly Harmony retirement = new("YMM4ColorManagementPlugin.Preview.Retirement");
        private readonly ConditionalWeakTable<object, PlayerDisplay> players = new();
        private readonly Dictionary<object, PlayerDisplay> sources = new(ReferenceEqualityComparer.Instance);
        private readonly List<WeakReference<PlayerDisplay>> displays = [];
        private bool installed, unavailable, disposed, closing, hasPlayer;
        private long displayRevision;
        private readonly ConditionalWeakTable<object, DrawRevision> lastDraw = new();
        private sealed class DrawRevision
        {
            internal long Value;
        }
        [ThreadStatic] private static DrawCall? current;
        private sealed class DrawCall(object player, StandardDrawCall standard)
        {
            internal object Player { get; } = player;
            internal StandardDrawCall Standard { get; } = standard;
            internal ID2D1Image? StockOutput;
            internal ID2D1Image? DirectOutput;
            internal Action<bool, bool>? DirectFinish;
            internal bool CorrectStockSrgb;
            internal bool Submitted;
            internal Result? End;
        }

        internal void PrepareDisplay()
        {
            lock (pluginGate)
            {
                if (!hasPlayer && !closing)
                {
                    PreviewDisplayConnection.Prepare(() => Interlocked.Increment(ref displayRevision), TrackManagedUpdateSource);
                }
            }
        }
        private static readonly Type Player = typeof(Timeline).Assembly.GetType("YukkuriMovieMaker.Player.TimelineVideoPlayer", true)!;
        private static readonly FieldInfo Source = FindField("timelineVideo");
        private static readonly FieldInfo Graphics = FindField("devicesAndContext");
        private static readonly FieldInfo Hwnd = FindField("targetPtr");
        private static readonly MethodInfo Output = Source.FieldType.GetProperty("Output")!.GetMethod!;
        private static readonly MethodInfo Draw = FindMethod("Draw");
        private static readonly PropertyInfo IsPlaying = Player.GetProperty("IsPlaying")!;

        internal PreviewPlayerDrawHooks()
        {
            lock (pluginGate)
            {
                if (active is not null)
                {
                    throw new InvalidOperationException("Standard preview is already initialized.");
                }

                active = this;
            }
            try
            {
                var constructor = Player.GetConstructors().Single();
                bootstrap.Patch(constructor, postfix: Callback(nameof(PlayerCreated)));
            }
            catch { Dispose(); throw; }
        }

        private static readonly Func<object, object?> readSource = player => Source.GetValue(player);

        private static FieldInfo FindField(string name) => Player.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            ?? throw new NotSupportedException("Missing YMM4 player field " + name);
        private static MethodInfo FindMethod(string name, params Type[] parameters) => Player.GetMethod(name,
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, parameters, null)
            ?? throw new NotSupportedException("Missing YMM4 player method " + name);
        private static HarmonyMethod Callback(string name) => new(typeof(PreviewPlayerDrawHooks), name);

        private static void PlayerCreated(object __instance)
        {
            lock (pluginGate)
            {
                if (active is not { disposed: false, unavailable: false, closing: false } owner)
                {
                    return;
                }

                if (!owner.hasPlayer)
                {
                    owner.PrepareDisplay();
                }

                owner.hasPlayer = true;
                if (!owner.installed)
                {
                    try
                    {
                        owner.InstallDrawing();
                    }
                    catch (Exception failure) when (failure is NotSupportedException or HarmonyException)
                    {
                        owner.unavailable = true;
                        Trace.WriteLine($"The standard ICC preview connection is unavailable: {failure.Message}");
                        return;
                    }
                }
                var state = new PlayerDisplay((nint)Hwnd.GetValue(__instance)!);
                owner.players.Add(__instance, state);
                owner.TrackDisplay(state);
            }
        }

        private void TrackDisplay(PlayerDisplay display)
        {
            displays.RemoveAll(value => !value.TryGetTarget(out _));
            displays.Add(new(display));
        }

        private void InstallDrawing()
        {
            if (Graphics.FieldType != typeof(IGraphicsDevicesAndContext) || Hwnd.FieldType != typeof(nint) ||
                !typeof(ITimelineSource).IsAssignableFrom(Source.FieldType) ||
                Output.ReturnType != typeof(ID2D1Image) || Draw.ReturnType != typeof(void) || FindField("isTimelineChanged").FieldType != typeof(bool))
            {
                throw new NotSupportedException("The YMM4 preview signature has changed.");
            }

            try
            {
                drawing.Patch(Draw, prefix: Callback(nameof(BeforeDraw)), transpiler: Callback(nameof(RewriteDraw)), finalizer: Callback(nameof(AfterDraw)));
                drawing.Patch(FindMethod("Edit"), postfix: Callback(nameof(RefreshPaused)));
                drawing.Patch(FindMethod("Dispose", typeof(bool)), prefix: Callback(nameof(StopPlayer)));
                var disposeSource = AccessTools.DeclaredMethod(Source.FieldType, "Dispose", [typeof(bool)])
                    ?? throw new NotSupportedException("Missing YMM4 timeline source disposal method.");
                retirement.Patch(disposeSource, prefix: Callback(nameof(SourceDisposing)));
                installed = true;
            }
            catch
            {
                retirement.UnpatchAll(retirement.Id);
                drawing.UnpatchAll(drawing.Id);
                throw;
            }
        }

        private bool TrackManagedUpdateSource(ITimelineSource source)
        {
            lock (pluginGate)
            {
                if (!installed || closing || disposed || !ReferenceEquals(active, this))
                {
                    return false;
                }
                if (sources.TryGetValue(source, out var known))
                {
                    return !known.Closed;
                }

                // YMM4 が新規ソースをフィールドへ置いた後、最初の Update でも照合できる。
                foreach (var entry in players)
                {
                    if (!entry.Value.Closed && ReferenceEquals(Source.GetValue(entry.Key), source))
                    {
                        sources.Add(source, entry.Value);
                        return true;
                    }
                }
                return false;
            }
        }

        private static IEnumerable<CodeInstruction> RewriteDraw(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.Select(value => new CodeInstruction(value)).ToList();
            var targets = PreviewNativeDrawContract.Require(code, Output);
            code.Insert(code.IndexOf(targets.EndDraw) + 1, new(OpCodes.Call, AccessTools.Method(typeof(PreviewPlayerDrawHooks), nameof(ObserveEndDraw))));
            if (targets.Output.blocks.Count != 0)
            {
                throw new NotSupportedException("The native Output read crosses an exception block.");
            }

            // 元の getter を呼ぶ前に分岐し、管理表示が標準画像を要求しないようにする。
            var loadPlayer = new CodeInstruction(OpCodes.Ldarg_0);
            loadPlayer.labels.AddRange(targets.Output.labels);
            targets.Output.labels.Clear();
            code.Insert(code.IndexOf(targets.Output), loadPlayer);
            targets.Output.opcode = OpCodes.Call;
            targets.Output.operand = AccessTools.Method(typeof(PreviewPlayerDrawHooks), nameof(ReadVideo));
            var shadow = PreviewNativeDrawContract.RequireControllerShadow(code);
            shadow.opcode = OpCodes.Call;
            shadow.operand = AccessTools.Method(typeof(PreviewPlayerDrawHooks), nameof(DrawControllerShadow));
            return code;
        }

        private static void BeforeDraw(object __instance, out DrawCall? __state)
        {
            __state = null;
            var owner = Volatile.Read(ref active);
            if (Source.GetValue(__instance) is not ITimelineSource source)
            {
                return;
            }

            if (owner is null || !owner.players.TryGetValue(__instance, out var display) || display.Closed ||
                Graphics.GetValue(__instance) is not IGraphicsDevicesAndContext graphics)
            {
                _ = source.Output;
                return;
            }

            if (current is not null)
            {
                throw new InvalidOperationException("The same native preview thread reentered Draw.");
            }

            lock (pluginGate)
            {
                if (!owner.disposed)
                {
                    if (owner.sources.TryGetValue(source, out var other) && !ReferenceEquals(other, display))
                    {
                        throw new InvalidOperationException("The same native source belongs to two ICC previews.");
                    }

                    owner.sources.TryAdd(source, display);
                }
            }

            if (owner.disposed)
            {
                // 切り替え前の最後の更新に遅延中の標準画像があれば、Draw の外で確定する。
                _ = source.Output;
                return;
            }

            var call = new DrawCall(__instance, new StandardDrawCall(__instance, source, graphics, display, readSource))
            {
                CorrectStockSrgb = PreviewDisplayConnection.StockIsKnownSrgb
            };
            if (PreviewDisplayConnection.Direct is { } direct)
            {
                (call.DirectOutput, call.DirectFinish, call.CorrectStockSrgb) = direct.Prepare(__instance, source, graphics);
            }

            if (call.DirectOutput is null)
            {
                // 出力が未生成なら、この Draw の BeginDraw より先に描画する。
                call.StockOutput = source.Output;
            }

            __state = current = call;
            owner.lastDraw.GetOrCreateValue(__instance).Value = Volatile.Read(ref owner.displayRevision);
        }

        private static ID2D1Image ReadVideo(ITimelineSource source, object player)
        {
            if (current is not { } call || !ReferenceEquals(call.Player, player))
            {
                return source.Output;
            }

            if (call.DirectOutput is not { } converted)
            {
                return call.Standard.Read(call.StockOutput!, call.CorrectStockSrgb);
            }

            call.Submitted = true;
            return converted;
        }

        private static void DrawControllerShadow(ID2D1DeviceContext6 context, ID2D1Image shadow,
            BlendMode blend, Vector2? offset, Vortice.RawRectF? rectangle, InterpolationMode interpolation)
        {
            if (current?.DirectFinish is not null && PreviewDisplayConnection.Direct is { } direct)
            {
                using var image = context.Target;
                using var target = image?.QueryInterfaceOrNull<ID2D1Bitmap1>();
                if (target?.PixelFormat.Format == Vortice.DXGI.Format.R16G16B16A16_Float)
                {
                    if (blend != BlendMode.Multiply || interpolation != InterpolationMode.HighQualityCubic || rectangle is not null ||
                        offset is null || target.PixelFormat.AlphaMode != Vortice.DCommon.AlphaMode.Premultiplied)
                    {
                        throw new InvalidOperationException("The FP16 controller shadow contract changed.");
                    }

                    direct.DrawShadow(context, target, shadow, offset.Value, interpolation);
                    return;
                }
            }
            context.BlendImage(shadow, blend, offset, rectangle, interpolation);
        }

        private static Result ObserveEndDraw(Result result)
        {
            if (current is { } call)
            {
                call.End = result;
            }

            return result;
        }

        private static Exception? AfterDraw(DrawCall? __state, Exception? __exception)
        {
            if (__state is null)
            {
                return __exception;
            }

            try
            {
                var endDrawSucceeded = __state.End is { Success: true };
                if (__state.DirectFinish is { } finish)
                {
                    finish(__state.Submitted, __exception is null && endDrawSucceeded);
                    if (__state.Submitted && __exception is null && !endDrawSucceeded)
                    {
                        return new InvalidOperationException("Managed preview Draw ended without successful GPU submission.");
                    }
                }
                else
                {
                    __state.Standard.Complete(__exception is null && endDrawSucceeded, endDrawSucceeded);
                }

                return __exception;
            }
            catch (Exception failure) { return __exception is null ? failure : new AggregateException(__exception, failure); }
            finally { current = null; }
        }

        private static void RefreshPaused(object __instance, ref bool ___isTimelineChanged)
        {
            var owner = Volatile.Read(ref active);
            if (owner is null || !owner.players.TryGetValue(__instance, out var display) || display.Closed)
            {
                return;
            }

            PreviewDisplayConnection.Direct?.RestoreClosing(__instance);
            if (IsPlaying.GetValue(__instance) is true)
            {
                return;
            }

            var directChanged = PreviewDisplayConnection.Direct is not null &&
                owner.lastDraw.GetOrCreateValue(__instance).Value != Volatile.Read(ref owner.displayRevision);
            if (!directChanged && !display.NeedsRefresh(Source.GetValue(__instance)))
            {
                return;
            }

            // Edit は新しいシーンの初回 Update より先に呼ばれる。
            // 本体に更新を要求し、Output を取得できる状態になってから通常の Draw を通す。
            Volatile.Write(ref ___isTimelineChanged, true);
        }

        private static void StopPlayer(object __instance, bool __0)
        {
            if (__0 && Volatile.Read(ref active)?.players.TryGetValue(__instance, out var display) == true)
            {
                display.Dispose();
            }
        }

        private static void SourceDisposing(object __instance, bool __0)
        {
            if (!__0)
            {
                return;
            }

            PreviewPlayerDrawHooks? owner;
            PlayerDisplay? display;
            lock (pluginGate)
            {
                owner = active;
                if (owner is null || !owner.sources.TryGetValue(__instance, out display))
                {
                    return;
                }
            }

            display.RetireSource(__instance);
            lock (pluginGate)
            {
                owner.sources.Remove(__instance);
                owner.UnpatchDrawingIfDrained();
            }
        }

        // 残っている更新も BeginDraw の外で標準画像を確定できるよう、ソースが閉じるまで接続を保つ。
        private void UnpatchDrawingIfDrained()
        {
            if (!disposed || sources.Count != 0)
            {
                return;
            }

            drawing.UnpatchAll(drawing.Id);
            retirement.UnpatchAll(retirement.Id);
            if (ReferenceEquals(active, this))
            {
                Volatile.Write(ref active, null);
            }
        }

        public void Dispose()
        {
            lock (pluginGate)
            {
                if (disposed || closing)
                {
                    return;
                }

                closing = true;
            }
            if (PreviewDisplayConnection.Direct is { } direct)
            {
                _ = CloseDirect(direct);
            }
            else
            {
                ReleaseHooks();
            }
        }

        private async Task CloseDirect(DirectPreviewCallbacks direct)
        {
            try
            {
                await direct.Close().ConfigureAwait(false);
                PreviewDisplayConnection.ClearDirect();
                ReleaseHooks();
            }
            catch (Exception error) { Trace.WriteLine("Preview target restoration failed: " + error); }
        }

        private void ReleaseHooks()
        {
            PlayerDisplay[] closing;
            lock (pluginGate)
            {
                disposed = true;
                closing = displays.Select(reference => reference.TryGetTarget(out var target) ? target : null).OfType<PlayerDisplay>().ToArray();
                displays.Clear();
            }
            foreach (var display in closing)
            {
                display.Dispose();
            }

            bootstrap.UnpatchAll(bootstrap.Id);
            lock (pluginGate)
            {
                UnpatchDrawingIfDrained();
            }
        }
    }
}
