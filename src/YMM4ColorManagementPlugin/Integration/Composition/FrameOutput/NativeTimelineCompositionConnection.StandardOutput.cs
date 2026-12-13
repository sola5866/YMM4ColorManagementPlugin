using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineOutput;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        internal NativeTimelineOutputConnection? NativeOutput
        {
            get; set;
        }

        private void PublishStandardOutput(TimelineUpdateScope call)
        {
            var scope = call.Scope;
            if (scope.Token.Frame.Domain == ExecutionDomain.Preview && NativeOutput is { } output)
            {
                if (call.DeferStandardOutput)
                {
                    output.Defer(scope.Native, scope.Token.Frame, scope.Canvas, scope.Token.Context);
                }
                else
                {
                    output.Publish(scope.Native, scope.Token.Frame, scope.Canvas, scope.Identity, scope.Context);
                }
            }
        }

        internal bool AllowsNativeOutput(object native)
        {
            if (!admission.HasParticipated(native))
            {
                return true;
            }

            if (current.Value is not { } call || !ReferenceEquals(call.Scope.Native, native))
            {
                return false;
            }

            call.Scope.RequireCurrent();
            return true;
        }
    }
}
