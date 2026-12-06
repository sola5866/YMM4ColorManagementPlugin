// 選択済みアイテムに対する読み取りとネイティブ更新の重なりを防ぎ、同じ更新の色と画像を結び付ける。
using YMM4ColorManagementPlugin.Integration.Composition.Timeline.Graphs;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineReads;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.SourceUpdates;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YukkuriMovieMaker.ItemEditor;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        private readonly ConditionalWeakTable<EffectedItemSourceAndDevices, SelectedItemRead> selectedReadSources = new();

        private Action? BeginSelectedStandardUpdate(EffectedItemSourceAndDevices source)
        {
            if (!selectedReadSources.TryGetValue(source, out var read))
            {
                return null;
            }

            lock (read)
            {
                if (read.Closed || read.Held || read.Updating || read.Requesting && GetRequestedSource(source) is null)
                {
                    throw new InvalidOperationException("The selected item already has an update or GPU read.");
                }

                read.Updating = true;
                return read.EndUpdate;
            }
        }

        private bool CloseSelectedItem(EffectedItemSourceAndDevices source)
        {
            if (!selectedReadSources.TryGetValue(source, out var read))
            {
                return false;
            }

            lock (read)
            {
                if (read.Held || read.Updating || read.Requesting)
                {
                    throw new InvalidOperationException("The selected item already has an update or GPU read.");
                }

                if (read.Closed)
                {
                    return false;
                }

                if (read.Managed)
                {
                    CloseSource(source);
                }

                read.Closed = true;
                if (!read.Managed)
                {
                    return false;
                }
            }
            return true;
        }

        private bool UpdateSelectedItem(EffectedItemSourceAndDevices source, object inner, TimelineItemSourceDescription description)
        {
            var request = GetRequestedSource(source);
            if (request is null)
            {
                return false;
            }

            var item = SelectedItemReadConnection.Observe(source, inner);
            var nativeUse = host.Graphics!.EnterRoot(host.Identities.Get(source));
            NativeTimelineRootScopeConnection.Scope? scope = null;
            TimelineUpdateScope? call = null;
            Exception? primary = null;
            try
            {
                scope = correspondence.BeginSelectedItem(source, item.Scene.Timeline, source.Devices,
                    request.Position, request.Usage, item.Original, item.Selected, inner)
                    ?? throw new InvalidOperationException("The selected item is outside a managed project.");
                var selection = selectedReadSources.GetValue(source, _ =>
                    throw new InvalidOperationException("The selected item read was not attached."));
                lock (selection)
                {
                    selection.Managed = true;
                }

                long colorContext;
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closing, this);
                    colorContext = checked(++nextColorContext);
                }
                call = new(this, scope, colorContext, nativeUse)
                {
                    NativePosition = request.Position,
                    NativeUsage = request.Usage
                };
                current.Value = call;
                call.EnterWorkingPrecision();
                SelectedItemReadConnection.UpdateStandard(inner, description);
                call.Complete();
                return true;
            }
            catch (Exception failure)
            {
                primary = failure;
                if (call is not null)
                {
                    call.Fault(failure);
                }
                else
                {
                    scope?.Fault(failure);
                }

                throw;
            }
            finally
            {
                try
                {
                    if (call is not null)
                    {
                        call.Dispose();
                    }
                    else
                    {
                        try
                        {
                            scope?.Dispose();
                        }
                        finally { nativeUse.Dispose(); }
                    }
                }
                catch (Exception cleanup) when (primary is not null) { throw new AggregateException(primary, cleanup); }
            }
        }

        private void RememberSelectedItemColor(TimelineUpdateScope call, EffectSequenceState active)
        {
            var actual = active.CurrentFrameColor ?? throw new NotSupportedException("The selected item did not supply a current RGB description.");
            if (actual.RgbSemantics is not { Luminance: RgbLuminanceState.Absolute })
            {
                throw new NotSupportedException("The selected item did not supply resolved luminance.");
            }

            var definitions = (active.Definitions ?? call.Scope.Definitions).View;
            var header = active.Producer.Info;
            var frozen = header.ColorOrNull;
            if (frozen?.Resolved is null || !frozen.Encoding.Equals(actual.Encoding) || frozen.Pixels != actual.Pixels || frozen.Semantics != actual.RgbSemantics)
            {
                lock (workingPlans)
                {
                    frozen = workingPlans.Resolve(definitions, new(actual.Encoding, actual.Semantics), requireInverse: false)
                        .FreezeActual(actual.Semantics.ReferenceKind);
                }

                if (frozen.Pixels != actual.Pixels || frozen.Semantics != actual.RgbSemantics)
                {
                    throw new InvalidOperationException("The selected color could not be resolved from its actual frame.");
                }
            }
            call.SelectedReadColor = actual with
            {
                FrozenColor = frozen
            };
            call.OwnGraphInput((DirectXTransformOutputLease)active.Producer.Retain());
        }

        private void PublishSelectedItem(TimelineUpdateScope call)
        {
            var scope = call.Scope;
            var source = (EffectedItemSourceAndDevices)scope.Native;
            var read = GetRequestedSource(source) ?? throw new InvalidOperationException("The selected item has no current read request.");
            var color = call.SelectedReadColor ?? throw new InvalidOperationException("The selected item has no completed RGB.");
            var frame = scope.Token.Frame;
            using var marker = DirectXCompletionMarker.Acquire(scope.Identity, scope.Context);
            using var batch = marker.BeginSubmissionBatch(scope.Token.Context);
            try
            {
                foreach (var loop in call.Loops)
                {
                    loop.EnqueueNativeCompletion(batch);
                }

                foreach (var managed in call.Managed)
                {
                    managed.EnqueueNativeCompletion(batch);
                }

                if (marker.Enqueue(scope.Token.Context, batch) != CompositeFrameStatus.Success)
                {
                    throw new InvalidOperationException("The selected item GPU marker was rejected.");
                }

                batch.Submit();
                var started = Stopwatch.GetTimestamp();
                CompositeFrameStatus status;
                while ((status = marker.Poll(scope.Token.Context)) == CompositeFrameStatus.Busy)
                {
                    if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(10))
                    {
                        throw new TimeoutException("The selected item GPU update did not complete.");
                    }

                    Thread.Yield();
                }
                if (status != CompositeFrameStatus.Success)
                {
                    throw new InvalidOperationException("The selected item GPU update failed: " + status);
                }

                call.GraphUpdateCompleted = true;
                foreach (var loop in call.Loops)
                {
                    loop.CompleteNativeUpdate();
                }

                foreach (var managed in call.Managed)
                {
                    managed.CompleteNativeUpdate();
                }

                scope.RequireCurrent();
                var graph = source.Output ?? throw new InvalidOperationException("The selected item returned no native image.");
                var binding = new BindingStamp(host.Generation, frame.Generation, host.Generation,
                    scope.Identity.Stamp.DeviceGeneration, "native-selected-item", 1);
                using var output = NativeComposedRootFrame.Acquire(host.Frames, scope.Source, scope.Token, scope.Identity, scope.Context,
                    binding, graph, graph, [], marker, scope.Canvas, working: color, workingDefinitions: scope.Definitions.View,
                    ownedStorage: call.RetainGraphResources(), rgbStage: FrameStage.ProcessedRgb);
                var info = new CompositeFrameInfo(output.Info, scope.Token.Usage, scope.Settings.OutputIntentGeneration,
                    scope.Settings.DefaultSdrWhiteNits, scope.Settings.DefaultOutputProfile, "native-selected-item", false, null, "unknown", [],
                    scope.Settings.DefaultHdrPeakNits)
                {
                    ProcessingGeneration = scope.Settings.Timeline.Generation
                };
                host.Frames.StageNativeSelectedItem(scope.Source, scope.Token, (DirectXTransformOutputLease)output.Retain(), info);
                host.Frames.PublishTransforms(scope.Source, scope.Token);
                scope.Token.PublishRetirement(true);
                PreserveItemGraphs(call);
                read.Complete(info, scope.Context);
            }
            finally { marker.DisposeImagePreparation(); }
        }

        private DirectXCompositeRgbRead AcquireSelectedItem(EffectedItemSourceAndDevices source, SelectedItemRead selection,
            CompositeFrameInfo frame, Vortice.Direct2D1.ID2D1DeviceContext context)
        {
            lock (selection)
            {
                selection.Held = true;
            }

            CompositeFrameStatus Acquire(Action<ICompositeFrameReadScope> draw, out ICompositeFrameSubmission? submission)
                => host.Presenter.TryUseNativeSelectedItem(frame.Info.Frame.Source, frame.Info.Frame, frame.Info.Context, draw, out submission);
            void Return()
            {
                var completed = host.Frames.EndNativeReaderGraph(frame);
                if (completed != CompositeFrameStatus.Success)
                {
                    throw new InvalidOperationException("The selected item graph could not retire: " + completed);
                }

                ReleasePreviousItemGraphs(source);
                lock (selection)
                {
                    selection.Held = false;
                }
            }
            try
            {
                return DirectXCompositeRgbRead.Acquire(frame, context, Acquire, Return);
            }
            catch (Exception failure)
            {
                try
                {
                    Return();
                }
                catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                throw;
            }
        }
    }
}
