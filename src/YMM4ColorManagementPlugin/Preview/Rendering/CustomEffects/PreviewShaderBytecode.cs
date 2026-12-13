using System.IO;

namespace YMM4ColorManagementPlugin.Preview.Rendering.CustomEffects
{
    internal static class PreviewShaderBytecode
    {
        internal static byte[] Read(string shaderName)
        {
            var resourceName = $"YMM4ColorManagementPlugin.Preview.Shaders.{shaderName}.cso";
            using var stream = typeof(PreviewShaderBytecode).Assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException($"Preview shader bytecode is missing: {resourceName}");
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }
    }
}
