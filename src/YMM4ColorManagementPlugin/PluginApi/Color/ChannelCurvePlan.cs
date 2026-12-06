namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    internal enum ChannelCurveKind
    {
        ScalarAst, Identity, Gamma, Srgb, Parametric, Table
    }

    /// <summary>選択した曲線の種類で使用する項目だけを指定します。</summary>
    internal sealed class ChannelCurvePlan
    {
        public ChannelCurvePlan(ChannelCurveKind kind, ScalarAstNode? decodeAst = null,
            ScalarAstNode? encodeAst = null, double? gamma = null, int? parametricType = null,
            IReadOnlyList<double>? parameters = null, int? tableChannel = null)
        {
            if (!Enum.IsDefined(kind))
            {
                throw new ArgumentOutOfRangeException(nameof(kind));
            }

            var copy = parameters?.ToArray() ?? [];
            foreach (var value in copy)
            {
                ScalarAstNode.RequireFloat(value);
            }

            if (kind != ChannelCurveKind.ScalarAst && (decodeAst is not null || encodeAst is not null) ||
                kind != ChannelCurveKind.Gamma && gamma is not null ||
                kind != ChannelCurveKind.Parametric && (parametricType is not null || copy.Length != 0) ||
                kind != ChannelCurveKind.Table && tableChannel is not null)
            {
                throw new ArgumentException("color-curve-unexpected-fields");
            }

            switch (kind)
            {
                case ChannelCurveKind.ScalarAst:
                    if (decodeAst is null || decodeAst.Boolean || encodeAst?.Boolean == true)
                    {
                        throw new ArgumentException("color-curve-numeric-ast-required");
                    }

                    break;
                case ChannelCurveKind.Gamma:
                    if (gamma is null || gamma <= 0)
                    {
                        throw new ArgumentException("color-curve-positive-gamma-required");
                    }

                    ScalarAstNode.RequireFloat(gamma.Value);
                    break;
                case ChannelCurveKind.Parametric:
                    var required = parametricType switch
                    {
                        0 => 1,
                        1 => 3,
                        2 => 4,
                        3 => 5,
                        4 => 7,
                        _ => -1
                    };
                    if (copy.Length != required || copy[0] <= 0)
                    {
                        throw new ArgumentException("color-curve-parametric-shape");
                    }

                    break;
                case ChannelCurveKind.Table:
                    if (tableChannel is not (>= 0 and <= 2))
                    {
                        throw new ArgumentException("color-curve-table-channel");
                    }

                    break;
            }
            Kind = kind;
            DecodeAst = decodeAst;
            EncodeAst = encodeAst;
            Gamma = gamma;
            ParametricType = parametricType;
            Parameters = Array.AsReadOnly(copy);
            TableChannel = tableChannel;
        }
        public ChannelCurveKind Kind
        {
            get;
        }
        public ScalarAstNode? DecodeAst
        {
            get;
        }
        public ScalarAstNode? EncodeAst
        {
            get;
        }
        public double? Gamma
        {
            get;
        }
        public int? ParametricType
        {
            get;
        }
        public IReadOnlyList<double> Parameters
        {
            get;
        }
        public int? TableChannel
        {
            get;
        }
    }
}
