using Vortice.D3DCompiler;
using System.Text;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;

namespace YMM4ColorManagementPlugin.ShaderBuild;

/// <summary>同じ色変換を単独描画と Direct2D のリンク描画で使うため、両方のバイトコードを一つにまとめます。</summary>
internal static class FixedGraphCompiler
{
    internal static void Compile(string output)
    {
        var transfers = Source("GraphTransfers.hlsli")
            .Replace("// DecodeTransferCases", Cases("Decode", GraphTransferSelectors.SourceIdentity), StringComparison.Ordinal)
            .Replace("// EncodeTransferCases", Cases("Encode", GraphTransferSelectors.TargetIdentity), StringComparison.Ordinal);
        var body = "#define GRAPH_MAPPING 1\n" + Source("TransferFunctions.hlsli") + transfers + Source("GraphMapping.hlsli");
        CompileDrawing(output, "FixedGraph.hlsl", body);
    }

    internal static void CompileIccDecode(string output) => CompileDrawing(output, "IccDecode.hlsl", Source("IccDecode.hlsl"));

    private static void CompileDrawing(string output, string sourceName, string body)
    {
        const ShaderFlags flags = ShaderFlags.OptimizationLevel3;
        using var pixel = Compiler.Compile(body + Source("GraphPixel.hlsl"), "main", sourceName, "ps_5_0", flags);
        using var library = Compiler.Compile(body + Source("GraphLibrary.hlsl"), null!, sourceName, "lib_5_0", flags);
        using var linked = Compiler.SetBlobPart(pixel.BufferPointer, pixel.BufferSize,
            ShaderBytecodePart.PrivateData, 0, library.BufferPointer, library.BufferSize);

        var temporary = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, linked.AsBytes());
            File.Move(temporary, output, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static string Cases(string direction, int identityFlag)
    {
        var ids = new HashSet<int>();
        var source = new StringBuilder();
        foreach (var kind in Enum.GetValues<TransferFunctionKind>())
        {
            var id = GraphTransferSelectors.Get(kind);
            if (!ids.Add(id) || id is < 0 or > 16777216)
            {
                throw new InvalidDataException($"Invalid graph transfer selector: {kind} ({id})");
            }

            source.AppendLine($"case {id}u:");
            if (kind == TransferFunctionKind.Linear)
            {
                source.AppendLine($"    if (((uint)GraphSelectors.w & {identityFlag}u) != 0u) return {direction}LinearIdentityApply(value,result);");
            }
            source.AppendLine($"    return {direction}{kind}Apply(value,result);");
        }
        return source.ToString();
    }

    private static string Source(string name)
    {
        using var stream = typeof(FixedGraphCompiler).Assembly.GetManifestResourceStream("ColorTransform." + name)
            ?? throw new InvalidOperationException($"Missing graph shader source: {name}");
        using var reader = new StreamReader(stream);
        // D3DCompiler の文字列引数では文字数とバイト数を一致させる。
        var source = new StringBuilder();
        while (reader.ReadLine() is { } line)
        {
            if (!line.TrimStart().StartsWith("//", StringComparison.Ordinal) || line.Contains("TransferCases", StringComparison.Ordinal))
            {
                source.Append(line).Append('\n');
            }
        }
        return source.ToString();
    }
}
