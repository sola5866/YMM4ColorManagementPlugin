// 提示処理から受け取った診断値を、プレビュー共通のカテゴリで Trace に出力する。
using System.Diagnostics;

namespace YMM4ColorManagementPlugin.Preview.Diagnostics
{
    internal static class WindowsPipelineDiagnosticLog
    {
        public static void Write(object value) => Trace.WriteLine(value, "YMM4ColorManagementPlugin.Preview.ColorManagement");
    }
}
