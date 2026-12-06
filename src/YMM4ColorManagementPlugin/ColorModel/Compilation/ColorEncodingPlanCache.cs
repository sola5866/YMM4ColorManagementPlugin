using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Compilation
{
    /// <summary>
    /// 処理器やセッションごとに、数値計画や RGB 記述を結果の種類ごとに最大 8 件保持します。
    /// 定義の参照先をすべて検証した不変ビューは保持できます。借用ビューは組み込み定義と照合して使います。
    /// 呼出元が同じインスタンスへのアクセスを直列化します。
    /// </summary>
    internal sealed class ColorEncodingPlanCache
    {
        private const int CapacityPerPlanKind = 8;
        private static readonly ColorDefinitionView builtInView = new(SharedColorPresetCatalog.GetBuiltIn());

        private readonly List<Entry<ColorEncodingPlan>> numeric = [];
        private readonly List<Entry<ResolvedRgbEncodingPlan>> joint = [];
        private readonly List<Entry<EffectColorDescription>> descriptions = [];
        private readonly List<Entry<(ColorEncodingPlan Plan, EffectColorDescription Color)>> workingDescriptions = [];
        private readonly List<Entry<(PixelEncoding Pixels, RgbColorSemantics Semantics)>> rgbDescriptions = [];
        internal int CountForTests => numeric.Count + joint.Count + descriptions.Count + rgbDescriptions.Count + workingDescriptions.Count;
        /// <summary>保持している準備結果と定義への参照を解放します。</summary>
        public void Clear()
        {
            numeric.Clear();
            joint.Clear();
            descriptions.Clear();
            workingDescriptions.Clear();
            rgbDescriptions.Clear();
        }
        internal (ColorEncodingPlan Plan, EffectColorDescription Color) DescribeWorking(IColorDefinitionView view, ColorEncoding encoding,
            EffectReferenceKind kind, double white, double peak, Func<(ColorEncodingPlan Plan, EffectColorDescription Color)> create)
        {
            ArgumentNullException.ThrowIfNull(create);
            return Get(workingDescriptions, view, encoding.Definition ?? throw new InvalidDataException("working-definition-required"),
                encoding.Parameters, white, peak, create, requireInverse: true, referenceKind: kind, canonical: encoding.IsCanonical,
                luminance: RgbLuminanceState.Absolute, alpha: AlphaMode.Premultiplied);
        }
        /// <summary>指定した定義と適用パラメーターの数値計画を準備します。</summary>
        public ColorEncodingPlan Compile(IColorDefinitionView view, EncodingReference reference, EncodingParameters parameters, bool requireInverse = true)
            => Get(numeric, view, reference, parameters, null, null, () => ColorEncodingCompiler.Compile(view, reference, parameters, requireInverse), requireInverse);
        internal bool MatchesRgb(IColorDefinitionView view, ColorEncoding encoding, PixelEncoding pixels, RgbColorSemantics semantics, bool requireInverse = false)
        {
            var expected = DescribeRgb(view, encoding, semantics.ReferenceKind, semantics.Luminance, pixels.ReferenceWhite, pixels.NominalPeak, pixels.Alpha, requireInverse);
            return pixels == expected.Pixels && semantics == expected.Semantics;
        }
        internal (PixelEncoding Pixels, RgbColorSemantics Semantics) DescribeRgb(IColorDefinitionView view, ColorEncoding encoding,
            EffectReferenceKind referenceKind, RgbLuminanceState luminance, double white, double peak, AlphaMode alpha = AlphaMode.Premultiplied, bool requireInverse = false)
        {
            var reference = encoding.Definition ?? SharedColorPresetCatalog.GetBuiltIn().GetDocument("bt2020-d65-linear").Reference(DefinitionScope.Catalog);
            return Get(rgbDescriptions, view, reference, encoding.Parameters, white, peak,
                () => RgbFrameDescriptionResolver.Create(view, encoding, referenceKind, luminance, white, peak, alpha, requireInverse),
                requireInverse, referenceKind, encoding.IsCanonical, luminance, alpha);
        }
        /// <summary>数値計画と、基準白・ピークを合わせた画素記述の準備を保持します。</summary>
        public ResolvedRgbEncodingPlan Prepare(IColorDefinitionView view, EncodingReference reference, EncodingParameters parameters, double white, double peak)
            => Prepare(view, reference, parameters, white, peak, true);
        internal ResolvedRgbEncodingPlan Prepare(IColorDefinitionView view, EncodingReference reference, EncodingParameters parameters, double white, double peak, bool requireInverse)
            => Get(joint, view, reference, parameters, white, peak, () => ResolvedRgbEncodingPlan.Create(view, reference, parameters, white, peak, requireInverse), requireInverse);
        internal ResolvedRgbEncodingPlan Resolve(IColorDefinitionView view, EffectColorTarget target, bool requireInverse)
        {
            var reference = Reference(target);
            return Prepare(view, reference, target.Encoding.Parameters,
                target.Encoding.IsCanonical ? 100 : target.Semantics.ReferenceWhiteNits,
                target.Semantics.NominalPeakNits, requireInverse);
        }
        internal EffectColorDescription Describe(IColorDefinitionView view, EffectColorTarget target, bool requireInverse, PixelEncoding? actual = null)
        {
            var reference = Reference(target);
            var prepared = Get(descriptions, view, reference, target.Encoding.Parameters,
                target.Semantics.ReferenceWhiteNits, target.Semantics.NominalPeakNits,
                () => EffectColorDescriptionResolver.Describe(view, target, Resolve(view, target, requireInverse)),
                requireInverse, target.Semantics.ReferenceKind, target.Encoding.IsCanonical);
            // 再利用するのは検証済みの準備結果。この呼び出しで指定された色の意味と実画素の記述を優先する。
            return new(target.Encoding, actual ?? prepared.Pixels, target.Semantics, prepared.SignalKind);
        }
        internal EffectColorDescription DescribeActual(IColorDefinitionView view, EffectColorTarget target, bool requireInverse)
        {
            var rgb = DescribeRgb(view, target.Encoding, target.Semantics.ReferenceKind, RgbLuminanceState.Absolute,
                target.Semantics.ReferenceWhiteNits, target.Semantics.NominalPeakNits, requireInverse: requireInverse);
            var described = Describe(view, target, requireInverse, rgb.Pixels);
            return described with
            {
                RgbSemantics = rgb.Semantics
            };
        }
        private static EncodingReference Reference(EffectColorTarget target)
        {
            ArgumentNullException.ThrowIfNull(target);
            if (target.Encoding is null || target.Semantics is null || target.Semantics.ReferenceKind == EffectReferenceKind.OpaqueLegacyCodeValue)
            {
                throw new NotSupportedException("effect-color-meaning-unavailable");
            }

            return target.Encoding.IsCanonical
                ? SharedColorPresetCatalog.GetBuiltIn().GetDocument("bt2020-d65-linear").Reference(DefinitionScope.Catalog)
                : target.Encoding.Definition!;
        }
        private static T Get<T>(List<Entry<T>> entries, IColorDefinitionView view, EncodingReference reference, EncodingParameters parameters,
            double? white, double? peak, Func<T> create, bool requireInverse = true, EffectReferenceKind? referenceKind = null, bool canonical = false,
            RgbLuminanceState? luminance = null, AlphaMode? alpha = null)
        {
            foreach (var entry in entries)
            {
                if (entry.Reference == reference
                    && ParametersMatchExactly(entry.Parameters, parameters)
                    && SameBits(entry.White, white)
                    && SameBits(entry.Peak, peak)
                    && entry.RequireInverse == requireInverse
                    && entry.ReferenceKind == referenceKind
                    && entry.Canonical == canonical
                    && entry.Luminance == luminance
                    && entry.Alpha == alpha
                    && SourcesMatch(view, entry))
                {
                    return entry.Value;
                }
            }

            var eligible = TryGetCacheableDocuments(view, reference, out var documents);
            var value = create();
            if (eligible)
            {
                if (entries.Count == CapacityPerPlanKind)
                {
                    entries.RemoveAt(0);
                }

                entries.Add(new(reference, parameters, white, peak, requireInverse, referenceKind, canonical,
                    luminance, alpha, view as ColorDefinitionView, documents, value));
            }
            return value;
        }
        // 計画を作る前に、定義を再利用できるか確認する。この順序で参照のエラーを先に検出する。
        private static bool TryGetCacheableDocuments(IColorDefinitionView view, EncodingReference reference,
            out ColorDefinitionDocument[] documents)
        {
            if (view is ColorDefinitionView frozen)
            {
                _ = frozen.ResolveDependencies(reference);
                documents = [];
                return true;
            }
            var catalog = SharedColorPresetCatalog.GetBuiltIn();
            var builtIn = reference.Scope == DefinitionScope.Catalog
                && catalog.TryGetDocument(reference.Id, out var document)
                && document.Digest == reference.Digest;
            documents = builtIn ? builtInView.ResolveDependencies(reference).ToArray() : [];
            return builtIn && SourcesMatchExactly(view, documents);
        }

        private static bool SourcesMatch<T>(IColorDefinitionView view, Entry<T> entry)
        {
            if (entry.FrozenView is not null)
            {
                if (view is not ColorDefinitionView frozen)
                {
                    return false;
                }
                // ルートは参照先のダイジェストまで指定する。別のビューでは、その参照先がすべてそろうか確認する。
                if (!ReferenceEquals(frozen, entry.FrozenView))
                {
                    _ = frozen.ResolveDependencies(entry.Reference);
                }

                return true;
            }
            return SourcesMatchExactly(view, entry.Documents);
        }

        // 借用ビューは内容が変わり得るため、再利用するたびに組み込みの参照と正規化 JSON を照合する。
        private static bool SourcesMatchExactly(IColorDefinitionView view, ColorDefinitionDocument[] documents)
        {
            foreach (var document in documents)
            {
                var reference = document.Reference(DefinitionScope.Catalog);
                var source = view.Resolve(reference);
                if (source is null || source.Reference != reference || source.Json != document.CanonicalJson)
                {
                    return false;
                }
            }
            return true;
        }
        private static bool ParametersMatchExactly(EncodingParameters a, EncodingParameters b)
        {
            if (ReferenceEquals(a, b))
            {
                return true;
            }

            if (!SameBits(a.SdrWhiteNits, b.SdrWhiteNits) || !SameBits(a.SceneUnitNits, b.SceneUnitNits) || !SameBits(a.HlgPeakNits, b.HlgPeakNits)
                || !SameBits(a.HlgSystemGamma, b.HlgSystemGamma) || a.TransferParameters.Count != b.TransferParameters.Count)
            {
                return false;
            }

            foreach (var pair in a.TransferParameters)
            {
                if (!b.TransferParameters.TryGetValue(pair.Key, out var value) || !SameBits(pair.Value, value))
                {
                    return false;
                }
            }

            return true;
        }
        // 値がない状態と値がある状態を区別する。数値は +0 と -0 も含めてビット単位で照合する。
        private static bool SameBits(double? a, double? b) => a.HasValue == b.HasValue && (!a.HasValue || BitConverter.DoubleToInt64Bits(a.Value) == BitConverter.DoubleToInt64Bits(b!.Value));
        private sealed record Entry<T>(EncodingReference Reference, EncodingParameters Parameters, double? White, double? Peak,
            bool RequireInverse, EffectReferenceKind? ReferenceKind, bool Canonical, RgbLuminanceState? Luminance, AlphaMode? Alpha, ColorDefinitionView? FrozenView, ColorDefinitionDocument[] Documents, T Value);
    }
}
