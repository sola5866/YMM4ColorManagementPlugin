using YMM4ColorManagementPlugin.PluginApi.Frames;
namespace YMM4ColorManagementPlugin.PluginApi.Effects
{
    /// <summary>実際の入力表現を選べるようにするオプションです。画素にはフレームアクセス経由でアクセスします。
    /// 従来の未正規化フレームの参加側は、引き続き Canonical をトランザクションの境界に使います。</summary>
    internal interface IEffectFrameFormatParticipant
    {
    }

    /// <summary>受け入れ可能な画素表現を優先順に並べた変更不可の一覧です。先頭を優先します。
    /// この要求が記述するのは画素の表現です。エフェクトの処理方式およびパススルーの保証は含みません。</summary>
    internal sealed class EffectFrameFormats
    {
        public EffectFrameFormats(EffectFrameRequest preferred, params EffectFrameRequest[] alternatives)
        {
            ArgumentNullException.ThrowIfNull(preferred);
            ArgumentNullException.ThrowIfNull(alternatives);
            var requests = new[] { preferred }.Concat(alternatives).ToArray();
            if (requests.Any(value => value is null))
            {
                throw new ArgumentException("Null format.", nameof(alternatives));
            }

            if (requests.Any(value => value.Target is { } target &&
                    (target.Encoding is null || target.Semantics is null || target.Encoding.IsCanonical)))
            {
                throw new ArgumentException("Use the Canonical request for the fixed common representation.", nameof(alternatives));
            }

            for (var i = 0; i < requests.Length; i++)
            {
                for (var j = 0; j < i; j++)
                {
                    if (SameRequest(requests[i], requests[j]))
                    {
                        throw new ArgumentException("Duplicate format.", nameof(alternatives));
                    }
                }
            }

            Requests = Array.AsReadOnly(requests);
        }

        public EffectFrameRequest Preferred => Requests[0];
        public IReadOnlyList<EffectFrameRequest> Requests
        {
            get;
        }

        private static bool SameRequest(EffectFrameRequest left, EffectFrameRequest right)
            => left.Representation == right.Representation && (left.Target is null ? right.Target is null
                : right.Target is { } target && left.Target.Encoding.Equals(target.Encoding)
                    && left.Target.Semantics.ReferenceKind == target.Semantics.ReferenceKind
                    && left.Target.Semantics.ReferenceWhiteNits == target.Semantics.ReferenceWhiteNits
                    && left.Target.Semantics.NominalPeakNits == target.Semantics.NominalPeakNits);
    }

    /// <summary>特定のアクセスと一回の Update に対して発行される選択結果です。この値だけでは GPU 作業を開始できません。
    /// 出力の選択結果は、対応する候補を作るときに一度だけ使います。</summary>
    internal sealed class EffectFrameFormatSelection
    {
        internal EffectFrameFormatSelection(object issuer, EffectColorDescription actual, bool output)
        {
            Issuer = issuer;
            Actual = actual;
            IsOutput = output;
        }
        internal object Issuer
        {
            get;
        }
        internal bool IsOutput
        {
            get;
        }
        internal bool Consumed
        {
            get; set;
        }
        internal bool Acquired
        {
            get; set;
        }
        public EffectColorDescription Actual
        {
            get;
        }
    }

    internal sealed class EffectFrameSelectionResult
    {
        private EffectFrameSelectionResult(EffectFrameStatus status, string diagnostic, EffectFrameFormatSelection? selection)
        {
            Status = status;
            Diagnostic = diagnostic;
            Selection = selection;
        }
        public EffectFrameStatus Status
        {
            get;
        }
        public string Diagnostic
        {
            get;
        }
        public EffectFrameFormatSelection? Selection
        {
            get;
        }
        internal static EffectFrameSelectionResult Success(EffectFrameFormatSelection selection) => new(EffectFrameStatus.Success, "", selection);
        internal static EffectFrameSelectionResult Failure(EffectFrameStatus status, string diagnostic) => new(status, diagnostic, null);
    }

    /// <summary>IVideoEffectColorFrames のオプション機能です。選択中に次の Update を実行したり、エフェクトを再試行したりしません。
    /// 実際の入力が選ばれてから出力候補を宣言します。
    /// この機能を持たないホストは既存の厳密取得 API を引き続き利用できます。</summary>
    internal interface IEffectFrameFormatAccess : IVideoEffectColorFrames
    {
        EffectFrameSelectionResult SelectInput(EffectFrameFormats formats);
        EffectFrameAcquireResult AcquireInput(EffectFrameFormatSelection selection);
        EffectFrameSelectionResult SelectOutput(EffectFrameFormatSelection input, EffectFrameFormats formats);
        /// <summary>選択結果が古い、別のアクセス由来、または不一致で失敗した場合も、output の所有権を引き取ります。</summary>
        VideoEffectOutput CreateOutput(EffectFrameFormatSelection selection, IColorFrame output,
            EffectOutputIntent intent, EffectContentChange change = EffectContentChange.Modified, string? mappingId = null);
    }
}
