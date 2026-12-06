using System.Numerics;
using Vortice.Direct2D1;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.Integration.Sources;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineInputs;
using YMM4ColorManagementPlugin.Integration.VideoEffects;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Adapters;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Sequences;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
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
        private static readonly TimeSpan StaticEffectContinuity = TimeSpan.FromMilliseconds(250);
        private readonly Dictionary<object, StaticEffectEntry> staticEffectSnapshots = new(ReferenceEqualityComparer.Instance);
        private long staticEffectBytes;
        private long lastStaticEffectSweep = Environment.TickCount64;
        private long staticEffectCaptures, staticEffectHits;
        internal long StaticEffectCapturesForTests => Interlocked.Read(ref staticEffectCaptures);
        internal long StaticEffectHitsForTests => Interlocked.Read(ref staticEffectHits);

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
        {
            var owner = active.NativeOwner!;
            var scope = call.Scope;
            if (!plan.Steps.All(step => StaticNativeEffectSettings.Observe(step.Entry.Effect) == step.Settings) ||
                active.CurrentFrameColor is not { RgbSemantics: { } meaning } color)
            {
                RetireStaticEffectSnapshot(owner);
                return result;
            }

            scope.Context.GetDpi(out var dpiX, out var dpiY);
            var native = scope.Context.GetImageLocalBounds(result.Image);
            var bounds = new FrameBounds(native.Left, native.Top, native.Right, native.Bottom);
            if (dpiX != 96 || dpiY != 96 || !TryGetStaticEffectBytes(bounds, out var bytes))
            {
                RetireStaticEffectSnapshot(owner);
                return result;
            }

            var root = scope.NativeAncestry[0];
            var context = ObserveStaticCompositeKey(call);
            var frame = scope.Token.Frame;
            StaticEffectEntry? entry;
            DirectXTransformOutputLease? seed = null, retired = null;
            var capture = false;
            lock (gate)
            {
                if (closing)
                {
                    return result;
                }

                if (!staticEffectSnapshots.TryGetValue(owner, out entry) || !ReferenceEquals(entry.Root, root) ||
                    entry.Context != context || entry.Plan.Storage != plan.Storage || entry.Plan.SourceColor != plan.SourceColor ||
                    !entry.Plan.Steps.AsSpan().SequenceEqual(plan.Steps) || !entry.Plan.Draws.AsSpan().SequenceEqual(plan.Draws) ||
                    entry.Bounds != bounds || frame.Position < entry.LastPosition ||
                    frame.Position - entry.LastPosition > StaticEffectContinuity)
                {
                    retired = RemoveStaticEffectSnapshot(owner);
                    if (staticEffectSnapshots.Count < StaticEffectItemLimit)
                    {
                        staticEffectSnapshots[owner] = new(root, frame.Source, context, plan, bounds, frame.Position);
                    }

                    entry = null;
                }
                else if (frame.Position != entry.LastPosition)
                {
                    entry.LastPosition = frame.Position;
                    entry.LastUsed = Environment.TickCount64;
                    if (entry.Pixels is { } pixels)
                    {
                        seed = (DirectXTransformOutputLease)pixels.Retain();
                    }
                    else if (!entry.CaptureRejected && entry.Bytes == 0 && bytes <= StaticEffectCapacity - staticEffectBytes)
                    {
                        entry.Bytes = bytes;
                        staticEffectBytes += bytes;
                        capture = true;
                    }
                }
            }
            retired?.Dispose();

            var binding = new BindingStamp(host.Generation, frame.Generation, host.Generation,
                scope.Identity.Stamp.DeviceGeneration, "native-static-effect", 1);
            using (seed)
            {
                if (seed is not null)
                {
                    var reused = seed.TryReissueCompletedEffectSnapshot(scope.Identity, scope.Context, frame, binding);
                    if (reused is null)
                    {
                        RetireStaticEffectSnapshot(owner);
                        return result;
                    }
                    Interlocked.Increment(ref staticEffectHits);
                    return UseStaticEffectImage(call, result, reused);
                }
            }
            if (!capture)
            {
                return result;
            }

            DirectXTransformOutputLease? captured = null;
            try
            {
                if (bytes > (scope.Identity.MemoryBudget?.OptionalCacheBytes ?? StaticEffectCapacity) ||
                    bounds.Right - bounds.Left > scope.Context.MaximumBitmapSize ||
                    bounds.Bottom - bounds.Top > scope.Context.MaximumBitmapSize ||
                    !scope.Context.IsDxgiFormatSupported(Format.R32G32B32A32_Float))
                {
                    RejectStaticEffectCapture(owner, entry!);
                    return result;
                }
                var definitions = active.Definitions ?? scope.Definitions;
                DirectXColorEncodingFrameFactory slot;
                try
                {
                    slot = AcquireCopySlot(call, owner);
                }
                catch (Exception error) when (DirectXColorEncodingFrameFactory.IsAllocationFailure(error))
                {
                    RejectStaticEffectCapture(owner, entry!);
                    return result;
                }
                if (!slot.TryPrepareOptionalRawCapture(new FrameRasterGeometry(bounds, bounds)))
                {
                    RejectStaticEffectCapture(owner, entry!);
                    return result;
                }
                var effect = new EffectExecutionStamp(host.Identities.Get(owner).LocalId, host.Identities.Get(slot).LocalId,
                    host.Identities.Get(scope.ExecutionGraphics).LocalId, frame.Generation, host.Generation,
                    frame.Generation, frame.Generation, frame.Generation, call.ColorContext);
                using var raw = NativeSourceFrameInput.Acquire(scope.Identity, scope.Context, frame, binding,
                    color.Pixels, color.Encoding, result.Image, result.Image, "native-static-effect", meaning,
                    RgbFrameDescriptionResolver.Freeze(definitions.View, color.Encoding, color.Pixels, meaning));
                host.Graphics!.TrackRoot(scope.Source.Root, raw.Completion);
                Track(raw.Completion);
                captured = (DirectXTransformOutputLease)host.Frames.RunInternalCapture(scope.Source, scope.Token, effect, raw.Input,
                    (authority, input) => slot.ExecuteCapture(authority, input, effect, null,
                        PreparedRgbExecution.MaterializedEffectCopy(input.Info, definitions.View)));
                CheckOrdinary(active);
                if (captured.Info.DrawingBounds != bounds || captured.Info.LayoutBounds != bounds)
                {
                    RetireStaticEffectSnapshot(owner);
                    return result;
                }
                lock (gate)
                {
                    if (!closing && staticEffectSnapshots.TryGetValue(owner, out var current) && ReferenceEquals(current, entry))
                    {
                        current.Pixels = (DirectXTransformOutputLease)captured.Retain();
                    }
                }
                Interlocked.Increment(ref staticEffectCaptures);
                return UseStaticEffectImage(call, result, (DirectXTransformOutputLease)captured.Retain());
            }
            catch
            {
                RetireStaticEffectSnapshot(owner);
                throw;
            }
            finally
            {
                captured?.Dispose();
            }
        }

        private static NativeEffectUpdateResult UseStaticEffectImage(TimelineUpdateScope call, NativeEffectUpdateResult result,
            DirectXTransformOutputLease owned)
        {
            call.OwnGraphInput(owned);
            var image = owned.RetainNativeImage(call.Scope.Context);
            call.OwnGraphImage(image);
            return result with
            {
                Image = image
            };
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
                if (!staticEffectSnapshots.TryGetValue(owner, out var current) || !ReferenceEquals(entry, current))
                {
                    return;
                }

                staticEffectBytes -= current.Bytes;
                current.Bytes = 0;
                current.CaptureRejected = true;
            }
        }

        // 呼び出し側がgateを保持する。保持した画素の返却はgateの外で行う。
        private DirectXTransformOutputLease? RemoveStaticEffectSnapshot(object owner)
        {
            if (!staticEffectSnapshots.Remove(owner, out var removed))
            {
                return null;
            }

            staticEffectBytes -= removed.Bytes;
            return removed.Pixels;
        }

        private void RetireStaticEffectSnapshot(object owner)
        {
            DirectXTransformOutputLease? retired;
            lock (gate)
            {
                retired = RemoveStaticEffectSnapshot(owner);
            }

            retired?.Dispose();
        }

        private void RetireStaticEffectSnapshots(object? root = null)
            => RetireStaticEffectSnapshotsWhere(entry => root is null || ReferenceEquals(entry.Root, root));

        private void RetireStaticEffectSnapshotsForSource(HostObjectId source)
            => RetireStaticEffectSnapshotsWhere(entry => entry.Source == source);

        private void RetireStaticEffectSnapshotsWhere(Func<StaticEffectEntry, bool> select)
        {
            DirectXTransformOutputLease[] retired;
            lock (gate)
            {
                retired = staticEffectSnapshots.Where(pair => select(pair.Value))
                    .Select(pair => pair.Key).ToArray().Select(RemoveStaticEffectSnapshot).OfType<DirectXTransformOutputLease>().ToArray();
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
