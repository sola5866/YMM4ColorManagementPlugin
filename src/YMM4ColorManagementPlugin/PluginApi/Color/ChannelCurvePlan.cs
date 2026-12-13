namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    internal enum ChannelCurveKind
    {
        BuiltIn, Identity, Gamma, Srgb, Parametric, Table
    }

    /// <summary>選択した曲線の種類で使用する項目だけを指定します。</summary>
    internal sealed class ChannelCurvePlan
    {
        public ChannelCurvePlan(ChannelCurveKind kind, TransferFunctionKind function = TransferFunctionKind.Linear,
            bool hasInverse = true, double? gamma = null, int? parametricType = null,
            IReadOnlyList<double>? parameters = null, int? tableChannel = null, double? linearUnitNits = null,
            TransferFunction? sampledTransfer = null)
        {
            if (!Enum.IsDefined(kind))
            {
                throw new ArgumentOutOfRangeException(nameof(kind));
            }

            var copy = parameters?.ToArray() ?? [];
            foreach (var value in copy)
            {
                RequireFloat(value);
            }

            if (kind != ChannelCurveKind.BuiltIn &&
                    (function != TransferFunctionKind.Linear || !hasInverse || linearUnitNits is not null || sampledTransfer is not null) ||
                kind is not (ChannelCurveKind.Gamma or ChannelCurveKind.BuiltIn) && gamma is not null ||
                kind != ChannelCurveKind.Parametric && (parametricType is not null || copy.Length != 0) ||
                kind != ChannelCurveKind.Table && tableChannel is not null)
            {
                throw new ArgumentException("color-curve-unexpected-fields");
            }

            switch (kind)
            {
                case ChannelCurveKind.BuiltIn:
                    if (!Enum.IsDefined(function) || (function == TransferFunctionKind.Gamma) != gamma.HasValue ||
                        (function == TransferFunctionKind.Sampled) != (sampledTransfer is not null) ||
                        sampledTransfer is not null && (sampledTransfer.Kind != TransferFunctionKind.Sampled || linearUnitNits is not null))
                    {
                        throw new ArgumentException("color-curve-invalid-function");
                    }

                    if (linearUnitNits is { } unit)
                    {
                        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(unit);
                        RequireFloat(unit);
                        RequireFloat(1 / unit);
                    }
                    if (gamma is { } exponent)
                    {
                        RequireFloat(1 / exponent);
                        goto case ChannelCurveKind.Gamma;
                    }
                    break;
                case ChannelCurveKind.Gamma:
                    if (gamma is null || gamma <= 0)
                    {
                        throw new ArgumentException("color-curve-positive-gamma-required");
                    }

                    RequireFloat(gamma.Value);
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
            Function = function;
            LinearUnitNits = linearUnitNits;
            SampledTransfer = sampledTransfer;
            HasInverse = hasInverse;
            Gamma = gamma;
            ParametricType = parametricType;
            Parameters = Array.AsReadOnly(copy);
            TableChannel = tableChannel;
        }
        public ChannelCurveKind Kind
        {
            get;
        }
        public TransferFunctionKind Function { get; }
        public double? LinearUnitNits { get; }
        public TransferFunction? SampledTransfer { get; }
        public bool HasInverse { get; }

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

        internal static void RequireFloat(double value)
        {
            var narrowed = (float)value;
            if (!float.IsFinite(narrowed) || value != 0 && narrowed == 0)
            {
                throw new ArgumentException("color-expression-constant-outside-float32");
            }
        }
    }
}
