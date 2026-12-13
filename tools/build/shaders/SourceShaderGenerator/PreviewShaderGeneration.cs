using System.IO;
using YMM4ColorManagementPlugin.ShaderBuild;

namespace YMM4ColorManagementPlugin.SourceShaderGenerator
{
    internal static class PreviewShaderGeneration
    {
        internal static void Write(string directory)
        {
            Directory.CreateDirectory(directory);
            (string Name, string SourceName, string Source)[] shaders =
            [
                ("WindowsManagedPreviewShader", "YMM4Hdr.WindowsManagedPreviewShader.hlsl", WindowsManagedPreviewShaderSource.Source),
                ("WindowsProjectPreviewAppearanceShader", "YMM4ColorManagementPlugin.WindowsAppearance.hlsl", WindowsProjectPreviewAppearanceShaderSource.Source),
                ("PreviewSrgbEncodingShader", "YMM4Hdr.PreviewSrgbEncodingShader.hlsl", PreviewSrgbEncodingShaderSource.Source),
                ("ControllerShadowCutoffShader", "ControllerShadowCutoff.hlsl", ControllerShadowShaderSource.Cutoff),
                ("ControllerShadowMultiplyShader", "ControllerShadowMultiply.hlsl", ControllerShadowShaderSource.Multiply),
            ];

            foreach (var (name, sourceName, source) in shaders)
            {
                ShaderBytecodeOutput.Compile(Path.Combine(directory, name + ".cso"), source, sourceName, "main", "ps_5_0");
            }

            Console.WriteLine($"Compiled {shaders.Length} preview pixel shaders.");
        }
    }
}
