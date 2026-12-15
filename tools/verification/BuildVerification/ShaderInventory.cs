using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Resources;
using System.Security.Cryptography;
using System.Text.Json;

internal static partial class BuildVerification
{
    private sealed record ShaderResource(string Dll, string Resource, string Profile, int Bytes, string Sha256);

    internal static void WriteShaderInventory()
    {
        var shaders = new List<ShaderResource>();
        foreach (var component in Products.Keys)
        {
            var path = ProductOutput(component);
            using var pe = new PEReader(File.OpenRead(path));
            if (component is "PluginApi" or "Rendering.DirectX")
            {
                Check(!ResourceNames(pe).Any());
            }
            var start = shaders.Count;
            CollectShaders(pe, Path.GetFileName(path), shaders);
            // 必須名と形式は RequiredResources で照合する。他 DLL への複製や余分なバイトコードも拒否する。
            int expected = component switch
            {
                "Integration" or "VideoEffect.ColorSpaceTransform" => 1,
                "Rendering.DirectX.Runtime" => 6,
                "Preview" => 5,
                "FileSource.FFmpeg" => 15,
                "FileWriter.FFmpeg" => 7,
                _ => 0,
            };
            if (shaders.Count - start != expected)
            {
                throw new InvalidDataException($"{component}: expected {expected} shaders, found {shaders.Count - start}.");
            }
        }

        // 試験用の定義が実際に組み込まれたことも確認できるよう、DLL 側の件数を記録する。
        using var model = new PEReader(File.OpenRead(ProductOutput("ColorModel")));
        var transferCount = ResourceNames(model).Count(name =>
            name.StartsWith(ProductIdentityPrefix + ".ColorModel.Presets.v1.transfers.", StringComparison.Ordinal)
            && name.EndsWith(".json", StringComparison.Ordinal));
        Check(transferCount > 0 && shaders.Count > 0);
        var report = new
        {
            TransferCount = transferCount,
            Shaders = shaders.OrderBy(item => item.Dll, StringComparer.Ordinal)
                .ThenBy(item => item.Resource, StringComparer.Ordinal)
        };
        var directory = Directory.CreateDirectory(Path.Combine(Root(), "artifacts", "test-runs"));
        var output = Path.Combine(directory.FullName, "shader-inventory.json");
        File.WriteAllText(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Shader inventory: {shaders.Count} resources, {shaders.Sum(item => item.Bytes)} bytes, {output}");
    }

    private static IEnumerable<string> ResourceNames(PEReader pe)
    {
        var metadata = pe.GetMetadataReader();
        foreach (var handle in metadata.ManifestResources)
        {
            var resource = metadata.GetManifestResource(handle);
            Check(resource.Implementation.IsNil);
            yield return metadata.GetString(resource.Name);
        }
    }

    private static void CollectShaders(PEReader pe, string dll, List<ShaderResource> shaders)
    {
        foreach (var name in ResourceNames(pe))
        {
            if (name.EndsWith(".WorkingGraphTransform.cso", StringComparison.Ordinal) ||
                name.EndsWith(".PreviewWorkingDecode.cso", StringComparison.Ordinal) ||
                name.EndsWith(".WorkingRgb.cso", StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Retired working shader in {dll}: {name}");
            }

            if (name.EndsWith(".cso", StringComparison.Ordinal) || name == ProductIdentityPrefix + ".Cst.Bytecode")
            {
                Add(name, ReadResource(pe, name));
            }
            else if (name.EndsWith(".DecodedVideoShaders.resources", StringComparison.Ordinal))
            {
                using var table = new ResourceReader(new MemoryStream(ReadResource(pe, name)));
                var entries = table.GetEnumerator();
                while (entries.MoveNext())
                {
                    var key = (string)entries.Key;
                    table.GetResourceData(key, out var type, out var data);
                    Check(type == "ResourceTypeCode.ByteArray" && BinaryPrimitives.ReadInt32LittleEndian(data) == data.Length - sizeof(int));
                    Add(name + "/" + key, data.AsSpan(sizeof(int)));
                }
            }
        }

        void Add(string name, ReadOnlySpan<byte> bytes)
        {
            var profiles = new List<string>();
            ReadProfiles(bytes, profiles);
            Check(profiles.Count > 0);
            shaders.Add(new(dll, name, string.Join("+", profiles.Distinct()), bytes.Length, Convert.ToHexString(SHA256.HashData(bytes))));
        }
    }

    // 単独描画用 DXBC の PRIV 内にリンク用ライブラリがある場合も、配布サイズは外側の一件だけを数える。
    private static void ReadProfiles(ReadOnlySpan<byte> bytes, List<string> profiles)
    {
        Check(bytes.StartsWith("DXBC"u8) && BinaryPrimitives.ReadInt32LittleEndian(bytes[24..]) == bytes.Length);
        int count = BinaryPrimitives.ReadInt32LittleEndian(bytes[28..]);
        Check(count > 0 && count <= (bytes.Length - 32) / sizeof(int));
        for (int i = 0; i < count; i++)
        {
            int offset = BinaryPrimitives.ReadInt32LittleEndian(bytes[(32 + i * sizeof(int))..]);
            var block = bytes[offset..];
            var tag = block[..4];
            var data = block.Slice(8, BinaryPrimitives.ReadInt32LittleEndian(block[4..]));
            if ((tag.SequenceEqual("PRIV"u8) || tag.SequenceEqual("LIBF"u8)) && data.StartsWith("DXBC"u8))
            {
                ReadProfiles(data, profiles);
            }
            else if (tag.SequenceEqual("SHEX"u8) || tag.SequenceEqual("SHDR"u8))
            {
                uint version = BinaryPrimitives.ReadUInt32LittleEndian(data);
                var stage = (version >> 16) switch
                {
                    0 => "ps",
                    5 => "cs",
                    0xfff0 => "lib",
                    _ => throw new InvalidDataException($"Unknown shader version 0x{version:x8}")
                };
                profiles.Add($"{stage}_{(version >> 4) & 15}_{version & 15}");
            }
        }
    }
}
