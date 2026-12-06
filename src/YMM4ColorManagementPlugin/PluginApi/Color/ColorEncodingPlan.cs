namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    /// <summary>確定した数値計算の準備です。GPU のコンパイルと実行の成立は各段階で確認します。</summary>
    internal sealed class ColorEncodingPlan
    {
        private readonly Lazy<string> legacyIdentity;
        private readonly bool compilerPrepared;
        private string? preparationDescription;

        public ColorEncodingPlan(EncodingReference encoding, EncodingParameters parameters, string planIdentity,
            bool hasInverse, Matrix3x3Values rgbToCanonical, Matrix3x3Values canonicalToRgb,
            float scaleTo100Nits, TransferPlan transfer)
            : this(encoding, parameters, ValidateIdentity(planIdentity), hasInverse,
                rgbToCanonical, canonicalToRgb, scaleTo100Nits, transfer, compilerPrepared: false)
        {
        }

        internal ColorEncodingPlan(EncodingReference encoding, EncodingParameters parameters, Lazy<string> legacyIdentity,
            bool hasInverse, Matrix3x3Values rgbToCanonical, Matrix3x3Values canonicalToRgb,
            float scaleTo100Nits, TransferPlan transfer, bool compilerPrepared = true)
        {
            ArgumentNullException.ThrowIfNull(encoding);
            ArgumentNullException.ThrowIfNull(parameters);
            ArgumentNullException.ThrowIfNull(rgbToCanonical);
            ArgumentNullException.ThrowIfNull(canonicalToRgb);
            ArgumentNullException.ThrowIfNull(transfer);
            this.legacyIdentity = legacyIdentity;
            this.compilerPrepared = compilerPrepared;
            if (!float.IsFinite(scaleTo100Nits) || scaleTo100Nits <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(scaleTo100Nits));
            }

            var inverseScale = (float)(1.0 / scaleTo100Nits);
            if (!float.IsFinite(inverseScale) || inverseScale <= 0 ||
                transfer.TableData is not null && (!float.IsNormal(scaleTo100Nits) || hasInverse && !float.IsNormal(inverseScale)))
            {
                throw new ArgumentException("color-plan-scale-unrepresentable");
            }

            if (hasInverse && !transfer.SupportsInverse)
            {
                throw new ArgumentException("color-plan-inverse-unavailable");
            }

            Encoding = encoding;
            Parameters = parameters;
            HasInverse = hasInverse;
            RgbToCanonical = rgbToCanonical;
            CanonicalToRgb = canonicalToRgb;
            ScaleTo100Nits = scaleTo100Nits;
            Transfer = transfer;
        }
        public EncodingReference Encoding
        {
            get;
        }
        public EncodingParameters Parameters
        {
            get;
        }
        /// <summary>SDK 6 の計画識別値です。数値計画の受け渡しには計画自体を使います。</summary>
        public string PlanIdentity => legacyIdentity.Value;
        internal bool HasLegacyIdentity => legacyIdentity.IsValueCreated;
        public bool HasInverse
        {
            get;
        }
        public Matrix3x3Values RgbToCanonical
        {
            get;
        }
        public Matrix3x3Values CanonicalToRgb
        {
            get;
        }
        public float ScaleTo100Nits
        {
            get;
        }
        public TransferPlan Transfer
        {
            get;
        }

        internal bool MatchesPreparation(ColorEncodingPlan other)
            => ReferenceEquals(this, other)
                || Encoding == other.Encoding && Parameters.MatchExactly(other.Parameters)
                    && (compilerPrepared && other.compilerPrepared
                        || HasInverse == other.HasInverse && ScaleTo100Nits == other.ScaleTo100Nits
                            && ReferenceEquals(Transfer, other.Transfer)
                            && SameMatrix(RgbToCanonical, other.RgbToCanonical)
                            && SameMatrix(CanonicalToRgb, other.CanonicalToRgb));

        private static bool SameMatrix(Matrix3x3Values left, Matrix3x3Values right)
        {
            if (ReferenceEquals(left, right))
            {
                return true;
            }

            for (var i = 0; i < left.Values.Count; i++)
            {
                if (BitConverter.SingleToInt32Bits(left.Values[i]) != BitConverter.SingleToInt32Bits(right.Values[i]))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>解決済みの定義参照と適用した数値条件を、比較用の文字列として返します。</summary>
        public string DescribePreparation()
            => Volatile.Read(ref preparationDescription) ?? LazyInitializer.EnsureInitialized(ref preparationDescription, CreatePreparationDescription);

        private string CreatePreparationDescription()
        {
            var p = Parameters;
            var basis = FormattableString.Invariant($"{Encoding.Scope}/{Encoding.Id}/{Encoding.Digest}/{p.SdrWhiteNits:R}/{p.SceneUnitNits:R}/{p.HlgPeakNits:R}/{p.HlgSystemGamma:R}");
            if (p.TransferParameters.Count == 0)
            {
                return basis;
            }

            return basis + "/" + string.Concat(p.TransferParameters.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => FormattableString.Invariant($"{pair.Key.Length}:{pair.Key}={pair.Value:R}/")));
        }

        private static Lazy<string> ValidateIdentity(string value)
        {
            var identity = new EncodingReference(DefinitionScope.Catalog, "plan", value).Digest;
            return new(() => identity);
        }
    }
}
