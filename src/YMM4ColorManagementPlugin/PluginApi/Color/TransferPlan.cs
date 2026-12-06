namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    internal enum ExtensionMode
    {
        ExpressionDefined, Reject
    }

    /// <summary>RGB の曲線と数値の定義域をまとめます。GPU に転送する配置は含みません。</summary>
    internal sealed class TransferPlan
    {
        public TransferPlan(ChannelCurvePlan red, ChannelCurvePlan green, ChannelCurvePlan blue,
            double domainMinimum, double domainMaximum, bool rejectOutsideDomain,
            ExtensionMode extensionMode, CurveTableData? tableData = null, HlgOotfParameters? hlg = null)
        {
            ArgumentNullException.ThrowIfNull(red);
            ArgumentNullException.ThrowIfNull(green);
            ArgumentNullException.ThrowIfNull(blue);
            ScalarAstNode.RequireFloat(domainMinimum);
            ScalarAstNode.RequireFloat(domainMaximum);
            var minimum = (float)domainMinimum;
            var maximum = (float)domainMaximum;
            var width = maximum - minimum;
            if (minimum >= maximum || !float.IsFinite(width) || !Enum.IsDefined(extensionMode) ||
                rejectOutsideDomain != (extensionMode == ExtensionMode.Reject))
            {
                throw new ArgumentException("color-transfer-domain-invalid");
            }

            var curves = new[] { red, green, blue };
            var needsTable = curves.Any(c => c.Kind == ChannelCurveKind.Table);
            if (needsTable != (tableData is not null) || hlg is not null && tableData is not null)
            {
                throw new ArgumentException("color-transfer-table-conflict");
            }

            if (needsTable && curves.Any(curve => curve.Kind == ChannelCurveKind.Table &&
                tableData!.Channels[curve.TableChannel!.Value].Count < 2))
            {
                throw new ArgumentException("color-transfer-empty-table-channel");
            }

            if (needsTable && (extensionMode != ExtensionMode.Reject ||
                !NormalOrZero(minimum) || !NormalOrZero(maximum) || !NormalOrZero(width)))
            {
                throw new ArgumentException("color-table-domain-unrepresentable");
            }

            Red = red;
            Green = green;
            Blue = blue;
            DomainMinimum = domainMinimum;
            DomainMaximum = domainMaximum;
            RejectOutsideDomain = rejectOutsideDomain;
            ExtensionMode = extensionMode;
            TableData = tableData;
            Hlg = hlg;
        }
        public ChannelCurvePlan Red
        {
            get;
        }
        public ChannelCurvePlan Green
        {
            get;
        }
        public ChannelCurvePlan Blue
        {
            get;
        }
        public double DomainMinimum
        {
            get;
        }
        public double DomainMaximum
        {
            get;
        }
        public bool RejectOutsideDomain
        {
            get;
        }
        public ExtensionMode ExtensionMode
        {
            get;
        }
        public CurveTableData? TableData
        {
            get;
        }
        public HlgOotfParameters? Hlg
        {
            get;
        }
        private static bool NormalOrZero(float value) => value == 0 || float.IsNormal(value);
        internal bool SupportsInverse => new[] { Red, Green, Blue }.All(curve => curve.Kind switch
        {
            ChannelCurveKind.ScalarAst => curve.EncodeAst is not null,
            ChannelCurveKind.Table => TableData!.HasStrictInverse(curve.TableChannel!.Value),
            // ICC と同様に、パラメトリック曲線を逆変換できるかは ColorModel の準備段階で決まる。
            ChannelCurveKind.Parametric => false,
            _ => true,
        });
    }
}
