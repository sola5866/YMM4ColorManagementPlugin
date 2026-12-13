using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineInputs;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Sequences;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        private void ExecuteEmptyInput(TimelineUpdateScope call, object nativeOwner, ISourceOutput input,
            NativeSourceInputObservation facts, NativeEffectSequence sequence, Action<ISourceOutput> original)
        {
            var scope = call.Scope;
            var working = call.Working;
            var interpretation = ManagedInputInterpretation.Unavailable;
            var color = new EffectColorState(working.Encoding, new("native-empty", working.Encoding, false, 0),
                new([], "native-empty"), call.ColorContext, working.Semantics, interpretation);
            // 描画なしの通知に続くエフェクトをすべてスキップし、標準 Drawing には有効な空画像を渡す。
            using var empty = scope.Context.CreateCommandList();
            empty.Close();
            var active = BeginInternalGraph(call, nativeOwner, sequence, Enumerable.Range(0, sequence.Entries.Count).ToArray(),
                null, color, working, scope.Definitions, empty, null, facts.RequireCurrent, facts.Devices, completedCurrent: false);
            active.Empty = true;
            try
            {
                sequence.RequireWarmAdmission(nativeOwner, processor => RequireProcessorAdmission(processor, call, nativeOwner, facts.Devices));
                NativeSourceInputExecution.WithNativeGraph(input, empty, () => CheckOrdinary(active), original);
                if (active.Next != active.Positions.Length)
                {
                    throw new InvalidOperationException("Empty source output did not reach all effect slots.");
                }

                call.InputInterpretations[nativeOwner] = interpretation;
                if (scope.IsSelectedItem)
                {
                    call.SelectedReadColor = working;
                }
            }
            finally
            {
                call.Ordinary = null;
            }
        }
    }
}
