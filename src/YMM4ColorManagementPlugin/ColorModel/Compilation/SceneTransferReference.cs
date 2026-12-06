using System.Globalization;
using System.Text.RegularExpressions;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
namespace YMM4ColorManagementPlugin.ColorModel.Compilation
{
    /// <summary>基準信号を復号式の x に代入し、シーン相対の係数を一つ求めます。</summary>
    internal static class SceneTransferReference
    {
        public static double Coefficient(TransferDefinition curve, double signal)
        {
            // x の識別子だけを置換する。負の信号でも式の演算順を保てるよう括弧で囲む。
            var expression = Regex.Replace(curve.Decode, @"\bx\b", "(" + signal.ToString("R", CultureInfo.InvariantCulture) + ")");
            var folded = ScalarExpression.Parse(expression).Ast;
            if (folded.Op != "constant" || folded.Number <= 0)
            {
                throw new System.IO.InvalidDataException("cst-scene-reference-invalid");
            }

            return folded.Number;
        }
    }
}
