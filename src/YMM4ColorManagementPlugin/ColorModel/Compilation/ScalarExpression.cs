using YMM4ColorManagementPlugin.ColorModel.Compilation.Scalar;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Compilation
{
    /// <summary>scalar-expression-v1 の式を検証し、変更できない数値の構文木を公開します。</summary>
    internal sealed class ScalarExpression
    {
        private ScalarExpression(ScalarNode root)
        {
            Root = root;
            Ast = Project(root);
        }
        internal ScalarNode Root
        {
            get;
        }
        public ScalarAstNode Ast
        {
            get;
        }

        /// <summary>引数の値を有限の定数として式に代入します。条件が定数なら選ばれた枝だけを評価します。</summary>
        public static ScalarExpression Parse(string source, IReadOnlyDictionary<string, double>? parameters = null)
            => new(ScalarConstantFolder.Fold(new ScalarParser(source, parameters).Parse()));

        // シェーダー生成時に定数を外から渡せるよう、指定されたパラメーターを記号として残す。
        internal static ScalarNode ParseSymbolic(string source, IReadOnlyDictionary<string, double> parameters, IReadOnlySet<string> symbolic)
            => ScalarConstantFolder.Fold(new ScalarParser(source, parameters, symbolic).Parse());

        private static ScalarAstNode Project(ScalarNode node)
            => new(node.Op, node.Boolean, node.Number, node.Children.Select(Project).ToArray());
    }
}
