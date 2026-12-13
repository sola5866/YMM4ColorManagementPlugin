using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vortice;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Integration.Composition;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineReads;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation;
using YukkuriMovieMaker.ItemEditor;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineOutput
{
    /// <summary>公開ソースの標準画像を、当該 Update が発行した作業フレームから作る。</summary>
    internal sealed class StandardTimelineImageConnection(HostComposition host, NativeTimelineCompositionConnection generated) : IDisposable
    {
        private static readonly object gate = new();
        private static StandardTimelineImageConnection? active;
        private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.StandardTimelineImage");
        private readonly NativeTimelineCompositionConnection timelineImages = generated;
        private readonly ConditionalWeakTable<TimelineSourceAndDevices, SourceState> sources = new();
        private bool installed;
        private volatile bool closing;
        internal Action<TimelineSourceAndDevices>? BeforeCaptureForTests;

        private sealed record CachedImage(FrameStamp Frame, ID2D1Image Image);
        private sealed record SourceChange(SourceState State, IDisposable NativeChange);
        private sealed class SourceState
        {
            internal CachedImage? Output;
            internal void Invalidate()
            {
                var previous = Output;
                Output = null;
                previous?.Image.Dispose();
            }
        }

        internal void Install()
        {
            lock (gate)
            {
                if (active is not null)
                {
                    throw new InvalidOperationException("Another host owns the standard timeline image API.");
                }

                var type = typeof(TimelineSourceAndDevices);
                var bitmap = type.GetMethod(nameof(TimelineSourceAndDevices.RenderD2D1Bitmap), [typeof(RawRectF).MakeByRefType()]);
                var output = type.GetProperty(nameof(TimelineSourceAndDevices.Output))?.GetMethod;
                var update = type.GetMethod(nameof(TimelineSourceAndDevices.Update), [typeof(TimeSpan), typeof(TimelineSourceUsage)]);
                var dispose = type.GetMethod("Dispose", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(bool)]);
                if (bitmap?.ReturnType != typeof(ID2D1Bitmap1) || output?.ReturnType != typeof(ID2D1Image)
                    || update?.ReturnType != typeof(void) || dispose?.ReturnType != typeof(void))
                {
                    throw new NotSupportedException("The standard timeline image API changed.");
                }

                foreach (var method in new[] { bitmap, output, update, dispose })
                {
                    NativeDelegateResolver.RequireUnpatched(method);
                }

                installed = true;
                active = this;
                harmony.Patch(bitmap, prefix: Prefix(nameof(RenderBitmap)), finalizer: Prefix(nameof(EndBitmapEvaluation)));
                harmony.Patch(output, prefix: Prefix(nameof(ReadOutput)));
                var beginChange = Prefix(nameof(BeginSourceChange));
                var endChange = Prefix(nameof(EndSourceChange));
                harmony.Patch(update, prefix: beginChange, finalizer: endChange);
                harmony.Patch(dispose, prefix: beginChange, finalizer: endChange);
            }
        }

        private static HarmonyMethod Prefix(string name) => new(typeof(StandardTimelineImageConnection), name);

        private static bool TryEnterSource(TimelineSourceAndDevices source,
            [NotNullWhen(true)] out StandardTimelineImageConnection? owner, [NotNullWhen(true)] out SourceState? state)
        {
            lock (gate)
            {
                owner = active;
                if (owner is null)
                {
                    state = null;
                    return false;
                }

                if (owner.closing)
                {
                    // 終了前に受け付けた取得が残っていれば、同じソースの元の Update や破棄もその後に通す。
                    if (!owner.sources.TryGetValue(source, out state))
                    {
                        return false;
                    }
                }
                else
                {
                    state = owner.sources.GetValue(source, static _ => new SourceState());
                }
            }

            // 別のソースの画像取得や Update を、ここでの GPU 完了待ちで止めない。
            Monitor.Enter(state);
            return true;
        }

        private static bool RenderBitmap(TimelineSourceAndDevices __instance, ref RawRectF __0, ref ID2D1Bitmap1 __result,
            out IDisposable? __state)
        {
            __state = EvaluationOf(__instance).EnterStandardRead()
                ?? throw new InvalidOperationException("The standard bitmap cannot be evaluated during a timeline change.");
            if (!TryEnterSource(__instance, out var owner, out var state))
            {
                return true;
            }

            try
            {
                if (owner.closing || !owner.timelineImages.TryGetStandardImageFrame(__instance, out var frame, out var canvas))
                {
                    return true;
                }

                var bounds = frame!.Info.SemanticBounds;
                __result = (ID2D1Bitmap1)owner.Capture(__instance, frame, canvas, bitmap: true);
                __0 = new RawRectF(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
                return false;
            }
            finally { Monitor.Exit(state); }
        }

        private static void EndBitmapEvaluation(IDisposable? __state) => __state?.Dispose();

        private static bool ReadOutput(TimelineSourceAndDevices __instance, ref ID2D1Image __result)
        {
            // 生の画像取得は親の並列 Update からも呼べる。ここでは変更を待たず標準 getter に任せる。
            using var evaluation = EvaluationOf(__instance).TryEnterRead();
            if (evaluation is null || !TryEnterSource(__instance, out var owner, out var state))
            {
                return true;
            }

            try
            {
                if (owner.closing || !owner.timelineImages.TryGetStandardImageFrame(__instance, out var frame, out var canvas))
                {
                    return true;
                }

                if (state.Output is not { } cached || cached.Frame != frame!.Info.Frame)
                {
                    state.Invalidate();
                    cached = new(frame!.Info.Frame, owner.Capture(__instance, frame, canvas, bitmap: false));
                    state.Output = cached;
                }
                __result = cached.Image;
                return false;
            }
            finally { Monitor.Exit(state); }
        }

        private ID2D1Image Capture(TimelineSourceAndDevices source, CompositeFrameInfo frame, TimelineFrameBounds canvas, bool bitmap)
        {
            if (host.Graphics is not { } graphics || !graphics.TryBorrowIssued(frame.Info.Context, out var route, out var use))
            {
                throw new InvalidOperationException("The standard timeline image has no drawing context.");
            }

            using (use)
            {
                if (!route!.Identity.IsCurrent(source.Devices.DeviceContext))
                {
                    throw new InvalidOperationException("The standard timeline source changed drawing contexts.");
                }

                BeforeCaptureForTests?.Invoke(source);
                var header = frame.Info;
                DirectXCompositeFrameAcquire? acquire = host.Presenter.IsNativeGraphFrame(header.Frame.Source, frame)
                    ? (Action<ICompositeFrameReadScope> consume, out ICompositeFrameSubmission? submission) =>
                        host.Presenter.TryUseNativeGraph(header.Frame.Source, header.Frame, header.Context, consume, out submission)
                    : null;
                return DirectXStandardBgra8Submission.CaptureWorking(host.Presenter, frame, canvas, route.Identity, route.Context, bitmap, acquire);
            }
        }

        private static TimelineEvaluationGate EvaluationOf(TimelineSourceAndDevices source)
            => TimelineEvaluationGate.For(NativeTimelineCompositionConnection.FindNativeTimeline(source) ?? source);

        private static void BeginSourceChange(TimelineSourceAndDevices __instance, out SourceChange? __state)
        {
            __state = null;
            var change = EvaluationOf(__instance).EnterChange();
            try
            {
                if (TryEnterSource(__instance, out _, out var state))
                {
                    try
                    {
                        state.Invalidate();
                        __state = new(state, change);
                    }
                    catch
                    {
                        Monitor.Exit(state);
                        throw;
                    }
                }
            }
            finally
            {
                if (__state is null)
                {
                    change.Dispose();
                }
            }
        }

        private static void EndSourceChange(SourceChange? __state)
        {
            if (__state is not null)
            {
                Monitor.Exit(__state.State);
                __state.NativeChange.Dispose();
            }
        }

        public void Dispose()
        {
            SourceState[] retired;
            lock (gate)
            {
                if (!installed || closing)
                {
                    return;
                }

                closing = true;
                retired = sources.Select(pair => pair.Value).ToArray();
            }

            var failures = new List<Exception>();
            foreach (var state in retired)
            {
                lock (state)
                {
                    try { state.Invalidate(); }
                    catch (Exception error) { failures.Add(error); }
                }
            }

            lock (gate)
            {
                try { harmony.UnpatchAll(harmony.Id); }
                catch (Exception error) { failures.Add(error); }
                sources.Clear();
                active = null;
                installed = false;
            }
            if (failures.Count != 0)
            {
                throw new AggregateException("Standard timeline image API could not close.", failures);
            }
        }
    }
}
