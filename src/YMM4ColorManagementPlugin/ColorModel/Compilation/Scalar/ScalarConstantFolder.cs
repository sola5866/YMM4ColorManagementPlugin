namespace YMM4ColorManagementPlugin.ColorModel.Compilation.Scalar
{
    /// <summary>定数だけで決まる部分式を評価し、画素値 x や記号パラメーターに依存する式を保持します。</summary>
    internal static class ScalarConstantFolder
    {
        internal static ScalarNode Fold(ScalarNode node)
        {
            if (node.Op is "constant" or "x" or "parameter")
            {
                return node;
            }

            if (node.Op == "?:")
            {
                var condition = Fold(node.Children[0]);
                // 条件まで定数なら、通る枝だけを評価する。通らない枝の log(-1) などは結果に影響させない。
                if (condition.Op == "constant")
                {
                    return Fold(node.Children[condition.Number != 0 ? 1 : 2]);
                }

                return new("?:", false, 0, condition, Fold(node.Children[1]), Fold(node.Children[2]));
            }
            var children = node.Children.Select(Fold).ToArray();
            if (children.Any(child => child.Op != "constant"))
            {
                return new(node.Op, node.Boolean, 0, children);
            }

            var a = children[0].Number;
            var b = children.Length == 2 ? children[1].Number : 0;
            var value = node.Op switch
            {
                "neg" => -a,
                "+" => a + b,
                "-" => a - b,
                "*" => a * b,
                "/" => a / b,
                "<" => a < b ? 1 : 0,
                "<=" => a <= b ? 1 : 0,
                ">" => a > b ? 1 : 0,
                ">=" => a >= b ? 1 : 0,
                "==" => a == b ? 1 : 0,
                "!=" => a != b ? 1 : 0,
                "abs" => Math.Abs(a),
                "sign" => Math.Sign(a),
                "pow" => Math.Pow(a, b),
                "sqrt" => Math.Sqrt(a),
                "min" => Math.Min(a, b),
                "max" => Math.Max(a, b),
                "log" => Math.Log(a),
                "log2" => Math.Log2(a),
                "log10" => Math.Log10(a),
                "exp" => Math.Exp(a),
                "exp2" => Math.Pow(2, a),
                _ => throw new InvalidOperationException("color-expression-unvalidated-operation")
            };
            ScalarParser.RequireFloat(value);
            return new("constant", node.Boolean, value);
        }
    }
}
