using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using System.Diagnostics;
using System.Numerics;
using YukkuriMovieMaker.Player.Video;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SharpGen.Runtime;
using Vortice.Direct2D1;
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
        private bool stockIsKnownSrgb;
        private PreviewTimelineConnections? connections;
        private IColorTimelineUpdates? updates;
        private IDisposable? registration;
        private WindowsPreviewOwner? managed;
        private PreviewFeatureStartupStatus? startup;
        internal static PreviewFeatureStartupStatus? Startup => Volatile.Read(ref active)?.startup;

        private readonly ConditionalWeakTable<object, DrawRevision> lastDraw = new();
        private sealed class DrawRevision
        {
            internal long Value;
        }
        [ThreadStatic] private static DrawCall? current;
        private sealed class DrawCall(object player, IGraphicsDevicesAndContext graphics,
            StandardDrawCall standard, DrawRevision revision, long displayRevision)
        {
            internal object Player { get; } = player;
            internal IGraphicsDevicesAndContext Graphics { get; } = graphics;
            internal StandardDrawCall Standard { get; } = standard;
            internal DrawRevision Revision { get; } = revision;
            internal long DisplayRevision { get; } = displayRevision;
            internal ID2D1Image? StockOutput;
            internal WindowsPreviewOwner.NativeManagedDraw? Direct;
            internal bool CorrectStockSrgb;
            internal (ID2D1DeviceContext Context, RenderingControls Controls)? VideoControls;
            internal bool Submitted;
            internal Result? End;
        }

        internal void PrepareDisplay()
        {
            lock (pluginGate)
            {
                if (hasPlayer || closing || registration is not null)
                {
                    return;
                }

                var available = YMM4ColorManagementPlugin.Rendering.DirectX.ColorManagement.TryGetHost();
                stockIsKnownSrgb = available.Status == ColorStatus.Unavailable;
                if (!available.TryGet(out var host) || host is not IColorTimelineUpdates timeline)
                {
                    return;
                }

                try
                {
                    registration = timeline.RegisterPreDrawReader(PrepareUpdate, RetireSource, ClosePlayer, prepareLinearDecode: true);
                }
                catch (InvalidOperationException conflict)
                {
                    Trace.WriteLine("Preview could not register for timeline updates: " + conflict.Message);
                    return;
                }

                updates = timeline;
                var enabled = PreviewSettingsService.Current.Snapshot.Features.ColorDisplayEnabled;
                if (!enabled || host.GetFeatureStatus(ColorFeature.Transforms) != ColorStatus.Success)
                {
                    startup = new(enabled, false, enabled ? "preview-common-transform-unavailable:feature-disabled" : "disabled-in-settings");
                    return;
                }

                var owner = new WindowsPreviewOwner(() => Interlocked.Increment(ref displayRevision));
                var started = owner.Start(out var reason);
                startup = new(true, started, reason);
                if (started)
                {
                    connections = new(host);
                    managed = owner;
                }
            }
        }

        private bool PrepareUpdate(ITimelineSource source, IGraphicsDevicesAndContext graphics) =>
            managed is { IsClosing: false } && PreviewSettingsService.Current.Snapshot.Features.ColorDisplayEnabled &&
            TrackManagedUpdateSource(source) && connections?.Get(source, graphics) is not null;

        private void PrepareFrame(DrawCall call, ITimelineSource source)
        {
            var graphics = call.Graphics;
            if (managed is { IsClosing: false } && connections?.Get(source, graphics) is { } connection &&
                connection.DrawOutput.OpenExternalDraw().TryGet(out var scope))
            {
                try
                {
                    call.CorrectStockSrgb = scope.Timeline.IsSrgb;
                    WindowsPreviewOwner.DeferPendingObservation(call.Player);
                    if (WindowsPreviewOwner.PrepareUpdated(scope, graphics, call.Player, out var draw))
                    {
                        call.Direct = draw;
                        return;
                    }
                }
                finally
                {
                    if (call.Direct is null)
                    {
                        scope.Dispose();
                    }
                }
            }
            else
            {
                WindowsPreviewOwner.Pulse(call.Player);
                call.CorrectStockSrgb = updates?.IsCurrentSrgb(source, graphics.DeviceContext) ?? stockIsKnownSrgb;
            }

            // 標準出力の作成にも BeginDraw が必要なため、YMM4 の描画前に確定する。
            WindowsPreviewOwner.EnsureStockFallback(call.Player);
            call.StockOutput = source.Output;
        }

        private static readonly Type Player = typeof(Timeline).Assembly.GetType("YukkuriMovieMaker.Player.TimelineVideoPlayer", true)!;
        private static readonly FieldInfo Source = FindField("timelineVideo");
        private static readonly FieldInfo Graphics = FindField("devicesAndContext");
        private static readonly FieldInfo Hwnd = FindField("targetPtr");
        private static readonly FieldInfo TimelineChanged = FindField("isTimelineChanged");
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
                Output.ReturnType != typeof(ID2D1Image) || Draw.ReturnType != typeof(void) || TimelineChanged.FieldType != typeof(bool))
            {
                throw new NotSupportedException("The YMM4 preview signature has changed.");
            }

            try
            {
                drawing.Patch(Draw, prefix: Callback(nameof(BeforeDraw)), transpiler: Callback(nameof(RewriteDraw)), finalizer: Callback(nameof(AfterDraw)));
                drawing.Patch(FindMethod("Edit"), postfix: Callback(nameof(RefreshPaused)));
                // 管理構成ではタイムラインの登録が終了を通知する。単体構成だけが Dispose を直接監視する。
                if (registration is null)
                {
                    drawing.Patch(FindMethod("Dispose", typeof(bool)), prefix: Callback(nameof(StopPlayer)));
                    var disposeSource = AccessTools.DeclaredMethod(Source.FieldType, "Dispose", [typeof(bool)])
                        ?? throw new NotSupportedException("Missing YMM4 timeline source disposal method.");
                    retirement.Patch(disposeSource, prefix: Callback(nameof(SourceDisposing)));
                }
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
            // YMM4 の finally 内にある EndDraw 結果を、映像を返した側へ渡す。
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
            // 映像の DrawImage を他のプラグインが検出できるよう、元の呼び出し命令を保持する。
            var drawImageIndex = code.IndexOf(targets.DrawImage);
            code.Insert(drawImageIndex + 1, new(OpCodes.Call, AccessTools.Method(typeof(PreviewPlayerDrawHooks), nameof(AfterVideoImage))));
            code.Insert(drawImageIndex, new(OpCodes.Call, AccessTools.Method(typeof(PreviewPlayerDrawHooks), nameof(BeforeVideoImage))));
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

            var revision = Volatile.Read(ref owner.displayRevision);
            var call = new DrawCall(__instance, graphics, new StandardDrawCall(__instance, source, graphics, display, readSource),
                owner.lastDraw.GetOrCreateValue(__instance), revision);
            owner.PrepareFrame(call, source);
            __state = current = call;
        }

        private static ID2D1Image ReadVideo(ITimelineSource source, object player)
        {
            if (current is not { } call || !ReferenceEquals(call.Player, player))
            {
                return source.Output;
            }

            if (call.Direct is not { } draw)
            {
                return call.Standard.Read(call.StockOutput!, call.CorrectStockSrgb);
            }

            return draw.Output;
        }

        private static void BeforeVideoImage()
        {
            if (current is not { Direct: { } draw } call)
            {
                return;
            }

            // YMM4 の Draw と同じデバイスコンテキストで、遅延した作業色の評価を FP32 にする。
            var context = call.Graphics.DeviceContext;
            var controls = context.RenderingControls;
            if (controls.BufferPrecision != BufferPrecision.PerChannel32Float)
            {
                call.VideoControls = (context, controls);
                context.RenderingControls = new() { BufferPrecision = BufferPrecision.PerChannel32Float, TileSize = controls.TileSize };
            }

            draw.Scope.BeginSubmission(context);
            call.Submitted = true;
        }

        private static void AfterVideoImage()
        {
            if (current is { } call)
            {
                RestoreVideoControls(call);
            }
        }

        private static void RestoreVideoControls(DrawCall call)
        {
            if (call.VideoControls is { } saved)
            {
                saved.Context.RenderingControls = saved.Controls;
                call.VideoControls = null;
            }
        }

        private static void DrawControllerShadow(ID2D1DeviceContext6 context, ID2D1Image shadow,
            BlendMode blend, Vector2? offset, Vortice.RawRectF? rectangle, InterpolationMode interpolation)
        {
            if (current?.Direct is not null)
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

                    WindowsPreviewOwner.DrawShadow(context, target, shadow, offset.Value, interpolation);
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

            var failure = __exception;
            try
            {
                // 映像描画で例外が出た場合も描画設定を戻し、後続の借用返却を行う。
                RestoreVideoControls(__state);
            }
            catch (Exception restoreFailure)
            {
                failure = failure is null ? restoreFailure : new AggregateException(failure, restoreFailure);
            }

            try
            {
                var endDrawSucceeded = __state.End is { Success: true };
                var drawSucceeded = failure is null && endDrawSucceeded;
                if (__state.Direct is { } drawing)
                {
                    drawing.Finish(__state.Submitted, __state.End, drawSucceeded);
                    if (__state.Submitted && failure is null && !endDrawSucceeded)
                    {
                        return new InvalidOperationException("Managed preview Draw ended without successful GPU submission.");
                    }
                }
                else
                {
                    __state.Standard.Complete(drawSucceeded, endDrawSucceeded);
                }

                if (drawSucceeded)
                {
                    Volatile.Write(ref __state.Revision.Value, __state.DisplayRevision);
                }

                return failure;
            }
            catch (Exception completionFailure)
            {
                return failure is null ? completionFailure : new AggregateException(failure, completionFailure);
            }
            finally { current = null; }
        }

        private static void RefreshPaused(object __instance, ref bool ___isTimelineChanged)
        {
            var owner = Volatile.Read(ref active);
            if (owner is null || !owner.players.TryGetValue(__instance, out var display) || display.Closed)
            {
                return;
            }

            WindowsPreviewOwner.Pulse(__instance);
            if (IsPlaying.GetValue(__instance) is true)
            {
                return;
            }

            var directChanged = owner.managed is not null &&
                Volatile.Read(ref owner.lastDraw.GetOrCreateValue(__instance).Value) != Volatile.Read(ref owner.displayRevision);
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
            if (__0)
            {
                Volatile.Read(ref active)?.ClosePlayer(__instance);
            }
        }

        private void ClosePlayer(object player)
        {
            if (players.TryGetValue(player, out var display))
            {
                display.Dispose();
            }
        }

        private static void SourceDisposing(object __instance, bool __0)
        {
            if (__0 && __instance is ITimelineSource source)
            {
                Volatile.Read(ref active)?.RetireSource(source);
            }
        }

        private void RetireSource(ITimelineSource source)
        {
            PlayerDisplay? display;
            lock (pluginGate)
            {
                if (!sources.TryGetValue(source, out display))
                {
                    return;
                }
            }

            try { display.RetireSource(source); }
            finally { connections?.Retire(source); }
            lock (pluginGate)
            {
                sources.Remove(source);
                UnpatchDrawingIfDrained();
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
            registration?.Dispose();
            registration = null;
            connections?.Dispose();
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
            if (managed is { } direct)
            {
                _ = CloseDirect(direct);
            }
            else
            {
                ReleaseHooks();
            }
        }

        private async Task CloseDirect(WindowsPreviewOwner direct)
        {
            try
            {
                direct.Revoke();
                await direct.TerminalCompletion.ConfigureAwait(false);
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
