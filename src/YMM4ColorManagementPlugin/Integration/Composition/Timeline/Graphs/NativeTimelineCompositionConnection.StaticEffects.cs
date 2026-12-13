using System.Numerics;
using Vortice.Direct2D1;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineInputs;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Adapters;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Sequences;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Encoding;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Project.Items;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        private const long StaticEffectCapacity = 192L * 1024 * 1024;
        private const int StaticEffectItemLimit = 8;
        private readonly Dictionary<object, StaticEffectItem> staticEffectSnapshots = new(ReferenceEqualityComparer.Instance);
        private long staticEffectBytes;
        private long lastStaticEffectSweep = Environment.TickCount64;
        internal long? StaticEffectCapacityForTests;

        private readonly record struct StaticEffectDraw(Vector3 Position, Vector2 Center, Vector2 Zoom,
            Vector3 Rotation, Matrix4x4 Camera, InterpolationMode Interpolation, double Opacity, bool Invert,
            float? PerspectiveDistance, CameraFovMode FovMode, BillboardMode Billboard)
        {
            internal static StaticEffectDraw From(DrawDescription draw)
                => new(draw.Draw, draw.CenterPoint, draw.Zoom, draw.Rotation, draw.Camera, draw.ZoomInterpolationMode,
                    draw.Opacity, draw.Invert, draw.PerspectiveDistance, draw.FovMode, draw.Billboard);
        }

        private sealed class StaticEffectPlan(HostObjectId storage, StaticColorKey sourceColor, StaticNativeEffectSettings.Step[] steps)
        {
            internal HostObjectId Storage { get; } = storage;
            internal StaticColorKey SourceColor { get; } = sourceColor;
            internal StaticNativeEffectSettings.Step[] Steps { get; } = steps;
            internal int Last => Steps.Length - 1;
            internal StaticEffectDraw[] Draws { get; } = new StaticEffectDraw[steps.Length * 2];
            internal StaticParentEffectKey? ParentKey { get; set; }

            internal bool Observe(int position, DrawDescription draw, bool output = false)
            {
                if (position > Last)
                {
                    return true;
                }

                if (draw.Controllers.Count != 0)
                {
                    return false;
                }

                Draws[position * 2 + (output ? 1 : 0)] = StaticEffectDraw.From(draw);
                return true;
            }
        }

        private sealed class StaticEffectItem
        {
            internal StaticEffectEntry? Snapshot { get; set; }
            // 親の確保を断った条件だけを残し、子の面を保持する枠を空ける。
            internal StaticEffectEntry? RejectedParent { get; set; }
        }

        private sealed class StaticEffectEntry(object root, HostObjectId source, StaticCompositeKey context, StaticEffectPlan plan,
            FrameBounds bounds, TimeSpan position)
        {
            internal object Root { get; } = root;
            internal HostObjectId Source { get; } = source;
            internal StaticCompositeKey Context { get; } = context;
            internal StaticEffectPlan Plan { get; } = plan;
            internal FrameBounds Bounds { get; } = bounds;
            internal TimeSpan LastPosition { get; set; } = position;
            internal DirectXTransformOutputLease? Pixels
            {
                get; set;
            }
            internal long Bytes
            {
                get; set;
            }
            internal long LastUsed { get; set; } = Environment.TickCount64;
            internal bool CaptureRejected
            {
                get; set;
            }
            internal bool WaitForLiveReplacement { get; set; }
            internal bool WaitingForSharedCapacity { get; set; }

            // 素材の完成画像と描画条件が一致する間、エフェクト適用済みの画素を再利用できる。
            internal bool Matches(object root, HostObjectId source, StaticCompositeKey context,
                StaticEffectPlan plan, FrameBounds bounds)
                => ReferenceEquals(Root, root)
                    && Source == source
                    && Context == context
                    && Plan.Storage == plan.Storage
                    && Plan.SourceColor == plan.SourceColor
                    && Plan.Steps.AsSpan().SequenceEqual(plan.Steps)
                    && Plan.Draws.AsSpan().SequenceEqual(plan.Draws)
                    && StaticParentEffectKey.Matches(Plan.ParentKey, plan.ParentKey)
                    && Bounds == bounds;
        }

        private static StaticEffectPlan? PlanStaticEffects(TimelineUpdateScope call, NativeEffectSequence sequence,
            ImageItem item, HostObjectId storage, EffectColorDescription color)
        {
            if (call.Scope.Token.Frame.Domain != ExecutionDomain.Preview ||
                call.ItemCompositionRoot?.NativeUsage != TimelineSourceUsage.Playing ||
                !sequence.AppliesItemTransform || color.RgbSemantics is null)
            {
                return null;
            }

            var steps = StaticNativeEffectSettings.ReadPrefix(item, sequence.Entries);
            return steps.Length != 0 ? new(storage, new StaticColorKey(color), steps) : null;
        }

        private NativeEffectUpdateResult ReuseStaticEffectOutput(TimelineUpdateScope call, EffectSequenceState active,
            StaticEffectPlan plan, NativeEffectUpdateResult result)
            => result with { Image = ReuseStaticEffectImage(call, active, plan, result.Image, active.CurrentFrameColor) };

        private ID2D1Image ReuseStaticEffectImage(TimelineUpdateScope call, EffectSequenceState active,
            StaticEffectPlan plan, ID2D1Image image, EffectColorDescription? actual, bool usedPrefixSnapshot = false)
        {
            var owner = active.NativeOwner!;
            var scope = call.Scope;
            var working = plan.ParentKey is not null;
            if (!plan.Steps.All(step => StaticNativeEffectSettings.Observe(step.Entry.Effect) == step.Settings) ||
                actual is not { RgbSemantics: { } meaning } color)
            {
                RetireStaticEffectSnapshot(owner, parentOnly: working);
                return image;
            }

            scope.Context.GetDpi(out var dpiX, out var dpiY);
            var native = scope.Context.GetImageLocalBounds(image);
            var bounds = new FrameBounds(native.Left, native.Top, native.Right, native.Bottom);
            if (dpiX != 96 || dpiY != 96 || !TryGetStaticEffectBytes(bounds, out var bytes))
            {
                if (working && StaticParentEffectSnapshotProbeForTests is { } observe)
                {
                    observe($"raster:{bounds}:{dpiX}x{dpiY}");
                }
                RetireStaticEffectSnapshot(owner, parentOnly: working);
                return image;
            }

            var root = scope.NativeAncestry[0];
            var context = ObserveStaticCompositeKey(call);
            var frame = scope.Token.Frame;
            StaticEffectEntry? entry;
            DirectXTransformOutputLease? seed = null, retired = null;
            var capture = false;
            var sharedBudgetRejected = false;
            lock (gate)
            {
                if (closing)
                {
                    return image;
                }

                if (!staticEffectSnapshots.TryGetValue(owner, out var item))
                {
                    if (staticEffectSnapshots.Count >= StaticEffectItemLimit)
                    {
                        return image;
                    }
                    staticEffectSnapshots.Add(owner, item = new());
                }

                var capacity = StaticEffectCapacityForTests ?? StaticEffectCapacity;
                if (working && item.RejectedParent is { } rejected)
                {
                    // 親へ切り替えると子の予約は返る。ほかの項目の使用量が減った場合は親を再判定する。
                    var availableAfterReplacement = capacity - staticEffectBytes + (item.Snapshot?.Bytes ?? 0);
                    if (frame.Position >= rejected.LastPosition && rejected.Matches(root, frame.Source, context, plan, bounds)
                        && (!rejected.WaitingForSharedCapacity || bytes > availableAfterReplacement))
                    {
                        rejected.LastPosition = frame.Position;
                        rejected.LastUsed = Environment.TickCount64;
                        return image;
                    }
                    item.RejectedParent = null;
                }

                entry = item.Snapshot;
                if (entry is null || working && frame.Position < entry.LastPosition
                    || !entry.Matches(root, frame.Source, context, plan, bounds))
                {
                    retired = TakeStaticEffectSnapshot(item);
                    item.Snapshot = new(root, frame.Source, context, plan, bounds, frame.Position)
                    {
                        WaitForLiveReplacement = usedPrefixSnapshot
                    };
                    entry = null;
                }
                // 前段の面が最後の描画ですでに発行されている場合は、ライブ出力へ差し替えてから後段を確定する。
                else if (entry.WaitForLiveReplacement)
                {
                    entry.WaitForLiveReplacement = false;
                    entry.LastPosition = frame.Position;
                }
                else if ((working && entry.Pixels is not null) || frame.Position != entry.LastPosition)
                {
                    entry.LastPosition = frame.Position;
                    entry.LastUsed = Environment.TickCount64;
                    if (entry.Pixels is { } pixels)
                    {
                        seed = (DirectXTransformOutputLease)pixels.Retain();
                    }
                    else if (!entry.CaptureRejected && entry.Bytes == 0 && bytes <= capacity - staticEffectBytes)
                    {
                        entry.Bytes = bytes;
                        staticEffectBytes += bytes;
                        capture = true;
                    }
                    else if (working && entry.Bytes == 0 && bytes > capacity - staticEffectBytes)
                    {
                        entry.WaitingForSharedCapacity = true;
                        item.RejectedParent = entry;
                        item.Snapshot = null;
                        sharedBudgetRejected = true;
                    }
                }
            }
            retired?.Dispose();
            if (sharedBudgetRejected)
            {
                StaticParentEffectSnapshotProbeForTests?.Invoke("budget-rejected");
            }

            var provider = working ? "native-static-parent-effect" : "native-static-effect";
            var binding = new BindingStamp(host.Generation, frame.Generation, host.Generation,
                scope.Identity.Stamp.DeviceGeneration, provider, 1);
            using (seed)
            {
                if (seed is not null)
                {
                    var reused = working
                        ? seed.TryReissueCompletedWorkingSnapshot(scope.Identity, scope.Context, frame, binding)
                        : seed.TryReissueCompletedEffectSnapshot(scope.Identity, scope.Context, frame, binding);
                    if (reused is null)
                    {
                        RetireStaticEffectSnapshot(owner, parentOnly: working);
                        return image;
                    }

                    StaticParentEffectSnapshotProbeForTests?.Invoke(working ? "hit" : "prefix:hit");
                    return OwnStaticEffectImage(call, reused);
                }
            }
            if (!capture)
            {
                return image;
            }

            DirectXTransformOutputLease? captured = null;
            try
            {
                var memoryLimit = scope.Identity.MemoryBudget?.OptionalCacheBytes ?? StaticEffectCapacity;
                if (working && StaticParentEffectBudgetForTests is { } testLimit)
                {
                    memoryLimit = Math.Min(memoryLimit, testLimit);
                }
                if (bytes > memoryLimit ||
                    bounds.Right - bounds.Left > scope.Context.MaximumBitmapSize ||
                    bounds.Bottom - bounds.Top > scope.Context.MaximumBitmapSize ||
                    !scope.Context.IsDxgiFormatSupported(Format.R32G32B32A32_Float))
                {
                    RejectStaticEffectCapture(owner, entry!);
                    if (working)
                    {
                        StaticParentEffectSnapshotProbeForTests?.Invoke("budget-rejected");
                    }
                    return image;
                }
                var definitions = working ? scope.Definitions : active.Definitions ?? scope.Definitions;
                DirectXColorEncodingFrameFactory slot;
                try
                {
                    slot = AcquireCopySlot(call, owner);
                }
                catch (Exception error) when (DirectXColorEncodingFrameFactory.IsAllocationFailure(error))
                {
                    RejectStaticEffectCapture(owner, entry!);
                    return image;
                }
                var geometry = new FrameRasterGeometry(bounds, bounds);
                if (!slot.TryPrepareOptionalRawCapture(geometry))
                {
                    RejectStaticEffectCapture(owner, entry!);
                    return image;
                }
                var effect = new EffectExecutionStamp(host.Identities.Get(owner).LocalId, host.Identities.Get(slot).LocalId,
                    host.Identities.Get(scope.ExecutionGraphics).LocalId, frame.Generation, host.Generation,
                    frame.Generation, frame.Generation, frame.Generation, call.ColorContext);
                using var raw = NativeSourceFrameInput.AcquireRgbCapture(scope.Identity, scope.Context, frame, binding,
                    color.Pixels, color.Encoding, image, geometry, provider, meaning,
                    RgbFrameDescriptionResolver.Freeze(definitions.View, color.Encoding, color.Pixels, meaning));
                host.Graphics!.TrackRoot(scope.Source.Root, raw.Completion);
                Track(raw.Completion);
                captured = (DirectXTransformOutputLease)host.Frames.RunInternalCapture(scope.Source, scope.Token, effect, raw.Input,
                    (authority, input) => slot.ExecuteCapture(authority, input, effect, null,
                        working
                            ? PreparedRgbExecution.MaterializedWorkingCopy(input.Info, definitions.View)
                            : PreparedRgbExecution.MaterializedEffectCopy(input.Info, definitions.View)));
                CheckOrdinary(active);
                if (captured.Info.DrawingBounds != bounds || captured.Info.LayoutBounds != bounds)
                {
                    RetireStaticEffectSnapshot(owner, parentOnly: working);
                    return image;
                }
                lock (gate)
                {
                    if (!closing && staticEffectSnapshots.TryGetValue(owner, out var item) && ReferenceEquals(item.Snapshot, entry))
                    {
                        entry!.Pixels = (DirectXTransformOutputLease)captured.Retain();
                    }
                }
                StaticParentEffectSnapshotProbeForTests?.Invoke(working ? "capture" : "prefix:capture");
                return OwnStaticEffectImage(call, (DirectXTransformOutputLease)captured.Retain());
            }
            catch
            {
                RetireStaticEffectSnapshot(owner, parentOnly: working);
                throw;
            }
            finally
            {
                captured?.Dispose();
            }
        }

        private static ID2D1Image OwnStaticEffectImage(TimelineUpdateScope call, DirectXTransformOutputLease owned)
        {
            call.OwnGraphDependency(owned);
            var image = owned.RetainNativeImage(call.Scope.Context);
            call.OwnGraphDependency(image);
            return image;
        }

        private static bool TryGetStaticEffectBytes(FrameBounds bounds, out long bytes)
        {
            bytes = 0;
            if (!bounds.IsValid || FrameRasterGeometry.IsEmpty(bounds) ||
                MathF.Floor(bounds.Left) != bounds.Left || MathF.Floor(bounds.Top) != bounds.Top ||
                MathF.Ceiling(bounds.Right) != bounds.Right || MathF.Ceiling(bounds.Bottom) != bounds.Bottom)
            {
                return false;
            }

            var width = (double)bounds.Right - bounds.Left;
            var height = (double)bounds.Bottom - bounds.Top;
            if (width > 8192 || height > 8192 || width * height * 16 > StaticEffectCapacity)
            {
                return false;
            }

            bytes = (long)width * (long)height * 16;
            return bytes > 0;
        }

        private void RejectStaticEffectCapture(object owner, StaticEffectEntry entry)
        {
            lock (gate)
            {
                if (!staticEffectSnapshots.TryGetValue(owner, out var item) || !ReferenceEquals(entry, item.Snapshot))
                {
                    return;
                }

                staticEffectBytes -= entry.Bytes;
                entry.Bytes = 0;
                if (entry.Plan.ParentKey is not null)
                {
                    item.RejectedParent = entry;
                    item.Snapshot = null;
                }
                else
                {
                    entry.CaptureRejected = true;
                }
            }
        }

        // 呼び出し側がgateを保持する。保持した画素の返却はgateの外で行う。
        private DirectXTransformOutputLease? TakeStaticEffectSnapshot(StaticEffectItem item)
        {
            if (item.Snapshot is not { } entry)
            {
                return null;
            }

            item.Snapshot = null;
            staticEffectBytes -= entry.Bytes;
            return entry.Pixels;
        }

        private void RetireStaticEffectSnapshot(object owner, bool parentOnly = false)
        {
            DirectXTransformOutputLease? retired = null;
            lock (gate)
            {
                if (!staticEffectSnapshots.TryGetValue(owner, out var item))
                {
                    return;
                }
                item.RejectedParent = null;
                if (!parentOnly || item.Snapshot?.Plan.ParentKey is not null)
                {
                    retired = TakeStaticEffectSnapshot(item);
                    staticEffectSnapshots.Remove(owner);
                }
                else if (item.Snapshot is null)
                {
                    staticEffectSnapshots.Remove(owner);
                }
            }

            retired?.Dispose();
        }

        private bool HasStaticParentEffectSnapshot(object owner)
        {
            lock (gate)
            {
                return staticEffectSnapshots.TryGetValue(owner, out var item) && item.Snapshot?.Plan.ParentKey is not null;
            }
        }

        private void RetireStaticParentEffectSnapshot(object owner)
            => RetireStaticEffectSnapshot(owner, parentOnly: true);

        private void RetireStaticEffectSnapshots(object? root = null)
            => RetireStaticEffectSnapshotsWhere(entry => root is null || ReferenceEquals(entry.Root, root));

        private void RetireStaticEffectSnapshotsForSource(HostObjectId source)
            => RetireStaticEffectSnapshotsWhere(entry => entry.Source == source);

        private void RetireStaticEffectSnapshotsWhere(Func<StaticEffectEntry, bool> select)
        {
            List<DirectXTransformOutputLease> retired = [];
            lock (gate)
            {
                foreach (var (owner, item) in staticEffectSnapshots)
                {
                    if (item.RejectedParent is { } rejected && select(rejected))
                    {
                        item.RejectedParent = null;
                    }
                    if (item.Snapshot is { } entry && select(entry) && TakeStaticEffectSnapshot(item) is { } pixels)
                    {
                        retired.Add(pixels);
                    }
                    if (item.Snapshot is null && item.RejectedParent is null)
                    {
                        staticEffectSnapshots.Remove(owner);
                    }
                }
            }

            List<Exception>? errors = null;
            foreach (var pixels in retired)
            {
                try
                {
                    pixels.Dispose();
                }
                catch (Exception error) { (errors ??= []).Add(error); }
            }
            if (errors is not null)
            {
                throw new AggregateException("Static effect snapshot retirement failed.", errors);
            }
        }

        private void SweepInactiveStaticEffectSnapshots()
        {
            var now = Environment.TickCount64;
            var previous = Volatile.Read(ref lastStaticEffectSweep);
            if (now - previous < 1000 || Interlocked.CompareExchange(ref lastStaticEffectSweep, now, previous) != previous)
            {
                return;
            }

            RetireStaticEffectSnapshotsWhere(entry => now - entry.LastUsed >= 1000);
        }
    }
}
