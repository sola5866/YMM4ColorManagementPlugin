using YMM4ColorManagementPlugin.ColorModel.Compilation.Scalar;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Compilation
{
    /// <summary>指定した色定義とパラメーターから、描画に渡す数値計画を作ります。</summary>
    internal static class ColorEncodingCompiler
    {
        /// <summary>不変ビューを使って計画を作ります。外部の借用ビューは、必要な定義を読み取って固定します。</summary>
        public static ColorEncodingPlan Compile(IColorDefinitionView view, EncodingReference reference,
            EncodingParameters? parameters = null, bool requireInverse = true) =>
            Compile(view as ColorDefinitionView ?? BorrowedColorDefinitionSnapshot.Capture(view, reference),
                reference, parameters, requireInverse);

        /// <summary>不変ビューから計画を作ります。逆変換が必要な場合は逆方向を定義した入力を要求します。</summary>
        public static ColorEncodingPlan Compile(
            ColorDefinitionView view,
            EncodingReference reference,
            EncodingParameters? parameters = null,
            bool requireInverse = true)
        {
            ArgumentNullException.ThrowIfNull(view);
            ArgumentNullException.ThrowIfNull(reference);
            parameters ??= new();

            // 依存グラフ全体を先に検証し、解決済みの文書をスコープ・ID・ダイジェスト付きの参照で引く。
            var dependencies = view.ResolveDependencyEntries(reference);
            var typedDefinitions = new Dictionary<EncodingReference, TypedColorDefinition>(dependencies.Count);
            foreach (var (dependency, document) in dependencies)
            {
                typedDefinitions.Add(dependency, TypedColorDefinition.Read(document));
            }

            var definition = typedDefinitions[reference];
            if (definition is not EncodingDefinition encoding)
            {
                throw Error("encoding-required");
            }

            if (typedDefinitions[encoding.Primaries] is not RgbPrimariesDefinition primaries)
            {
                throw Error("primaries-required");
            }

            var resolvedTransfer = typedDefinitions[encoding.Transfer];

            // テーブルは素材に属する定義に限って受け付ける。
            if (resolvedTransfer is CurveTableDefinition table)
            {
                if (encoding.Transfer.Scope != DefinitionScope.Item || reference.Scope != DefinitionScope.Item)
                {
                    throw Error("table-item-scope-required");
                }

                if (encoding.Vector is not null)
                {
                    throw Error("table-vector-unsupported");
                }

                return TableEncodingPreparation.Compile(reference, parameters, primaries, table, requireInverse);
            }

            if (resolvedTransfer is not TransferDefinition transfer)
            {
                throw Error("transfer-kind-unsupported");
            }

            if (transfer.SampledTransfer is not null && (encoding.Transfer.Scope != DefinitionScope.Item ||
                reference.Scope != DefinitionScope.Item || encoding.Vector is not null))
            {
                throw Error("sampled-transfer-item-scope-required");
            }

            // HLG の OOTF には、伝達関数のシーン相対値と符号化の原色を使う。
            HlgVectorDefinition? vector = null;
            if (transfer.RequiredVectorOperation is not null && encoding.Vector is null)
            {
                throw Error("required-vector-missing");
            }

            if (encoding.Vector is { } vectorReference)
            {
                if (typedDefinitions[vectorReference] is not HlgVectorDefinition hlg)
                {
                    throw Error("hlg-vector-required");
                }

                if (hlg.Primaries != encoding.Primaries || transfer.Unit != ColorLinearUnit.SceneRelative)
                {
                    throw Error("hlg-vector-input-mismatch");
                }

                vector = hlg;
            }

            var preparation = ScalarEncodingPreparation.Create(primaries, transfer, vector, parameters, requireInverse);
            var curve = new ChannelCurvePlan(ChannelCurveKind.ScalarAst, preparation.Decode.Ast, preparation.Encode?.Ast);
            var transferPlan = new TransferPlan(
                curve, curve, curve,
                preparation.DomainMinimum,
                preparation.DomainMaximum,
                preparation.RejectOutsideDomain,
                preparation.RejectOutsideDomain ? ExtensionMode.Reject : ExtensionMode.ExpressionDefined,
                hlg: preparation.Hlg);

            if (transfer.SampledTransfer is { } samples)
            {
                if (transfer.SampleUnitNits is { } unit)
                {
                    samples = TransferFunction.FromDecodeSamples(samples.DecodeSamples.Select(point => point with { Linear = point.Linear * unit }));
                }
                transferPlan = RgbTransferPreparation.Create(samples);
            }

            return new(
                reference,
                parameters,
                new Lazy<string>(() => EncodingProgramIdentity.Create(reference, parameters)),
                preparation.Encode is not null,
                new(preparation.RgbToCanonical),
                new(preparation.CanonicalToRgb),
                preparation.Scale,
                transferPlan);
        }
        internal static InvalidDataException Error(string reason) => new("color-encoding-" + reason);
    }
}
