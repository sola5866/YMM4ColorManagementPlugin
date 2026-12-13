using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Adapters;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Sequences;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        internal Action<string>? StaticParentEffectSnapshotProbeForTests;
        internal long? StaticParentEffectBudgetForTests;

        internal long StaticEffectBytesForTests
        {
            get
            {
                lock (gate)
                {
                    return staticEffectBytes;
                }
            }
        }

        private sealed record StaticParentTransformKey(HostObjectId Parent, long Effect, long Processor, long Factory,
            int GroupIndex, int GroupCount, ColorImageInfo Input, ColorImageInfo Output, ColorTransformPlan Plan,
            ColorConversionConditions Conditions, StaticEffectDraw Before, StaticEffectDraw After);

        private sealed record StaticParentConversion(ColorImageInfo Input, ColorTransformPlan Plan,
            ColorConversionConditions Conditions, ColorImageInfo Output);

        private sealed record StaticParentPlacement(HostObjectId Parent, int GroupIndex, int GroupCount,
            StaticEffectDraw Before, StaticEffectDraw After);

        private sealed record StaticParentEffectKey(long TimelineGeneration, StaticParentTransformKey?[] Transforms,
            StaticParentPlacement?[] Placements, GpuEncodingProgram?[] Boundaries, StaticParentConversion?[] GroupConversions,
            GpuEncodingProgram? FinalProgram, StaticParentConversion? FinalConversion)
        {
            internal static bool Matches(StaticParentEffectKey? left, StaticParentEffectKey? right)
            {
                if (left is null || right is null)
                {
                    return left is null && right is null;
                }

                if (left.TimelineGeneration != right.TimelineGeneration
                    || !left.Transforms.AsSpan().SequenceEqual(right.Transforms)
                    || !left.Placements.AsSpan().SequenceEqual(right.Placements)
                    || !left.GroupConversions.AsSpan().SequenceEqual(right.GroupConversions)
                    || left.FinalConversion != right.FinalConversion
                    || !SameProgram(left.FinalProgram, right.FinalProgram))
                {
                    return false;
                }

                for (var i = 0; i < left.Boundaries.Length; i++)
                {
                    if (!SameProgram(left.Boundaries[i], right.Boundaries[i]))
                    {
                        return false;
                    }
                }
                return true;
            }

            private static bool SameProgram(GpuEncodingProgram? a, GpuEncodingProgram? b)
                => ReferenceEquals(a, b) || a is not null && b is not null && a.MatchesProgram(b);
        }

        private sealed class StaticParentEffectProof(StaticEffectPlan prefix, int count)
        {
            internal StaticEffectPlan Prefix { get; } = prefix;
            internal StaticParentTransformKey?[] Transforms { get; } = new StaticParentTransformKey?[count];
            internal GraphTransformObservation.Publication?[] Publications { get; } = new GraphTransformObservation.Publication?[count];
            internal StaticParentPlacement?[] Placements { get; } = new StaticParentPlacement?[count];
            internal GpuEncodingProgram?[] Boundaries { get; } = new GpuEncodingProgram?[count];
            internal StaticParentConversion?[] GroupConversions { get; } = new StaticParentConversion?[count];
            internal StaticParentConversion? FinalConversion { get; set; }
            internal bool UsedPrefixSnapshot { get; set; }
        }

        private static StaticParentEffectProof? PlanStaticParentEffects(NativeEffectSequence sequence,
            int firstParent, HostObjectId storage, EffectColorDescription color, StaticEffectPlan? prefix)
        {
            if (color.RgbSemantics is null || (prefix?.Steps.Length ?? 0) != firstParent)
            {
                return null;
            }

            for (var position = firstParent; position < sequence.Entries.Count; position++)
            {
                if (!sequence.Entries[position].IsNonCompositeGroup)
                {
                    return null;
                }
            }

            return new(prefix ?? new(storage, new StaticColorKey(color), []), sequence.Entries.Count);
        }

        private void ObserveStaticParentEffect(TimelineUpdateScope call, EffectSequenceState active, ID2D1Image input,
            DrawDescription before, NativeEffectUpdateResult result, ColorImageInfo output,
            GraphTransformObservation.Publication? publication)
        {
            if (active.Graph!.StaticParentEffects is not { } proof)
            {
                return;
            }

            var position = active.Positions[active.Next];
            var entry = active.Sequence.Entries[position];
            if (position <= proof.Prefix.Last || !entry.IsNonCompositeGroup
                || before.Controllers.Count != 0 || result.Description.Controllers.Count != 0
                || publication is not { IsCurrent: true } transform
                || transform.Input != input.NativePointer || transform.Output != result.Image.NativePointer
                || transform.Context != call.Scope.Context.NativePointer
                || transform.Info.UpdateId != GetPublicEffectUpdateId(call, active)
                || transform.Info.ImageInfo != active.PublicEffectInput
                || transform.Info.ImageInfo.Color is not RgbFrameColor || transform.Plan.Target is not RgbFrameColor
                || transform.Plan.InterpretInputAs is IccRgbFrameColor
                || transform.Info.ImageInfo.SourceDpi is { } dpi && dpi != new ColorDpi(96, 96)
                || output.Color != transform.Result.Color || output.Alpha != transform.Result.Alpha
                || output.SourceDpi != transform.Result.SourceDpi || output.Precision != transform.Result.Precision)
            {
                if (StaticParentEffectSnapshotProbeForTests is { } observe)
                {
                    observe(publication is null ? "proof:publication" :
                        $"proof:current={publication.IsCurrent}:input={publication.Input == input.NativePointer}:output={publication.Output == result.Image.NativePointer}:context={publication.Context == call.Scope.Context.NativePointer}:update={publication.Info.UpdateId == GetPublicEffectUpdateId(call, active)}:metadata={publication.Info.ImageInfo == active.PublicEffectInput}:result={publication.Result.Precision}/{output.Precision}");
                }
                InvalidateStaticParentEffects(active);
                return;
            }

            // ピーク輝度は公開側で更新できる。後続変換が読んだ値を含めて照合する。
            var stamp = active.CurrentStamp;
            proof.Transforms[position] = new(host.Identities.Get(entry.TimeSource), stamp.EffectId, stamp.ProcessorId,
                stamp.FactoryId, entry.GroupIndex, entry.GroupCount, transform.Info.ImageInfo, output,
                transform.Plan, transform.Conditions, StaticEffectDraw.From(before), StaticEffectDraw.From(result.Description));
            proof.Publications[position] = transform;
        }

        private void ObserveStaticParentPlacement(EffectSequenceState active, StaticParentEffectProof proof,
            int position, OrdinaryEffectProcessorAdapter reader, ID2D1Image input, DrawDescription before,
            NativeEffectUpdateResult result)
        {
            var entry = active.Sequence.Entries[position];
            if (!StaticNativeEffectSettings.IsGroupPlacement(entry, reader.NativeProcessorType)
                || input.NativePointer != result.Image.NativePointer
                || before.Controllers.Count != 0 || result.Description.Controllers.Count != 0)
            {
                if (StaticParentEffectSnapshotProbeForTests is { } observe)
                {
                    observe($"ordinary:{entry.Effect.GetType().FullName}:{reader.NativeProcessorType.FullName}:{input.NativePointer == result.Image.NativePointer}");
                }
                InvalidateStaticParentEffects(active);
                return;
            }

            proof.Placements[position] = new(host.Identities.Get(entry.TimeSource), entry.GroupIndex, entry.GroupCount,
                StaticEffectDraw.From(before), StaticEffectDraw.From(result.Description));
        }

        private void InvalidateStaticParentEffects(EffectSequenceState active)
        {
            if (active.Graph is { StaticParentEffects: not null } graph)
            {
                graph.StaticParentEffects = null;
                RetireStaticParentEffectSnapshot(active.NativeOwner!);
            }
        }

        private ID2D1Image ReuseStaticParentEffect(TimelineUpdateScope call, EffectSequenceState active, ID2D1Image image)
        {
            var graph = active.Graph!;
            var proof = graph.StaticParentEffects!;
            var hasFloat32Transform = false;
            for (var position = proof.Prefix.Last + 1; position < proof.Publications.Length; position++)
            {
                if (proof.Placements[position] is not null)
                {
                    continue;
                }
                if (proof.Publications[position] is not { IsCurrent: true })
                {
                    StaticParentEffectSnapshotProbeForTests?.Invoke("final:publication");
                    InvalidateStaticParentEffects(active);
                    return image;
                }
                hasFloat32Transform = proof.Transforms[position]?.Output.Precision == DrawPrecision.Float32;
            }

            if (!hasFloat32Transform || graph.WorkingStatus != WorkingPlanStatus.Supported)
            {
                StaticParentEffectSnapshotProbeForTests?.Invoke("final:color");
                InvalidateStaticParentEffects(active);
                return image;
            }

            var prefix = proof.Prefix;
            var working = new StaticEffectPlan(prefix.Storage, prefix.SourceColor, prefix.Steps)
            {
                ParentKey = new(call.Scope.Settings.Timeline.Generation, proof.Transforms, proof.Placements,
                    proof.Boundaries, proof.GroupConversions, graph.WorkingProgram, proof.FinalConversion)
            };
            prefix.Draws.CopyTo(working.Draws, 0);
            StaticParentEffectSnapshotProbeForTests?.Invoke("final:verified");
            return ReuseStaticEffectImage(call, active, working, image, call.Working, proof.UsedPrefixSnapshot);
        }
    }
}
