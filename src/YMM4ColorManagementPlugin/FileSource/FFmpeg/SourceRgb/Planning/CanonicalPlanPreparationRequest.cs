using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning
{
    // TaskCompletionSource が結果を返すまで、この要求内のメモは復号ワーカーだけが更新する。
    // 結果を待つ Update の呼び出し側が gate を保持しているため、復号ワーカーはこのロックを取得しない。
    internal sealed class CanonicalPlanPreparationRequest(PreparedCanonicalPlan? previous, SourceColorAssignmentRequest assignment,
        PreparedCanonicalPlan? prefetched = null)
    {
        internal SourceColorAssignmentRequest Assignment { get; } = assignment;
        internal PreparedCanonicalPlan? Prepared { get; private set; } = previous;

        internal bool TryPrepare(DecodedStorageDescriptor storage, DecodedSourceColorEvidence evidence,
            out PreparedCanonicalPlan? prepared, out CanonicalPlanFailure failure)
        {
            if (Prepared is { } cached && cached.Matches(storage, evidence, Assignment))
            {
                prepared = cached;
                failure = CanonicalPlanFailure.None;
                return true;
            }
            // 先読みの結果は、変更不可の数値計画の候補だけを保持する。
            // 採用前に、実際の復号情報と現在の入力色の割り当て全体を再確認する。
            if (prefetched is { } candidate && candidate.Matches(storage, evidence, Assignment))
            {
                prepared = Prepared = candidate;
                failure = CanonicalPlanFailure.None;
                return true;
            }
            if (!TryResolvePlan(storage, evidence, Assignment, out var resolution, out var plan, out failure))
            {
                prepared = null;
                return false;
            }
            prepared = new(storage, evidence, Assignment, resolution, plan);
            Prepared = prepared;
            return true;
        }

        private static bool TryResolvePlan(
            DecodedStorageDescriptor storage,
            DecodedSourceColorEvidence evidence,
            SourceColorAssignmentRequest assignment,
            out SourceColorResolution resolution,
            out SourceRgbReconstructionPlan plan,
            out CanonicalPlanFailure failure)
        {
            resolution = SourceColorResolver.Resolve(evidence, assignment, storage.Storage);
            plan = null!;
            if (!resolution.IsResolved || resolution.Effective is null)
            {
                failure = CanonicalPlanFailure.UnsupportedColorMetadata;
                return false;
            }
            if (SourceRgbReconstructionPlanner.TryCreate(storage, resolution.Effective,
                    out var candidate, out failure) && candidate is not null)
            {
                plan = candidate;
                return true;
            }
            if (!assignment.AllowAssumedColorFallback
                || failure != CanonicalPlanFailure.UnsupportedColorMetadata)
            {
                return false;
            }

            resolution = SourceColorResolver.AssumeUnsupportedCombination(resolution, storage.Storage);
            if (!SourceRgbReconstructionPlanner.TryCreate(storage, resolution.Effective!,
                    out candidate, out failure) || candidate is null)
            {
                return false;
            }

            plan = candidate;
            return true;
        }
    }
}
