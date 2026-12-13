using YMM4ColorManagementPlugin.PluginApi.Effects;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.SourceUpdates;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        private void ObserveFrameBuffer(object native)
        {
            if (current.Value is null)
            {
                return;
            }

            var call = RequireCall();
            var scope = call.Scope;
            scope.RequireCurrent();
            SetWorkingFrameBufferBlack(call, native);
            if (call.Ordinary is not null || scope.Inputs.IsExecuting)
            {
                throw new InvalidOperationException("FrameBuffer requires an idle Working RGB composition callback.");
            }

            var output = FrameBufferInputConnection.ObserveOutput(native);
            var graph = output.Output;
            call.OwnGraphDependency(graph.QueryInterface<ID2D1Image>());
            var interpretation = ManagedInputInterpretation.Merge(call.InputInterpretations.Values)
                .WithProjectBasis(scope.ProjectEffectColor);
            interpretation = interpretation.WithProcessingBasis(call.Working.Encoding, call.Working.Semantics).WithoutSourcePeak();
            call.ComposedInputs.Add(output, new FrameBufferInput(this, call, native, output, graph.NativePointer, interpretation));
        }
        private DirectXTransformOutputLease CaptureFrameBuffer(TimelineUpdateScope call, object native, ID2D1Image graph)
        {
            var copy = CaptureWorkingRgb(call, graph, native, intermediate: true);
            FrameBufferConnectionQueriesSkippedForTests++;
            call.OwnGraphDependency(copy);
            call.FinalOutputs.Add(copy);
            return copy;
        }
        private sealed class FrameBufferInput(NativeTimelineCompositionConnection owner, TimelineUpdateScope call, object native, ISourceOutput output, nint graphPointer,
            ManagedInputInterpretation interpretation) : IComposedInput
        {
            private DirectXTransformOutputLease? copy;
            public DirectXTransformOutputLease? Copy => copy;
            internal void Materialize()
            {
                RequireForInput(output);
                copy ??= owner.CaptureFrameBuffer(call, native, output.Output);
            }
            public ManagedInputInterpretation InputInterpretation => interpretation;
            public void RequireForInput(ISourceOutput actual)
            {
                call.Scope.RequireCurrent();
                if (!ReferenceEquals(owner.RequireCall(), call) || !ReferenceEquals(actual, output) || !ReferenceEquals(FrameBufferInputConnection.ObserveOutput(native), actual)
                    || actual.Output.NativePointer != graphPointer || copy is not null && (copy.Info.Frame != call.Scope.Token.Frame || copy.Info.Context != call.Scope.Token.Context))
                {
                    throw new InvalidOperationException("FrameBuffer input provenance changed.");
                }
            }
        }
    }
}
