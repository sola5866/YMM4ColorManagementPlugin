using System.IO;
using System.Reflection;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    internal static class ShaderBytecodeResource
    {
        internal static byte[] Read(Assembly assembly, string name)
        {
            using var stream = assembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"Embedded shader bytecode missing: {name}");
            using var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            return bytes.ToArray();
        }
    }
}
