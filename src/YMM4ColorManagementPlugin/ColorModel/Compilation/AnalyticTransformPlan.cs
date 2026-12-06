using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Compilation
{
    /// <summary>入力 RGB からマッピング用 RGB へ変換する行列と、出力 RGB に移す行列を準備します。</summary>
    internal sealed record AnalyticTransformPlan(
        string SourceGamutId, string SourceTransferId, string DestinationGamutId, string DestinationTransferId,
        TransformTransferCurve SourceCurve, TransformTransferCurve DestinationCurve,
        double SourceGamma, double DestinationGamma,
        double SourceLinearScaleTo100Nits, double DestinationLinearScaleTo100Nits,
        Matrix3x3 GamutMatrix, Matrix3x3 PostGamutMatrix, double MappingPeakScaleTo100Nits,
        TransformMapping ToneMapping, TransformMapping GamutMapping,
        double SourceHlgSystemGamma = 1.2, double DestinationHlgSystemGamma = 1.2)
    {
        internal static AnalyticTransformPlan Create(PreparedTransformRequest request)
        {
            var source = request.Source;
            var destination = request.Destination;
            // 色域マッピングを使わないときは最初の行列で出力原色へ変換する。後段の行列は単位行列になる。
            var mapping = request.GamutMapping == TransformMapping.None ? destination.Primaries : request.MappingPrimaries;
            return new(source.Description.GamutId, source.Description.TransferId,
                destination.Description.GamutId, destination.Description.TransferId,
                source.Curve, destination.Curve,
                source.Curve == TransformTransferCurve.Gamma ? source.Description.Gamma : 1,
                destination.Curve == TransformTransferCurve.Gamma ? destination.Description.Gamma : 1,
                source.LinearScaleTo100Nits, destination.LinearScaleTo100Nits,
                Matrix(mapping).Inverse() * Matrix(source.Primaries),
                request.GamutMapping == TransformMapping.None ? new(1, 0, 0, 0, 1, 0, 0, 0, 1)
                    : Matrix(destination.Primaries).Inverse() * Matrix(mapping),
                request.MappingPeakScaleTo100Nits, request.ToneMapping, request.GamutMapping,
                source.HlgSystemGamma, destination.HlgSystemGamma);
        }

        private static Matrix3x3 Matrix(TransformPrimaries gamut) => RgbPrimaryMatrix.CreateRgbToXyz(
            new(gamut.Red.X, gamut.Red.Y), new(gamut.Green.X, gamut.Green.Y),
            new(gamut.Blue.X, gamut.Blue.Y), new(gamut.White.X, gamut.White.Y));

        // ここでは係数の数値条件を検証する。選択した処理と値域・アルファの適合性は描画側が判定する。
        internal static bool HasValidNumerics(PreparedTransformRequest? request) =>
            request is not null && request.Source is not null && request.Destination is not null &&
            EncodingIsValid(request.Source) && EncodingIsValid(request.Destination) &&
            PrimariesAreValid(request.MappingPrimaries) && Positive(request.MappingPeakScaleTo100Nits);
        internal bool HasFiniteConstants => MatrixIsFinite(GamutMatrix) && MatrixIsFinite(PostGamutMatrix);
        private static bool MatrixIsFinite(Matrix3x3 value) =>
            float.IsFinite((float)value.M11) && float.IsFinite((float)value.M12) && float.IsFinite((float)value.M13) &&
            float.IsFinite((float)value.M21) && float.IsFinite((float)value.M22) && float.IsFinite((float)value.M23) &&
            float.IsFinite((float)value.M31) && float.IsFinite((float)value.M32) && float.IsFinite((float)value.M33);
        private static bool Positive(double value) => float.IsNormal((float)value) && (float)value > 0 && float.IsNormal(1f / (float)value);
        private static bool EncodingIsValid(ResolvedTransformEncoding encoding) =>
            encoding.Description is { } description && PrimariesAreValid(encoding.Primaries) && Enum.IsDefined(encoding.Curve) &&
            Positive(encoding.LinearScaleTo100Nits) && Positive(encoding.HlgSystemGamma) && Positive(description.Gamma) &&
            Positive(description.ReferenceWhiteNits) && Positive(description.NominalPeakNits) && Positive(description.UnitNits) &&
            !string.IsNullOrWhiteSpace(description.GamutId) && !string.IsNullOrWhiteSpace(description.TransferId);
        private static bool PrimariesAreValid(TransformPrimaries? gamut) => gamut is not null &&
            ChromaticityIsValid(gamut.Red) && ChromaticityIsValid(gamut.Green) &&
            ChromaticityIsValid(gamut.Blue) && ChromaticityIsValid(gamut.White);
        // 虚原色も扱うため、色度の座標は有限で y がゼロでないことを確認する。
        private static bool ChromaticityIsValid(TransformChromaticity value) =>
            double.IsFinite(value.X) && double.IsFinite(value.Y) && value.Y != 0;
    }
}
