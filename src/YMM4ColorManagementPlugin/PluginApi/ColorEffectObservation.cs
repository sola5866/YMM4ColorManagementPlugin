namespace YMM4ColorManagementPlugin.PluginApi
{
    /// <summary>エフェクトの設定モデルが配置先の色、入力の変更、配置の解除を受け取る任意の契約です。</summary>
    public interface IColorEffectPlacementObserver
    {
        /// <summary>設定を変更せず、指定したプロパティの変更が後続の入力色を変える可能性を返します。例外時は後続の観測値を無効化します。</summary>
        bool MayChangeOutput(string propertyName);

        /// <summary>配置先の設定を通知します。配置解除時は null です。</summary>
        void OnPlacementChanged(ColorEffectPlacement? placement);
    }

    /// <summary>処理器が同じ設定モデルを共有するすべての配置で同じ観測先を返す任意の契約です。</summary>
    public interface IColorEffectPreviewInputSource
    {
        IColorEffectPreviewInputObserver PreviewInputObserver { get; }
    }

    /// <summary>成功したプレビュー更新に限って、同じルート内で観測した入力をまとめて受け取ります。</summary>
    public interface IColorEffectPreviewInputObserver
    {
        /// <summary>以前の入力がなくなった場合は null です。描画スレッドからも呼ばれるため、UI への反映は必要に応じて転送します。</summary>
        void OnPreviewInputs(ColorEffectPreviewFrame preview, long placementRevision, ColorEffectPreviewInput? input);
    }

    /// <summary>ホストの存続中に限り有効な、プロジェクトまたはプレビュールートの識別子です。</summary>
    public readonly record struct ColorEffectOwnerId(long HostGeneration, long LocalId);

    /// <summary>更新順を同一ホスト内で比較し、入力の消去は同一ルートに限って適用します。</summary>
    public readonly record struct ColorEffectPreviewFrame(ColorEffectOwnerId Root, long UpdateSequence);

    /// <summary>設定画面用の色定義です。表示名がない場合は軸 ID を利用できます。輝度の単位は nit です。</summary>
    public sealed record ColorEffectEncoding(string? Id, string GamutId, string TransferId,
        string? GamutName, string? TransferName, double Gamma, double ReferenceWhiteNits, double NominalPeakNits,
        double? HlgPeakNits, double? HlgSystemGamma);

    /// <summary>出力と処理の設定をそれぞれの世代とともに保持します。輝度の単位は nit です。</summary>
    public sealed record ColorEffectProject(ColorEffectOwnerId Project, long Generation, long ProcessingGeneration,
        ColorEffectEncoding Output, ColorEffectEncoding Working, double SdrWhiteNits, double? HdrPeakNits,
        double? InputSdrWhiteNits, double? TimelineHdrTargetPeakNits);

    /// <summary>再生前にも確定する入力と配置先です。複数配置で作業条件が異なる場合は HasMixedTimelineSettings が true です。</summary>
    public sealed record ColorEffectPlacement(ColorEffectProject Project, long Revision, bool HasWorkingInput,
        bool IncludesFacePlacement, ColorEffectEncoding? KnownInputColor, bool HasMixedTimelineSettings);

    /// <summary>配置先のすべての入力で色が判明し、一致している場合に Available になります。</summary>
    public enum ColorEffectInputAvailability
    {
        Unavailable, Available, Mixed
    }

    /// <summary>入力色の解釈が素材、プロジェクト、前段の出力のどれに由来するかを示します。</summary>
    public enum ColorEffectInputOrigin
    {
        Unknown, Source, Project, EffectOutput
    }

    /// <summary>素材に適用した色定義と、動画のフレームおよびコーデックが報告した色タグの表示値です。</summary>
    public sealed record ColorEffectSource(string Kind, string? AppliedEncodingId, double? DeclaredMaxCllNits,
        string? FrameTags, string? CodecTags, string? TransferProvenance);

    /// <summary>現在の解釈と実際の処理色、素材の来歴を分けて保持します。複数配置で共通しない値は null です。</summary>
    public sealed record ColorEffectInput(ColorEffectInputAvailability Availability, ColorEffectInputOrigin BasisOrigin,
        ColorEffectEncoding? Current, ColorEffectEncoding? Processing, bool IsModified, IReadOnlyList<ColorEffectSource> Sources,
        double? DeclaredMaxCllNits, double? ReferencePeakNits, double? EffectSdrWhiteNits, IccRgbProfile? IccProfile, bool MixedIcc);

    /// <summary>配置先と入力の同じプレビュー更新での観測値です。入力白が混在する場合は InputSdrWhiteNits が null です。</summary>
    public sealed record ColorEffectPreviewInput(ColorEffectProject Project, ColorEffectInput Input, double? InputSdrWhiteNits);
}
