using System.Numerics;
using System.Reflection;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Player.Video.Effects;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project.Items;
using YukkuriMovieMaker.Settings;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        private readonly record struct StaticColorKey(ColorEncoding Encoding, PixelEncoding Pixels, RgbColorSemantics? RgbSemantics,
            EffectReferenceKind ReferenceKind, double ReferenceWhite, double NominalPeak)
        {
            internal StaticColorKey(EffectColorDescription color) : this(color.Encoding, color.Pixels,
                color.RgbSemantics, color.Semantics.ReferenceKind, color.Semantics.ReferenceWhiteNits, color.Semantics.NominalPeakNits)
            {
            }
        }

        private sealed record StaticImageKey(HostObjectId Item, HostObjectId Storage, StaticColorKey Color,
            int Layer, bool AlwaysOnTop, Vector3 Draw, Vector2 Center, Vector2 Zoom, Vector3 Rotation,
            Matrix4x4 Camera, Vortice.Direct2D1.InterpolationMode Interpolation, double Opacity, bool Inverted);

        private sealed record StaticCompositeKey(TimelineFrameBounds Canvas, ExecutionContextStamp Context,
            nint NativeContext, RenderingControls Controls, RenderingControls NativeControls, int Interpolation,
            ProjectColorDefinitionSnapshot Definitions, StaticColorKey Working, double SdrWhiteNits);

        private sealed record StaticCompositeSnapshot(object Root, object Child, StaticCompositeKey Key, FrameBounds Bounds,
            StaticImageKey[] Images, DirectXTransformOutputLease Pixels)
        {
            internal TimeSpan LastPosition { get; set; } = Pixels.Info.Frame.Position;
        }

        // この接続用に独立したスナップショットを一つ保持する。
        // 各フレーム出力は自分の取り分を所有し、親の描画に連動する通常の経路で返却する。
        private const long MaxStaticCompositeBytes = 128L * 1024 * 1024;
        private static readonly PropertyInfo? staticImageDrawDescription = typeof(ImageItem).Assembly
            .GetType("YukkuriMovieMaker.Player.Video.EffectedSourceOutput")?.GetProperty(nameof(DrawDescription));
        private StaticCompositeSnapshot? staticCompositeSnapshot;
        private int staticCompositeSnapshotHits;
        internal int StaticCompositeSnapshotHitsForTests => Volatile.Read(ref staticCompositeSnapshotHits);
        internal Action<string>? StaticCompositeSnapshotProbeForTests;

        private static bool CanObserveStaticComposite(TimelineUpdateScope call, Dictionary<object, IVideoItem> resources)
            => call.Parent?.Scene?.IsCompositeSnapshotCandidate == true
                && call.Scope.IsNested && call.NativeUsage == TimelineSourceUsage.Playing
                && call.Scope.Token.Frame.Domain == ExecutionDomain.Preview && call.Scope.BackgroundColor.A == 0
                && resources.Count > 0 && resources.Values.All(item => item is ImageItem);

        private static StaticImageKey? ObserveStaticImage(ImageItem item, ISourceOutput input, object effected,
            HostObjectId itemIdentity, HostObjectId storage, EffectColorDescription color)
        {
            // 標準の描画処理器が実際に使う値をスナップショットに固定する。
            // 有効な処理器の一覧は、継承エフェクトを含めて空と確認済み。
            if (item.IsClippingWithObjectAbove || item.IsZOrderEnabled || item.Blend != YukkuriMovieMaker.Project.Blend.Normal
                || item.FadeIn != 0 || item.FadeOut != 0 || item.KeyFrames.Count != 0
                || input.DrawingEffect.GetType() != typeof(DrawingEffect)
                || !IsStatic(item.X) || !IsStatic(item.Y) || !IsStatic(item.Z) || !IsStatic(item.Zoom)
                || !IsStatic(item.Rotation) || !IsStatic(item.Opacity)
                || staticImageDrawDescription?.GetValue(effected) is not DrawDescription drawing
                || drawing.Controllers.Count != 0 || color.Definitions.Count != 0)
            {
                return null;
            }

            return new(itemIdentity, storage, new StaticColorKey(color), item.Layer, item.IsAlwaysOnTop,
                drawing.Draw, drawing.CenterPoint, drawing.Zoom, drawing.Rotation, drawing.Camera,
                drawing.ZoomInterpolationMode, drawing.Opacity, drawing.Invert);

            static bool IsStatic(Animation value)
                => value.AnimationType == AnimationType.なし && value.Values.Count == 1 && double.IsFinite(value.GetFirstValue());
        }

        private static StaticCompositeKey ObserveStaticCompositeKey(TimelineUpdateScope call)
        {
            var scope = call.Scope;
            return new(scope.Canvas,
                scope.Identity.Stamp, scope.NativeContext.NativePointer, scope.Context.RenderingControls, scope.NativeContext.RenderingControls,
                (int)SettingsBase<YMMSettings>.Default.GetZoomMode(), scope.Definitions, new StaticColorKey(call.Working),
                scope.Settings.DefaultSdrWhiteNits);
        }

        private DirectXTransformOutputLease? TryReuseStaticComposite(TimelineUpdateScope call, StaticImageKey[] images, StaticCompositeKey key, FrameBounds observedBounds)
        {
            var scope = call.Scope;
            var frame = scope.Token.Frame;
            DirectXTransformOutputLease? cached = null;
            lock (gate)
            {
                if (StaticCompositeSnapshotProbeForTests is { } probe)
                {
                    var prior = staticCompositeSnapshot;
                    probe(prior is null ? "lookup:empty"
                        : $"lookup:child={ReferenceEquals(prior.Child, scope.Native)}:key={prior.Key == key}:images={prior.Images.AsSpan().SequenceEqual(images)}:delta={frame.Position.Ticks - prior.LastPosition.Ticks}");
                }
                if (staticCompositeSnapshot is { } entry && ReferenceEquals(entry.Child, scope.Native)
                    && entry.Key == key && entry.Images.AsSpan().SequenceEqual(images)
                    && observedBounds == entry.Bounds
                    && frame.Position >= entry.LastPosition && frame.Position - entry.LastPosition <= TimeSpan.FromMilliseconds(250))
                {
                    try
                    {
                        cached = (DirectXTransformOutputLease)entry.Pixels.Retain();
                        entry.LastPosition = frame.Position;
                    }
                    catch (ObjectDisposedException)
                    {
                        // 以前の利用側が完了を確認できず、再利用元のスナップショットが隔離されている場合がある。
                        // その項目を終了させ、新たに完了済みのスナップショットを取得する。
                    }
                }
            }
            using (cached)
            {
                if (cached is not null)
                {
                    scope.RequireCurrent();
                    var binding = new BindingStamp(host.Generation, frame.Generation, frame.Generation,
                        scope.Identity.Stamp.DeviceGeneration, "native-working-composite", 1);
                    var reused = cached.TryReissueCompletedWorkingSnapshot(scope.Identity, scope.Context, frame, binding);
                    if (reused is not null)
                    {
                        try
                        {
                            host.Frames.StageManagedRetained(scope.Source, scope.Token,
                                (ITransformOutputLease)reused.Retain(), reused.Use);
                            scope.RequireCurrent();
                            Interlocked.Increment(ref staticCompositeSnapshotHits);
                            StaticCompositeSnapshotProbeForTests?.Invoke("hit");
                            return reused;
                        }
                        catch
                        {
                            reused.Dispose();
                            throw;
                        }
                    }
                    StaticCompositeSnapshotProbeForTests?.Invoke("fallback:stale-surface");
                }
            }
            return null;
        }

        private DirectXTransformOutputLease CaptureOrReuseStaticComposite(TimelineUpdateScope call, ID2D1Image graph, bool queueRoot)
        {
            var scope = call.Scope;
            if (call.StaticImages is not { } images || call.Loops.Count != 0 || call.Managed.Count != 0)
            {
                if (call.ObserveStaticComposite)
                {
                    StaticCompositeSnapshotProbeForTests?.Invoke("fallback:incomplete-images");
                }

                RetireStaticCompositeSnapshot(scope.Native);
                return CaptureWorkingRgb(call, graph, null, scope.Native, queueRoot: queueRoot);
            }
            var nativeBounds = scope.Context.GetImageLocalBounds(graph);
            var bounds = new FrameBounds(nativeBounds.Left, nativeBounds.Top, nativeBounds.Right, nativeBounds.Bottom);
            var key = ObserveStaticCompositeKey(call);
            if (TryReuseStaticComposite(call, images, key, bounds) is { } reused)
            {
                return reused;
            }

            StaticCompositeSnapshotProbeForTests?.Invoke("capture");
            RetireStaticCompositeSnapshot();
            var captured = CaptureWorkingRgb(call, graph, null, scope.Native);
            try
            {
                var size = captured.Info.Storage;
                StaticCompositeSnapshotProbeForTests?.Invoke($"capture-size:{size.Width}x{size.Height}");
                if ((long)size.Width * size.Height <= MaxStaticCompositeBytes / 16)
                {
                    StaticCompositeSnapshot? previous = null;
                    lock (gate)
                    {
                        if (!closing)
                        {
                            previous = staticCompositeSnapshot;
                            staticCompositeSnapshot = new(scope.NativeAncestry[0], scope.Native, key, bounds, images,
                                (DirectXTransformOutputLease)captured.Retain());
                        }
                    }
                    previous?.Pixels.Dispose();
                }
                return captured;
            }
            catch
            {
                captured.Dispose();
                throw;
            }
        }

        private void RetireStaticCompositeSnapshot(object? native = null, bool includeRoot = false)
        {
            StaticCompositeSnapshot retired;
            lock (gate)
            {
                if (staticCompositeSnapshot is not { } entry
                    || native is not null && !ReferenceEquals(entry.Child, native) && !(includeRoot && ReferenceEquals(entry.Root, native)))
                {
                    return;
                }

                retired = entry;
                staticCompositeSnapshot = null;
            }
            retired.Pixels.Dispose();
        }
    }
}
