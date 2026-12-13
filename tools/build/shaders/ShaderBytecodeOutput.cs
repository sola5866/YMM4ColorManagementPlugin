using System.IO;
using Vortice.D3DCompiler;

namespace YMM4ColorManagementPlugin.ShaderBuild
{
    internal static class ShaderBytecodeOutput
    {
        internal static void Compile(string output, string source, string sourceName, string entry, string profile)
        {
            using var shader = Compiler.Compile(source, entry, sourceName, profile);
            var temporary = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
            // 増分ビルドが書きかけの出力を完成済みとみなさないよう、書き終えてから置き換える。
            try
            {
                File.WriteAllBytes(temporary, shader.AsBytes());
                File.Move(temporary, output, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
    }
}
