using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Color;
namespace YMM4ColorManagementPlugin.PluginApi.Effects
{
    /// <summary>受理したフレームと一緒に確定した入力情報です。エフェクトはこの情報を書き換えません。</summary>
    internal sealed class ManagedInputSource
    {
        public ManagedInputSource(string sourceId, string kind, ColorEncoding appliedEncoding,
            ManagedEffectProcessingSemantics appliedSemantics, double placementWhiteNits,
            VideoSourceColorInfo? videoColor = null, EncodingReference? imageProfile = null,
            double? declaredMaxCllNits = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
            ArgumentException.ThrowIfNullOrWhiteSpace(kind);
            ArgumentNullException.ThrowIfNull(appliedEncoding);
            ArgumentNullException.ThrowIfNull(appliedSemantics);
            ManagedEffectContentLuminance.RequirePositive(placementWhiteNits, nameof(placementWhiteNits));
            if (declaredMaxCllNits is { } peak)
            {
                ManagedEffectContentLuminance.RequirePositive(peak, nameof(declaredMaxCllNits));
            }

            SourceId = sourceId;
            Kind = kind;
            AppliedEncoding = appliedEncoding;
            AppliedSemantics = appliedSemantics;
            PlacementWhiteNits = placementWhiteNits;
            VideoColor = videoColor;
            ImageProfile = imageProfile;
            DeclaredMaxCllNits = declaredMaxCllNits;
        }
        public string SourceId
        {
            get;
        }
        public string Kind
        {
            get;
        }
        public ColorEncoding AppliedEncoding
        {
            get;
        }
        public ManagedEffectProcessingSemantics AppliedSemantics
        {
            get;
        }
        public double PlacementWhiteNits
        {
            get;
        }
        public VideoSourceColorInfo? VideoColor
        {
            get;
        }
        public EncodingReference? ImageProfile
        {
            get;
        }
        public double? DeclaredMaxCllNits
        {
            get;
        }
    }

    internal enum InputInterpretationAvailability
    {
        Unavailable, Available, Mixed
    }
    internal enum ManagedInputBasisOrigin
    {
        Unknown, Source, Project, EffectOutput
    }

    /// <summary>通常の処理とは独立した、エフェクトが置かれた位置での入力の解釈です。実行資源を保持しません。
    /// Sources は元の入力とその適用結果を記述します。CurrentEncoding はこの位置での解釈の基準で、
    /// 入力の再解釈や CST の明示的な出力で更新されます。</summary>
    internal sealed class ManagedInputInterpretation
    {
        private ManagedInputInterpretation(InputInterpretationAvailability availability,
            ColorEncoding? currentEncoding, ManagedEffectProcessingSemantics? currentSemantics,
            IEnumerable<ManagedInputSource> sources, bool modified,
            ManagedInputBasisOrigin origin = ManagedInputBasisOrigin.Unknown, bool sourcePeakApplicable = false,
            double? referencePeakNits = null, ManagedInputBasisOrigin referencePeakOrigin = ManagedInputBasisOrigin.Unknown,
            double? effectSdrWhiteNits = null)
        {
            if (referencePeakNits is { } peak && (!double.IsFinite(peak) || peak < 0))
            {
                throw new ArgumentOutOfRangeException(nameof(referencePeakNits));
            }

            if (!Enum.IsDefined(referencePeakOrigin))
            {
                throw new ArgumentOutOfRangeException(nameof(referencePeakOrigin));
            }

            Availability = availability;
            CurrentEncoding = currentEncoding;
            CurrentSemantics = currentSemantics;
            Sources = Array.AsReadOnly(sources.ToArray());
            IsModified = modified;
            BasisOrigin = origin;
            this.sourcePeakApplicable = sourcePeakApplicable;
            EffectSdrWhiteNits = effectSdrWhiteNits;
            ReferencePeakNits = referencePeakNits;
            ReferencePeakOrigin = referencePeakNits.HasValue ? referencePeakOrigin : ManagedInputBasisOrigin.Unknown;
        }
        public static ManagedInputInterpretation Unavailable { get; } = new(InputInterpretationAvailability.Unavailable, null, null, [], false);
        public InputInterpretationAvailability Availability
        {
            get;
        }
        public ColorEncoding? CurrentEncoding
        {
            get;
        }
        public ManagedEffectProcessingSemantics? CurrentSemantics
        {
            get;
        }
        public IReadOnlyList<ManagedInputSource> Sources
        {
            get;
        }
        public bool IsModified
        {
            get;
        }
        private readonly bool sourcePeakApplicable;
        public ManagedInputBasisOrigin BasisOrigin
        {
            get;
        }
        // 現在のアイテムの連続処理で、エフェクトが確定した SDR 白輝度。
        /// <summary>前段が後段の入力配置に指定した SDR 基準白です。</summary>
        public double? EffectSdrWhiteNits
        {
            get;
        }
        /// <summary>後段のマッピングに使う基準です。符号化の上限、測定したコンテンツピーク、画素のクリップ値は別に扱います。</summary>
        public double? ReferencePeakNits
        {
            get;
        }
        public ManagedInputBasisOrigin ReferencePeakOrigin
        {
            get;
        }
        // この信号が合成結果になっても、元の宣言は Sources に保持する。
        public double? DeclaredMaxCllNits => sourcePeakApplicable && Sources.Count == 1 ? Sources[0].DeclaredMaxCllNits : null;
        public static ManagedInputInterpretation FromSource(ManagedInputSource source)
        {
            ArgumentNullException.ThrowIfNull(source);
            return new(InputInterpretationAvailability.Available, source.AppliedEncoding, source.AppliedSemantics, [source], false, ManagedInputBasisOrigin.Source, true,
                source.DeclaredMaxCllNits, ManagedInputBasisOrigin.Source);
        }
        public static ManagedInputInterpretation UnavailableFromSource(ManagedInputSource source)
        {
            ArgumentNullException.ThrowIfNull(source);
            return new(InputInterpretationAvailability.Unavailable, null, null, [source], false, ManagedInputBasisOrigin.Source, true,
                source.DeclaredMaxCllNits, ManagedInputBasisOrigin.Source);
        }
        public ManagedInputInterpretation Reinterpret(ColorEncoding encoding, ManagedEffectProcessingSemantics semantics)
        {
            ArgumentNullException.ThrowIfNull(encoding);
            ArgumentNullException.ThrowIfNull(semantics);
            return new(InputInterpretationAvailability.Available, encoding, semantics, Sources, true, ManagedInputBasisOrigin.EffectOutput, sourcePeakApplicable,
                ReferencePeakNits, ReferencePeakOrigin, EffectSdrWhiteNits);
        }
        public ManagedInputInterpretation MarkModified() => new(Availability, CurrentEncoding, CurrentSemantics, Sources, true, BasisOrigin, sourcePeakApplicable,
            ReferencePeakNits, ReferencePeakOrigin, EffectSdrWhiteNits);
        /// <summary>元の宣言を素材の来歴として残します。処理後の出力には、その宣言を適用しません。</summary>
        public ManagedInputInterpretation WithoutSourcePeak() => new(Availability, CurrentEncoding, CurrentSemantics, Sources, IsModified, BasisOrigin, false,
            ReferencePeakOrigin == ManagedInputBasisOrigin.Source ? null : ReferencePeakNits, ReferencePeakOrigin, EffectSdrWhiteNits);
        /// <summary>元の素材宣言や符号化の意味を変えず、マッピングの基準を公開します。</summary>
        public ManagedInputInterpretation WithReferencePeak(double? peakNits, ManagedInputBasisOrigin origin)
            => new(Availability, CurrentEncoding, CurrentSemantics, Sources, IsModified, BasisOrigin, sourcePeakApplicable, peakNits, origin, EffectSdrWhiteNits);
        /// <summary>供給側の元のデコード情報を保持したまま、手続きで生成した入力の既知の基準を設定します。</summary>
        public ManagedInputInterpretation WithSourceBasis(ColorEncoding encoding, ManagedEffectProcessingSemantics semantics)
        {
            ArgumentNullException.ThrowIfNull(encoding);
            ArgumentNullException.ThrowIfNull(semantics);
            return new(InputInterpretationAvailability.Available, encoding, semantics, Sources, IsModified, ManagedInputBasisOrigin.Source, sourcePeakApplicable,
                ReferencePeakNits, ReferencePeakOrigin);
        }
        /// <summary>画素と素材の情報を維持したまま、合成の境界でプロジェクトの出力を解釈の基準にします。</summary>
        public ManagedInputInterpretation WithProjectBasis(ManagedEffectProjectColorContext project)
        {
            ArgumentNullException.ThrowIfNull(project);
            if (BasisOrigin == ManagedInputBasisOrigin.Project && CurrentEncoding!.Equals(project.Encoding)
                && SameSemantics(CurrentSemantics!, project.Semantics) && ReferencePeakNits == project.HdrPeakNits
                && ReferencePeakOrigin == (project.HdrPeakNits.HasValue ? ManagedInputBasisOrigin.Project : ManagedInputBasisOrigin.Unknown))
            {
                return this;
            }

            return new(InputInterpretationAvailability.Available, project.Encoding, project.Semantics, Sources, IsModified,
                ManagedInputBasisOrigin.Project, false, project.HdrPeakNits, ManagedInputBasisOrigin.Project);
        }
        public ManagedInputInterpretation ResolveProjectBasis(ManagedEffectProjectColorContext? project)
            => BasisOrigin == ManagedInputBasisOrigin.Project && project is not null ? WithProjectBasis(project) : this;
        /// <summary>素材の情報と画素を維持したまま、後続の処理で使う表現を確定します。</summary>
        public ManagedInputInterpretation WithProcessingBasis(ColorEncoding encoding, ManagedEffectProcessingSemantics semantics)
            => WithEffectOutputBasis(encoding, semantics, EffectSdrWhiteNits);

        /// <summary>後段が受け取る処理色と配置の基準白を指定します。元の素材の来歴は引き継ぎます。</summary>
        public ManagedInputInterpretation WithEffectOutputBasis(ColorEncoding encoding, ManagedEffectProcessingSemantics semantics,
            double? effectSdrWhiteNits)
        {
            ArgumentNullException.ThrowIfNull(encoding);
            ArgumentNullException.ThrowIfNull(semantics);
            return new(InputInterpretationAvailability.Available, encoding, semantics, Sources, IsModified, ManagedInputBasisOrigin.EffectOutput, sourcePeakApplicable,
                ReferencePeakNits, ReferencePeakOrigin, effectSdrWhiteNits);
        }
        public static ManagedInputInterpretation Merge(IEnumerable<ManagedInputInterpretation> inputs)
        {
            ArgumentNullException.ThrowIfNull(inputs);
            var values = inputs.ToArray();
            if (values.Length == 0)
            {
                return Unavailable;
            }

            var first = values[0];
            var sources = values.SelectMany(value => value.Sources).Distinct().ToArray();
            var known = first.Availability == InputInterpretationAvailability.Available
                && values.All(value => value.Availability == InputInterpretationAvailability.Available
                    && first.CurrentEncoding!.Equals(value.CurrentEncoding) && SameSemantics(first.CurrentSemantics!, value.CurrentSemantics!));
            var samePeak = known && values.All(value => value.ReferencePeakNits == first.ReferencePeakNits && value.ReferencePeakOrigin == first.ReferencePeakOrigin);
            var effectWhite = known && values.All(value => value.EffectSdrWhiteNits == first.EffectSdrWhiteNits)
                ? first.EffectSdrWhiteNits : null;
            return new(known ? InputInterpretationAvailability.Available : InputInterpretationAvailability.Mixed,
                known ? first.CurrentEncoding : null, known ? first.CurrentSemantics : null, sources, true,
                known && values.All(value => value.BasisOrigin == first.BasisOrigin) ? first.BasisOrigin : ManagedInputBasisOrigin.Unknown,
                values.All(value => value.sourcePeakApplicable), samePeak ? first.ReferencePeakNits : null,
                samePeak ? first.ReferencePeakOrigin : ManagedInputBasisOrigin.Unknown, effectWhite);
        }
        private static bool SameSemantics(ManagedEffectProcessingSemantics left, ManagedEffectProcessingSemantics right)
            => left.ReferenceKind == right.ReferenceKind && left.ReferenceWhiteNits == right.ReferenceWhiteNits && left.NominalPeakNits == right.NominalPeakNits;
    }
}
