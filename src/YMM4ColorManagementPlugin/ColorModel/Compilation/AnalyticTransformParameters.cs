using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Compilation
{
    /// <summary>解析的な色変換の行列と係数を倍精度で保持します。描画側が GPU 用の形式に詰め替える際に使います。</summary>
    internal sealed class AnalyticTransformParameters
    {
        internal AnalyticTransformParameters(AnalyticTransformPlan plan)
        {
            SourceCurve = plan.SourceCurve;
            DestinationCurve = plan.DestinationCurve;
            SourceGamma = plan.SourceGamma;
            DestinationGamma = plan.DestinationGamma;
            SourceScaleTo100Nits = plan.SourceLinearScaleTo100Nits;
            DestinationScaleTo100Nits = plan.DestinationLinearScaleTo100Nits;
            GamutMatrix = Freeze(plan.GamutMatrix);
            PostGamutMatrix = Freeze(plan.PostGamutMatrix);
            MappingPeakScaleTo100Nits = plan.MappingPeakScaleTo100Nits;
            ToneMapping = plan.ToneMapping;
            GamutMapping = plan.GamutMapping;
            SourceHlgSystemGamma = plan.SourceHlgSystemGamma;
            DestinationHlgSystemGamma = plan.DestinationHlgSystemGamma;
        }
        private static IReadOnlyList<double> Freeze(Mathematics.Matrix3x3 matrix) => Array.AsReadOnly(new double[]
            {matrix.M11,matrix.M12,matrix.M13,matrix.M21,matrix.M22,matrix.M23,matrix.M31,matrix.M32,matrix.M33});
        public TransformTransferCurve SourceCurve
        {
            get;
        }
        public TransformTransferCurve DestinationCurve
        {
            get;
        }
        public double SourceGamma
        {
            get;
        }
        public double DestinationGamma
        {
            get;
        }
        public double SourceScaleTo100Nits
        {
            get;
        }
        public double DestinationScaleTo100Nits
        {
            get;
        }
        public IReadOnlyList<double> GamutMatrix
        {
            get;
        }
        public IReadOnlyList<double> PostGamutMatrix
        {
            get;
        }
        public double MappingPeakScaleTo100Nits
        {
            get;
        }
        public TransformMapping ToneMapping
        {
            get;
        }
        public TransformMapping GamutMapping
        {
            get;
        }
        public double SourceHlgSystemGamma
        {
            get;
        }
        public double DestinationHlgSystemGamma
        {
            get;
        }
    }

    internal static class AnalyticTransformPreparation
    {
        public static bool HasValidNumerics(PreparedTransformRequest? request) => AnalyticTransformPlan.HasValidNumerics(request);
        /// <summary>変換要求から数値計画を作り、作れない場合は理由を返します。</summary>
        /// <returns>成功時は <see langword="true"/> です。失敗時の <paramref name="parameters"/> は <see langword="null"/> です。</returns>
        public static bool TryCreate(PreparedTransformRequest request, out AnalyticTransformParameters? parameters, out string reason)
        {
            if (!HasValidNumerics(request))
            {
                parameters = null;
                reason = "analytic-request-invalid";
                return false;
            }
            return TryCreateWithValidatedNumerics(request, out parameters, out reason);
        }

        // 呼出側で同じ要求の数値条件を検証済みとし、生成した行列の検証はここで行う。
        internal static bool TryCreateWithValidatedNumerics(PreparedTransformRequest request,
            out AnalyticTransformParameters? parameters, out string reason)
        {
            parameters = null;
            AnalyticTransformPlan plan;
            try
            {
                plan = AnalyticTransformPlan.Create(request);
            }
            catch (InvalidDataException)
            {
                reason = "analytic-singular-gamut";
                return false;
            }

            if (!plan.HasFiniteConstants)
            {
                reason = "analytic-nonfinite-matrix";
                return false;
            }

            parameters = new(plan);
            reason = "";
            return true;
        }
    }
}
