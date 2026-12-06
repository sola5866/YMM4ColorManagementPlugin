using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using HarmonyLib;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Integration.Composition;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineOutput
{
    /// <summary>同じルート更新の標準 BGRA8 を、YMM4 の Output を読む利用者に共有する。</summary>
    internal sealed class NativeTimelineOutputConnection(HostComposition host, NativeTimelineCompositionConnection generated) : IDisposable
    {
        private static readonly object gate = new();
        private static NativeTimelineOutputConnection? active;
        private static readonly MethodInfo output = TimelineRootUpdateConnection.ResolveTargets().Update.DeclaringType!
            .GetProperty("Output", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!.GetMethod!;
        private readonly NativeTimelineCompositionConnection timeline = generated;
        private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.NativeTimelineOutput");
        private readonly Dictionary<object, PublishedOutput> sources = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<object, DeferredOutput> deferred = new(ReferenceEqualityComparer.Instance);
        private readonly ConditionalWeakTable<object, DeferralRequest> requests = new();
        private bool installed;

        private sealed class DeferredOutput(FrameStamp frame, TimelineFrameBounds canvas, ExecutionContextStamp execution)
        {
            internal FrameStamp Frame { get; } = frame;
            internal TimelineFrameBounds Canvas { get; } = canvas;
            internal ExecutionContextStamp Execution { get; } = execution;
            internal int Thread { get; } = Environment.CurrentManagedThreadId;
            internal bool IsPreparing;
            internal ExceptionDispatchInfo? Failure;
        }

        private sealed record DeferralRequest(FrameStamp Frame, ExecutionContextStamp Execution, nint Context,
            int Thread, Func<bool> DisplayActive);

        internal sealed record PublishedOutput(FrameStamp Frame, int Thread, ID2D1Image Image, DirectXStandardBgra8Submission Submission);
        internal Action<FrameStamp, DirectXStandardBgra8Submission>? BeforePublishForTests;
        internal Action<object, PublishedOutput>? ReadForTests;
        internal Action<object, PublishedOutput>? ReturnedForTests;

        internal void Install()
        {
            lock (gate)
            {
                if (active is not null)
                {
                    throw new InvalidOperationException("Another host owns the native timeline Output.");
                }

                if (output.ReturnType != typeof(ID2D1Image))
                {
                    throw new NotSupportedException("The native timeline Output signature changed.");
                }

                NativeDelegateResolver.RequireUnpatched(output);
                installed = true;
                active = this;
                harmony.Patch(output, prefix: new HarmonyMethod(typeof(NativeTimelineOutputConnection), nameof(ReadOutput)));
            }
        }

        internal void RequestDeferral(object source, FrameStamp frame, ExecutionContextStamp execution,
            nint context, Func<bool> displayActive)
        {
            lock (gate)
            {
                var thread = Environment.CurrentManagedThreadId;
                var matches = sources.TryGetValue(source, out var prepared)
                    ? prepared.Frame == frame && prepared.Thread == thread
                    : deferred.TryGetValue(source, out var pending) && pending.Frame == frame && pending.Thread == thread;
                if (installed && matches)
                {
                    requests.Remove(source);
                    requests.Add(source, new(frame, execution, context, thread, displayActive));
                }
            }
        }

        internal bool TryTakeDeferral(object source, FrameStamp frame, ExecutionContextStamp execution, nint context)
        {
            DeferralRequest? request;
            lock (gate)
            {
                if (!requests.TryGetValue(source, out request))
                {
                    return false;
                }
                requests.Remove(source);
            }

            var previous = request.Frame;
            return previous.Root == frame.Root && previous.Source == frame.Source && previous.Domain == frame.Domain
                && previous.UpdateSequence < frame.UpdateSequence
                && request.Execution == execution && request.Context == context
                && request.Thread == Environment.CurrentManagedThreadId && request.DisplayActive();
        }

        internal void ForgetDeferral(object source)
        {
            lock (gate)
            {
                requests.Remove(source);
            }
        }

        internal void Defer(object source, FrameStamp frame, TimelineFrameBounds canvas, ExecutionContextStamp execution)
        {
            lock (gate)
            {
                if (!installed || sources.ContainsKey(source) || !deferred.TryAdd(source, new(frame, canvas, execution)))
                {
                    throw new InvalidOperationException("The previous timeline Output was not retired.");
                }
            }
        }

        internal void Publish(object source, FrameStamp frame, TimelineFrameBounds canvas,
            DirectXFrameIdentityOwner identity, ID2D1DeviceContext context) =>
            Prepare(source, frame, canvas, identity, context, pending: null);

        private PublishedOutput Prepare(object source, FrameStamp frame, TimelineFrameBounds canvas,
            DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, DeferredOutput? pending)
        {
            var status = host.Presenter.TryGetCurrentFrame(frame.Source, out var info);
            if (status != CompositeFrameStatus.Success || info?.Info.Frame != frame)
            {
                throw new InvalidOperationException("The standard Output has no matching completed timeline frame: " + status);
            }

            status = DirectXStandardBgra8Submission.TryPrepareWorking(host.Presenter, frame.Source, info, canvas,
                identity, context, out var submission, nativeAcquire: null);
            if (status != CompositeFrameStatus.Success || submission is null)
            {
                throw new InvalidOperationException("The standard timeline Output could not be prepared: " + status);
            }

            try
            {
                BeforePublishForTests?.Invoke(frame, submission);
                RequireCompletion(submission.Poll, "preparation");
                var published = new PublishedOutput(frame, Environment.CurrentManagedThreadId, submission.PreparedOutput, submission);
                lock (gate)
                {
                    deferred.TryGetValue(source, out var expected);
                    if (!installed || !ReferenceEquals(expected, pending) || !sources.TryAdd(source, published))
                    {
                        throw new InvalidOperationException("The timeline Output changed during preparation.");
                    }
                    deferred.Remove(source);
                }

                return published;
            }
            catch (Exception failure)
            {
                try
                {
                    submission.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                throw;
            }
        }

        private static bool ReadOutput(object __instance, ref ID2D1Image __result)
        {
            NativeTimelineOutputConnection? owner;
            PublishedOutput? image;
            DeferredOutput? pending = null;
            lock (gate)
            {
                owner = active;
                if (owner is null || owner.timeline.IsUpdating)
                {
                    return true;
                }

                if (!owner.sources.TryGetValue(__instance, out image))
                {
                    if (!owner.deferred.TryGetValue(__instance, out pending))
                    {
                        return true;
                    }

                    RequireOwnerThread(pending.Thread);
                    pending.Failure?.Throw();
                    if (pending.IsPreparing)
                    {
                        throw new InvalidOperationException("Standard timeline Output preparation was reentered.");
                    }
                    pending.IsPreparing = true;
                }
                else
                {
                    RequireOwnerThread(image.Thread);
                }
            }

            image ??= owner.PrepareDeferred(__instance, pending!);
            __result = image.Image;
            owner.ReadForTests?.Invoke(__instance, image);
            return false;
        }

        private PublishedOutput PrepareDeferred(object source, DeferredOutput pending)
        {
            try
            {
                if (host.Graphics is not { } graphics || !graphics.TryBorrowIssued(pending.Execution, out var route, out var use))
                {
                    throw new InvalidOperationException("The deferred standard timeline Output has no drawing context.");
                }

                using (use)
                {
                    return Prepare(source, pending.Frame, pending.Canvas, route!.Identity, route.Context, pending);
                }
            }
            catch (Exception failure)
            {
                lock (gate)
                {
                    pending.Failure = ExceptionDispatchInfo.Capture(failure);
                    pending.IsPreparing = false;
                }
                throw;
            }
        }

        private static void RequireOwnerThread(int thread)
        {
            if (thread != Environment.CurrentManagedThreadId)
            {
                throw new InvalidOperationException("Standard timeline Output was read on another thread.");
            }
        }

        internal void Retire(object source)
        {
            PublishedOutput? previous;
            lock (gate)
            {
                if (deferred.TryGetValue(source, out var pending))
                {
                    if (pending.IsPreparing)
                    {
                        throw new InvalidOperationException("Standard timeline Output was retired during preparation.");
                    }
                    deferred.Remove(source);
                    return;
                }

                if (!sources.Remove(source, out previous))
                {
                    return;
                }
            }

            try
            {
                // Update と Dispose は同じ所有スレッドで Draw の提出後に実行される。
                // 最後の読取りより後でクエリーを発行し、完了した面だけ返す。
                RequireCompletion(previous.Submission.CompleteConsumer, "retirement");
                ReturnedForTests?.Invoke(source, previous);
            }
            catch
            {
                previous.Submission.Dispose();
                throw;
            }
        }

        private static void RequireCompletion(Func<CompositeFrameStatus> poll, string operation)
        {
            long started = Stopwatch.GetTimestamp();
            while (true)
            {
                var status = poll();
                if (status == CompositeFrameStatus.Success)
                {
                    return;
                }

                if (status != CompositeFrameStatus.Busy)
                {
                    throw new InvalidOperationException($"Native timeline Output {operation} did not complete: {status}");
                }

                if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(10))
                {
                    throw new TimeoutException($"Native timeline Output {operation} timed out.");
                }

                Thread.Yield();
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (!installed)
                {
                    return;
                }

                var live = sources.Count;
                foreach (var item in sources.Values)
                {
                    item.Submission.Dispose();
                }

                sources.Clear();
                deferred.Clear();
                requests.Clear();
                harmony.UnpatchAll(harmony.Id);
                installed = false;
                active = null;
                if (live != 0)
                {
                    throw new InvalidOperationException("Native timeline Output retained live images at host termination; they were isolated.");
                }
            }
        }
    }
}
