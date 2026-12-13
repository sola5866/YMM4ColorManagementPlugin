using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Resources;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

internal static partial class BuildVerification
{
    // YMM4 で生成する型を実行せずに、Release DLL の型名と引数なしコンストラクターを確かめる。
    private static void EntryTypes()
    {
        (string Component, string[] Types)[] entries =
        [
            ("Integration", ["ColorManagementPlugin", "Tools.ProjectColorSettings.ProjectColorSettingsToolPlugin", "Settings.NewProjectColorSettings"]),
            ("Preview", ["ColorManagementPreviewPlugin", "ColorManagement.PreviewSettings"]),
            ("FileSource.FFmpeg", ["FFmpegVideoFileSourcePlugin"]),
            ("FileSource.WIC", ["WICImageFileSourcePlugin"]),
            ("FileWriter.FFmpeg", ["FFmpegVideoFileWriterPlugin", "Settings.FFmpegVideoFileWriterSettings"]),
            ("VideoEffect.ColorSpaceTransform", ["ColorSpaceTransformVideoEffect", "GamutMappingVideoEffect", "ToneMappingVideoEffect"]),
        ];
        foreach (var (component, types) in entries)
        {
            using var pe = new PEReader(File.OpenRead(ProductOutput(component)));
            var metadata = pe.GetMetadataReader();
            foreach (var name in types)
            {
                var fullName = $"{ProductIdentityPrefix}.{component}.{name}";
                var type = FindType(metadata, fullName);
                var constructor = type.GetMethods().Select(metadata.GetMethodDefinition).Any(method =>
                {
                    if (metadata.GetString(method.Name) != ".ctor" ||
                        (method.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public)
                    {
                        return false;
                    }

                    var signature = metadata.GetBlobReader(method.Signature);
                    signature.ReadSignatureHeader();
                    return signature.ReadCompressedInteger() == 0;
                });
                if ((type.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public ||
                    (type.Attributes & TypeAttributes.Abstract) != 0 || !constructor)
                {
                    throw new InvalidOperationException($"{fullName} must be public and have a public parameterless constructor.");
                }
            }
        }
    }

    private static TypeDefinition FindType(MetadataReader metadata, string fullName)
    {
        foreach (var handle in metadata.TypeDefinitions)
        {
            var type = metadata.GetTypeDefinition(handle);
            if ($"{metadata.GetString(type.Namespace)}.{metadata.GetString(type.Name)}" == fullName)
            {
                return type;
            }
        }

        throw new InvalidOperationException($"Missing type {fullName}.");
    }

    private static void NoEmbeddedAdapters()
    {
        const string key = ProductIdentityPrefix + ".AdapterProvider.v1";
        foreach (var component in Products.Keys)
        {
            using var pe = new PEReader(File.OpenRead(ProductOutput(component)));
            var metadata = pe.GetMetadataReader();
            const string satellite = "EmbeddedDependencies.ja-JP.resources.dll";
            string[] expected = component switch
            {
                "Integration" or "Preview" => [satellite, "EmbeddedDependencies.0Harmony.dll"],
                _ when Participants.Contains(component) => [satellite],
                _ => [],
            };
            RequireSameNames(component + " embedded assemblies",
                [.. ResourceNames(pe).Where(name => name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))], expected);
            if (expected.Contains(satellite))
            {
                using var resource = new PEReader(new MemoryStream(ReadResource(pe, satellite)));
                var reader = resource.GetMetadataReader();
                var assembly = reader.GetAssemblyDefinition();
                Check(reader.GetString(assembly.Name) == $"{ProductIdentityPrefix}.{component}.resources"
                    && reader.GetString(assembly.Culture) == "ja-JP"
                    && assembly.Version == metadata.GetAssemblyDefinition().Version
                    && reader.MethodDefinitions.Count == 0 && reader.ManifestResources.Count > 0);
            }

            foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
            {
                var attribute = metadata.GetCustomAttribute(handle);
                if (attribute.Constructor.Kind != HandleKind.MemberReference)
                {
                    continue;
                }

                var constructor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
                if (constructor.Parent.Kind != HandleKind.TypeReference)
                {
                    continue;
                }

                var type = metadata.GetTypeReference((TypeReferenceHandle)constructor.Parent);
                if (metadata.GetString(type.Namespace) != "System.Reflection" ||
                    metadata.GetString(type.Name) != "AssemblyMetadataAttribute")
                {
                    continue;
                }

                var value = metadata.GetBlobReader(attribute.Value);
                Check(value.ReadUInt16() == 1);
                if (value.ReadSerializedString() == key)
                {
                    throw new InvalidOperationException($"{component} still declares {key}.");
                }
            }
        }
    }

    private static byte[] ReadResource(PEReader pe, string name)
    {
        var metadata = pe.GetMetadataReader();
        foreach (var handle in metadata.ManifestResources)
        {
            var resource = metadata.GetManifestResource(handle);
            if (resource.Implementation.IsNil && metadata.GetString(resource.Name) == name)
            {
                var resources = pe.PEHeaders.CorHeader!.ResourcesDirectory;
                var reader = pe.GetSectionData(resources.RelativeVirtualAddress).GetReader();
                reader.Offset = checked((int)resource.Offset);
                var size = reader.ReadInt32();
                if (size <= 0 || size > resources.Size - reader.Offset)
                {
                    throw new InvalidOperationException($"Invalid embedded resource size for {name}.");
                }
                return reader.ReadBytes(size);
            }
        }
        throw new InvalidOperationException($"Missing embedded resource {name}.");
    }

    private static void RequiredResources()
    {
        const string cst = "VideoEffect.ColorSpaceTransform";
        const string ffmpeg = "FileSource.FFmpeg";

        static void Require(PEReader pe, string name, Func<byte[], bool> valid)
        {
            if (!valid(ReadResource(pe, name)))
            {
                throw new InvalidOperationException($"Invalid embedded resource format for {name}.");
            }
        }

        static bool IsJson(byte[] bytes)
        {
            using var doc = JsonDocument.Parse(bytes);
            return doc.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array;
        }

        static bool IsDxbc(byte[] bytes) => bytes.AsSpan().StartsWith("DXBC"u8);

        static bool IsToneLut(byte[] bytes)
        {
            if (bytes.Length < sizeof(int))
            {
                return false;
            }

            // 先頭の Int32 が一辺の格子点数。後続の全格子点は RGBA16F の 8 バイトで格納される。
            var size = BinaryPrimitives.ReadInt32LittleEndian(bytes);
            return size is >= 2 and <= 256 && bytes.Length == sizeof(int) + size * size * size * 8;
        }

        using var cstPe = new PEReader(File.OpenRead(ProductOutput(cst)));
        Require(cstPe, $"{ProductIdentityPrefix}.Cst.Bytecode", IsDxbc);
        Require(cstPe, $"{ProductIdentityPrefix}.Cst.Coefficients", IsJson);

        using var preview = new PEReader(File.OpenRead(ProductOutput("Preview")));
        foreach (var shader in new[]
        {
            "WindowsManagedPreviewShader", "WindowsProjectPreviewAppearanceShader", "PreviewSrgbEncodingShader",
            "ControllerShadowCutoffShader", "ControllerShadowMultiplyShader",
        })
        {
            Require(preview, $"{ProductIdentityPrefix}.Preview.Shaders.{shader}.cso", IsDxbc);
        }

        var previewMetadata = preview.GetMetadataReader();
        if (previewMetadata.AssemblyReferences.Select(previewMetadata.GetAssemblyReference)
            .Any(reference => previewMetadata.GetString(reference.Name) == "Vortice.D3DCompiler"))
        {
            throw new InvalidOperationException("Preview must use embedded shader bytecode.");
        }

        foreach (var component in new[] { cst, "Rendering.DirectX.Runtime" })
        {
            using var pe = new PEReader(File.OpenRead(ProductOutput(component)));
            foreach (var lut in new[] { "Ymm4Hlg", "Ymm4Pq" })
            {
                Require(pe, $"{ProductIdentityPrefix}.Cst.{lut}", IsToneLut);
            }
        }

        using var ffmpegPe = new PEReader(File.OpenRead(ProductOutput(ffmpeg)));
        foreach (var profile in new[]
        {
            "bt709-d65-srgb", "bt709-d65-gamma-2.4", "bt2020-d65-gamma-2.4",
            "bt709-d65-pq", "bt2020-d65-pq", "bt709-d65-hlg", "bt2020-d65-hlg",
            "smpte170m-d65-gamma-2.4", "bt470bg-d65-gamma-2.4", "QuantizeVideoRgb",
        })
        {
            Require(ffmpegPe, $"{ProductIdentityPrefix}.{ffmpeg}.StandaloneShaders.{profile}.cso", IsDxbc);
        }

        (string Component, string[] Names)[] fixedShaders =
        [
            ("Integration", ["TimelineBackground"]),
            ("Rendering.DirectX.Runtime", [
                "AnalyticTransform", "FixedGraph", "DrawingScan", "EncodedValidation", "CanonicalRgbCopy",
            ]),
            ("FileWriter.FFmpeg", [
                "ResizeFp16", "ResizeFp32", "StandardSdr", "PackGeneral", "PackNativeY", "PackNativeUv", "TieQuant",
            ]),
        ];
        foreach (var (component, names) in fixedShaders)
        {
            using var pe = new PEReader(File.OpenRead(ProductOutput(component)));
            var resourceNamespace = component == "Rendering.DirectX.Runtime" ? "Rendering.DirectX" : component;
            foreach (var name in names)
            {
                Require(pe, $"{ProductIdentityPrefix}.{resourceNamespace}.Shaders.{name}.cso", IsDxbc);
            }

            // Raw Buffer と P010 の Y・UV 各面を検査し、旧形式別シェーダーの再混入も検出する。
            if (component == "FileWriter.FFmpeg")
            {
                var metadata = pe.GetMetadataReader();
                var prefix = $"{ProductIdentityPrefix}.{component}.Shaders.";
                var resources = metadata.ManifestResources.Select(handle => metadata.GetString(metadata.GetManifestResource(handle).Name));
                if (resources.Count(name => name.StartsWith(prefix, StringComparison.Ordinal)
                    && name.EndsWith(".cso", StringComparison.Ordinal)) != names.Length)
                {
                    throw new InvalidOperationException("Unexpected fixed shader in the FFmpeg Writer.");
                }
            }
        }

        // 作業色の実行時コンパイルでも、共通グラフの生成に使った HLSL を読み出せることを確かめる。
        using var rendering = new PEReader(File.OpenRead(ProductOutput("Rendering.DirectX.Runtime")));
        foreach (var file in new[] { "TransferFunctions.hlsli", "GraphTransfers.hlsli" })
        {
            var source = Path.Combine(ProductDirectory("Rendering.DirectX.Runtime"), "Shaders", "ColorTransform", file);
            Require(rendering, $"{ProductIdentityPrefix}.Rendering.DirectX.Shaders.{file}",
                bytes => bytes.AsSpan().SequenceEqual(File.ReadAllBytes(source)));
        }

        Require(ffmpegPe, $"{ProductIdentityPrefix}.{ffmpeg}.DecodedVideoShaders.resources", IsDecodedVideoShaderTable);
        var ffmpegMetadata = ffmpegPe.GetMetadataReader();
        if (ffmpegMetadata.AssemblyReferences.Select(ffmpegMetadata.GetAssemblyReference)
            .Any(reference => ffmpegMetadata.GetString(reference.Name) == "Vortice.D3DCompiler"))
        {
            throw new InvalidOperationException("The FFmpeg input must use embedded shader bytecode.");
        }

        using var model = new PEReader(File.OpenRead(ProductOutput("ColorModel")));
        const string linearIcc = ProductIdentityPrefix + ".ColorModel.Assets.Icc.ITU-R_BT2020_D65_linear.icc";
        var linearProfile = ReadResource(model, linearIcc);
        Check(linearProfile.Length >= 128 && linearProfile.AsSpan(36, 4).SequenceEqual("acsp"u8));
        Check(ReadResource(preview, linearIcc).AsSpan().SequenceEqual(linearProfile));
        var modelDirectory = ProductDirectory("ColorModel");
        foreach (var folder in new[] { "Presets/v1", "Presets/Ui/v1" })
        {
            var paths = Directory.GetFiles(Path.Combine(modelDirectory, folder), "*.json", SearchOption.AllDirectories);
            Check(paths.Length != 0);
            foreach (var path in paths)
            {
                var relative = Path.GetRelativePath(modelDirectory, path).Replace('\\', '.').Replace('/', '.');
                Require(model, $"{ProductIdentityPrefix}.ColorModel.{relative}", IsJson);
            }
        }

        foreach (var component in new[] { "Integration", "Preview" })
        {
            using var pe = new PEReader(File.OpenRead(ProductOutput(component)));
            Require(pe, "EmbeddedDependencies.0Harmony.dll", bytes =>
            {
                using var harmony = new PEReader(new MemoryStream(bytes));
                var metadata = harmony.GetMetadataReader();
                return metadata.GetString(metadata.GetAssemblyDefinition().Name) == "0Harmony";
            });
        }
    }

    private static bool IsDecodedVideoShaderTable(byte[] bytes)
    {
        using var reader = new ResourceReader(new MemoryStream(bytes));
        var entries = reader.GetEnumerator();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        while (entries.MoveNext())
        {
            if (entries.Key is not string key || !keys.Add(key))
            {
                return false;
            }

            reader.GetResourceData(key, out var type, out var data);
            if (type != "ResourceTypeCode.ByteArray" || data.Length < 8
                || BinaryPrimitives.ReadInt32LittleEndian(data) != data.Length - sizeof(int)
                || !data.AsSpan(sizeof(int)).StartsWith("DXBC"u8))
            {
                return false;
            }
        }

        return keys.SetEquals([
            "decoded-semiplanar", "decoded-packed-yuv", "decoded-packed-rgb", "decoded-planar-yuv", "decoded-planar-rgb",
        ]);
    }

    private static IEnumerable<(string Name, Action Run)> LocalizationCases()
    {
        (string Component, string Resource)[] pairs =
        [
            ("FileSource.FFmpeg", "Localization/FileSourceResources"),
            ("FileSource.WIC", "Localization/FileSourceResources"),
            ("FileWriter.FFmpeg", "Localization/WriterResources"),
            ("Integration", "Localization/IntegrationResources"),
            ("Preview", "ColorManagement/Localization/ColorManagedPreviewResources"),
            ("VideoEffect.ColorSpaceTransform", "Localization/ColorSpaceTransformResources"),
        ];
        foreach (var (component, resource) in pairs)
        {
            yield return ($"{component} neutral and ja-JP RESX agree", () =>
                CheckLocalization(Path.Combine(ProductDirectory(component), resource)));
        }
    }

    private static void CheckLocalization(string path)
    {
        var neutral = ReadLocalization(path + ".resx");
        var japanese = ReadLocalization(path + ".ja-JP.resx");
        if (!neutral.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(japanese.Keys))
        {
            throw new InvalidOperationException(
                $"{path}: missing ja-JP keys [{string.Join(", ", neutral.Keys.Except(japanese.Keys))}], " +
                $"extra ja-JP keys [{string.Join(", ", japanese.Keys.Except(neutral.Keys))}].");
        }

        foreach (var (key, value) in neutral)
        {
            var translated = japanese[key];
            try
            {
                CompositeFormat.Parse(value);
                CompositeFormat.Parse(translated);
            }
            catch (FormatException error)
            {
                throw new InvalidOperationException($"{path}: {key} has an invalid composite format.", error);
            }

            if (!Placeholders(value).SequenceEqual(Placeholders(translated)))
            {
                throw new InvalidOperationException($"{path}: {key} has different format placeholders.");
            }
        }
    }

    // 翻訳文で引数の順番は変えられる。引数番号・書式指定と使用回数は維持する。
    private static IEnumerable<string> Placeholders(string value) =>
        Regex.Matches(value, @"\{\{|\}\}|\{[0-9]+[^{}]*\}")
            .Where(match => match.Value.Length > 2)
            .Select(match => match.Value)
            .Order(StringComparer.Ordinal);

    private static Dictionary<string, string> ReadLocalization(string path)
    {
        var entries = XDocument.Load(path).Root!.Elements("data").ToDictionary(
            entry => (string)entry.Attribute("name")!, entry => (string?)entry.Element("value"), StringComparer.Ordinal);
        foreach (var (key, value) in entries)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new InvalidOperationException($"{path}: {key} is missing a translation.");
            }
        }

        Check(entries.Count > 0);
        return entries.ToDictionary(entry => entry.Key, entry => entry.Value!, StringComparer.Ordinal);
    }
}
