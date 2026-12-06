using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Definitions
{
    /// <summary>種類ごとの規則に合格した不変の色定義です。数値計画を作る際の入力として使います。</summary>
    internal abstract class TypedColorDefinition
    {
        internal TypedColorDefinition(ColorDefinitionDocument source) => Source = source;
        public ColorDefinitionDocument Source
        {
            get;
        }
        public static TypedColorDefinition Read(ColorDefinitionDocument source)
        {
            ArgumentNullException.ThrowIfNull(source);
            return source.ReadTyped();
        }
    }

    internal sealed class RgbPrimariesDefinition : TypedColorDefinition
    {
        internal RgbPrimariesDefinition(ColorDefinitionDocument source, TransformPrimaries primaries,
            double[] matrix) : base(source) { Primaries = primaries; RgbToXyz = Array.AsReadOnly((double[])matrix.Clone()); }
        public TransformPrimaries Primaries
        {
            get;
        }
        /// <summary>定義が指定した基準白に対する RGB→XYZ 行列です。行優先で保持します。</summary>
        public IReadOnlyList<double> RgbToXyz
        {
            get;
        }
    }

    internal enum ColorLinearUnit
    {
        RelativeWhite, AbsoluteNits, SceneRelative
    }
    internal enum ScalarExtensionPolicy
    {
        ExpressionDefined, Reject
    }
    internal sealed record ScalarDomain(double Minimum, double Maximum);
    internal sealed record ColorExpressionParameter(string Id, string DisplayName, double Default,
        double Minimum, double Maximum, double Step);

    internal sealed class TransferDefinition : TypedColorDefinition
    {
        internal TransferDefinition(ColorDefinitionDocument source, ColorLinearUnit unit, double? sceneUnitNits,
            string decode, string? encode, IReadOnlyDictionary<string, ColorExpressionParameter> parameters,
            ScalarDomain domain, ScalarExtensionPolicy extension, string? requiredVectorOperation) : base(source)
        {
            Unit = unit;
            SceneUnitNits = sceneUnitNits;
            Decode = decode;
            Encode = encode;
            Parameters = parameters;
            Domain = domain;
            Extension = extension;
            RequiredVectorOperation = requiredVectorOperation;
        }
        public ColorLinearUnit Unit
        {
            get;
        }
        public double? SceneUnitNits
        {
            get;
        }
        public string Decode
        {
            get;
        }
        /// <summary>符号化の式です。逆変換を定義していない場合は <see langword="null"/> です。</summary>
        public string? Encode
        {
            get;
        }
        public bool HasInverse => Encode is not null;
        internal PluginApi.TransferFunction? SampledTransfer { get; init; }
        internal double? SampleUnitNits { get; init; }
        public IReadOnlyDictionary<string, ColorExpressionParameter> Parameters
        {
            get;
        }
        public ScalarDomain Domain
        {
            get;
        }
        public ScalarExtensionPolicy Extension
        {
            get;
        }
        public string? RequiredVectorOperation
        {
            get;
        }
    }

    internal sealed class EncodingDefinition : TypedColorDefinition
    {
        internal EncodingDefinition(ColorDefinitionDocument source, EncodingReference primaries,
            EncodingReference transfer, EncodingReference? vector) : base(source)
        {
            Primaries = primaries;
            Transfer = transfer;
            Vector = vector;
        }
        public EncodingReference Primaries
        {
            get;
        }
        public EncodingReference Transfer
        {
            get;
        }
        public EncodingReference? Vector
        {
            get;
        }
    }

    /// <summary>RGB から求めた輝度に応じて働く HLG OOTF の定義です。成分ごとの逆 OETF と組み合わせて使います。</summary>
    internal sealed class HlgVectorDefinition : TypedColorDefinition
    {
        internal HlgVectorDefinition(ColorDefinitionDocument source, EncodingReference primaries,
            double peakNits, double systemGamma) : base(source)
        {
            Primaries = primaries;
            PeakNits = peakNits;
            SystemGamma = systemGamma;
        }
        public EncodingReference Primaries
        {
            get;
        }
        public double PeakNits
        {
            get;
        }
        public double SystemGamma
        {
            get;
        }
    }

    /// <summary>入力を等間隔に区切った RGB 三成分のテーブルです。逆変換を宣言するには各成分の値が狭義単調増加である必要があります。</summary>
    internal sealed class CurveTableDefinition : TypedColorDefinition
    {
        internal CurveTableDefinition(ColorDefinitionDocument source, ScalarDomain domain,
            double[][] channels, bool hasInverse) : base(source)
        {
            Domain = domain;
            HasInverse = hasInverse;
            Channels = Array.AsReadOnly(channels.Select(channel => (IReadOnlyList<double>)Array.AsReadOnly((double[])channel.Clone())).ToArray());
        }
        public ScalarDomain Domain
        {
            get;
        }
        public bool HasInverse
        {
            get;
        }
        public IReadOnlyList<IReadOnlyList<double>> Channels
        {
            get;
        }
    }
}
