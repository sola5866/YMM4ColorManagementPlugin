using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;
using System.Text.Json;
using System.Security.Cryptography;
using YMM4ColorManagementPlugin.PluginApi;

internal static partial class BuildVerification
{
    internal static int Run(string ymm4Directory)
    {
        var cases = new (string Name, Action Run)[]
        {
            ("Sdk identity and target are independent of old PluginApi", Identity),
            ("Sdk compiled AssemblyRefs exclude all native and product dependencies", Dependencies),
            ("Dependency guard rejects native old API and reverse reference mutations", Negative),
            ("Sdk exported signatures contain only neutral typed values", Signatures),
            ("The public SDK exports the typed surface and excludes development contracts", ExportedSdkSurface),
            ("Sdk numeric plans contain no HLSL program members", Numeric),
            ("Sdk keeps its lifetime registry internal", Registry),
            ("Build verification references only the neutral SDK and framework", ArchitectureClosure),
            ("Image source uses only new product references and no Host/Pipeline reverse dependency", () => FeatureReferences("FileSource.WIC")),
            ("CST body is SDK-free and only the managed adapter references the CST body", CstAdapterReferences),
            ("Built components exclude the retired neutral entry points", RetiredConnections),
            ("FFmpeg body is SDK-free and owns its decoder and embedded File RGB adapter", FfmpegAdapterReferences),
            ("Integrated preview is independent and has one plugin and one compatible settings page", IntegratedPreview),
            ("Integration contains no built-in Preview sources or routes", PreviewBoundary),
            ("Unified Writer has no mandatory CM dependency", WriterReferences),
            ("All source products and solution references match the current topology", ProductTopology),
            ("All product artifacts bind Sdk and contain no old AssemblyRef", ProductArtifacts),
            ("Current product artifacts contain no retired LittleCMS native imports", NoRetiredNativeImports),
            ("All 12 YMM4 entry types have the expected public identity and constructor", EntryTypes),
            ("All five standalone bodies declare their embedded adapter provider", AdapterProviders),
            ("Required shaders, LUTs, ICC, presets and Harmony are embedded and readable", RequiredResources),
            ("YMM4 Harmony patch targets and dynamic entry points exist in the build references", () => Ymm4PatchTargets.Verify(ymm4Directory)),
        }.Concat(LocalizationCases()).ToArray();
        var failures = 0;
        foreach (var (name, run) in cases)
        {
            try
            {
                run();
                Console.WriteLine("PASS " + name);
            }
            catch (Exception error) { failures++; Console.WriteLine("FAIL " + name + ": " + error); }
        }
        Console.WriteLine($"Build verification: {cases.Length - failures}/{cases.Length} passed");
        return failures == 0 ? 0 : 1;
    }
    private static readonly Assembly Sdk = typeof(ColorSpace).Assembly;
    private static readonly Dictionary<string, string[]> Products = new()
    {
        ["PluginApi"] = [],
        ["ColorModel"] = ["PluginApi"],
        ["ColorPipeline"] = ["PluginApi", "ColorModel"],
        ["Rendering.DirectX"] = ["PluginApi", "ColorModel"],
        ["Integration"] = ["PluginApi", "ColorModel", "ColorPipeline", "Rendering.DirectX"],
        ["FileSource.WIC"] = [],
        ["FileSource.FFmpeg"] = [],
        ["VideoEffect.ColorSpaceTransform"] = [],
        ["FileWriter.FFmpeg"] = [],
        ["Preview"] = [],
    };
    private static void RequireProductReferences(string product, IEnumerable<string> references)
    {
        Check(references.Where(n => n.StartsWith("YMM4ColorManagementPlugin.")).Order().SequenceEqual(Products[product].Select(n => "YMM4ColorManagementPlugin." + n).Order()));
    }
    private static bool GeneratedEntriesOnly(IEnumerable<(string Name, bool IsDirectory)> entries)
    {
        var values = entries.ToArray();
        return values.Length != 0 && values.All(e => e.IsDirectory &&
            (e.Name.Equals("bin", StringComparison.OrdinalIgnoreCase) || e.Name.Equals("obj", StringComparison.OrdinalIgnoreCase)));
    }
    private const string ProductIdentityPrefix = "YMM4ColorManagementPlugin";
    private const string SolutionFileName = "YMM4ColorManagementPlugin.slnx";
    private const string ProductSourceDirectory = "YMM4ColorManagementPlugin";

    private static string ProductDirectory(string product)
        => Path.Combine([Root(), "src", ProductSourceDirectory, .. product.Split('.')]);

    private static string ProductProject(string product) =>
        Path.Combine(ProductDirectory(product), $"{ProductIdentityPrefix}.{product}.csproj");

    private static IEnumerable<string> ProductProjects(string directory)
    {
        foreach (var project in Directory.EnumerateFiles(directory, "*.csproj"))
        {
            if (!project.EndsWith(".EmbeddedAdapter.csproj", StringComparison.Ordinal))
            {
                yield return project;
            }
        }

        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            var name = Path.GetFileName(child);
            if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("obj", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var project in ProductProjects(child))
            {
                yield return project;
            }
        }
    }

    private static void ProductTopology()
    {
        // IDE design-time builds may recreate the former directory with only
        // bin/obj after a move. Cache-only directories are not source products.
        Check(GeneratedEntriesOnly([("obj", true)]));
        Check(GeneratedEntriesOnly([("bin", true), ("OBJ", true)]));
        Check(!GeneratedEntriesOnly([]));
        Check(!GeneratedEntriesOnly([("obj", false)]));
        Check(!GeneratedEntriesOnly([("obj", true), ("Old.csproj", false)]));
        Check(!GeneratedEntriesOnly([("bin", true), ("Old.cs", false)]));
        Check(!GeneratedEntriesOnly([("Sources", true)]));
        var root = Root();
        var directories = Directory.GetDirectories(Path.Combine(root, "src"))
            .Where(directory => !GeneratedEntriesOnly(Directory.EnumerateFileSystemEntries(directory)
                .Select(entry => (Path.GetFileName(entry), Directory.Exists(entry)))));
        Check(directories.Select(Path.GetFileName).SequenceEqual([ProductSourceDirectory]));
        Check(ProductProjects(Path.Combine(root, "src", ProductSourceDirectory)).Order(StringComparer.Ordinal)
            .SequenceEqual(Products.Keys.Select(ProductProject).Order(StringComparer.Ordinal)));

        var solutionProjects = XDocument.Load(Path.Combine(root, SolutionFileName))
            .Descendants("Project")
            .Select(project => project.Attribute("Path")!.Value.Replace('\\', '/'))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var (product, deps) in Products)
        {
            var projectPath = ProductProject(product);
            var project = XDocument.Load(projectPath);
            RequireProductReferences(product, project.Descendants("ProjectReference").Where(p => (string?)p.Attribute("ReferenceOutputAssembly") != "false").Select(n => Path.GetFileNameWithoutExtension(n.Attribute("Include")!.Value.Replace('\\', '/'))));
            var relativeProjectPath = Path.GetRelativePath(root, projectPath).Replace('\\', '/');
            Check(solutionProjects.Contains(relativeProjectPath));
            foreach (var forbidden in Products.Keys.Except(deps).Except([product]))
            {
                var failed = false;
                try
                {
                    RequireProductReferences(product, deps.Select(n => "YMM4ColorManagementPlugin." + n).Append("YMM4ColorManagementPlugin." + forbidden));
                }
                catch (InvalidOperationException) { failed = true; }
                Check(failed);
            }
        }
    }
    private static void NoRetiredNativeImports()
    {
        foreach (var product in Products.Keys)
        {
            var tfm = product is "PluginApi" or "ColorModel" or "ColorPipeline" ? "net11.0" : "net11.0-windows10.0.19041.0";
            var path = Path.Combine(ProductDirectory(product), "bin/Release", tfm, "YMM4ColorManagementPlugin." + product + ".dll");
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            var metadata = pe.GetMetadataReader();
            foreach (var handle in metadata.MethodDefinitions)
            {
                var method = metadata.GetMethodDefinition(handle);
                if ((method.Attributes & MethodAttributes.PinvokeImpl) == 0)
                {
                    continue;
                }

                var native = metadata.GetString(metadata.GetModuleReference(method.GetImport().Module).Name);
                Check(!native.Contains("lcms", StringComparison.OrdinalIgnoreCase));
            }
        }
    }
    private static void ProductArtifacts()
    {
        var sdk = Path.Combine(ProductDirectory("PluginApi"), "bin/Release/net11.0/YMM4ColorManagementPlugin.PluginApi.dll");
        var sdkHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(sdk)));
        foreach (var product in Products.Keys)
        {
            var name = "YMM4ColorManagementPlugin." + product;
            var output = ProductOutput(product);
            // C# may omit unused project references from AssemblyRef. The emitted
            // references must still remain within the declared dependency direction.
            using var pe = new PEReader(File.OpenRead(output));
            var metadata = pe.GetMetadataReader();
            RequireCurrentSdkReferences(metadata);
            var refs = metadata.AssemblyReferences.Select(handle => metadata.GetAssemblyReference(handle))
                .Select(reference => metadata.GetString(reference.Name)).Where(n => n.StartsWith("YMM4ColorManagementPlugin.")).ToArray();
            Check(refs.All(n => Products[product].Contains(n["YMM4ColorManagementPlugin.".Length..])) &&
                (product is "PluginApi" or "VideoEffect.ColorSpaceTransform" or "FileSource.FFmpeg" or "FileSource.WIC" or "FileWriter.FFmpeg" or "Preview" || refs.Contains("YMM4ColorManagementPlugin.PluginApi")));
            if (product is "VideoEffect.ColorSpaceTransform" or "FileSource.FFmpeg" or "FileSource.WIC" or "FileWriter.FFmpeg" or "Preview")
            {
                Check(refs.Length == 0);
                continue;
            }
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(output, "artifact-manifest.json")));
            var doc = manifest.RootElement;
            var api = doc.GetProperty("pluginApi");
            Check(doc.GetProperty("schemaVersion").GetInt32() == 3 && !doc.TryGetProperty("sdk", out _) &&
                 api.GetProperty("assemblyName").GetString() == Sdk.GetName().Name &&
                 api.GetProperty("assemblyVersion").GetString() == Sdk.GetName().Version!.ToString() &&
                 api.GetProperty("major").GetInt32() == PluginApiContract.Major &&
                 api.GetProperty("minor").GetInt32() == PluginApiContract.Minor &&
                 api.GetProperty("sha256").GetString() == sdkHash &&
                 doc.GetProperty("component").GetProperty("assemblyVersion").GetString() == AssemblyName.GetAssemblyName(output).Version!.ToString() &&
                doc.GetProperty("component").GetProperty("sha256").GetString() == Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(output))));
            foreach (var old in new[] { "Core", "Sdk", "Colorimetry", "ColorDefinitions", "DirectXInterop", "Effects", "ColorTransforms.Analytic", "WindowsPreview" })
            {
                var failed = false;
                try
                {
                    RequireProductReferences(product, Products[product].Select(n => "YMM4ColorManagementPlugin." + n).Append("YMM4ColorManagementPlugin." + old));
                }
                catch (InvalidOperationException) { failed = true; }
                Check(failed);
            }
        }
    }
    private static void Check(bool condition, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Architecture contract failed: {expression}");
        }
    }
    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, SolutionFileName)))
        {
            directory = directory.Parent;
        }
        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root missing.");
    }
    private static readonly HashSet<string> NeutralFrameworks = new(StringComparer.Ordinal)
    {
        "System", "netstandard", "mscorlib", "System.Private.CoreLib", "System.Runtime", "System.Runtime.Extensions",
        "System.Collections", "System.Collections.Concurrent", "System.Collections.Immutable", "System.ObjectModel",
        "System.Linq", "System.Memory", "System.Numerics.Vectors", "System.Threading", "System.Threading.Tasks",
        "System.Threading.Tasks.Parallel", "System.Security.Cryptography", "System.Globalization", "System.Console",
        "System.Text.Json", "System.Text.Encoding", "System.Text.Encoding.Extensions", "System.Text.RegularExpressions",
        "System.Reflection.Metadata", "System.Reflection.Primitives", "System.Xml.XDocument", "System.IO", "System.IO.FileSystem",
        "System.Diagnostics.Debug", "System.Diagnostics.Tools", "System.Diagnostics.TraceSource", "System.Runtime.InteropServices", "System.Runtime.Loader",
    };
    private static bool Framework(string name) => NeutralFrameworks.Contains(name);
    private static void RequireNeutral(IEnumerable<string> references, bool allowSdk = false)
    {
        foreach (var name in references)
        {
            Check(Framework(name) || allowSdk && name == "YMM4ColorManagementPlugin.PluginApi");
        }
    }
    private static string[] References(string path)
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        return metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name)).ToArray();
    }
    private static void Identity()
    {
        Check(Sdk.GetName().Name == "YMM4ColorManagementPlugin.PluginApi" && Sdk.GetName().Version == new Version(1, 0, 0, 0));
        var project = XDocument.Load(ProductProject("PluginApi"));
        Check(project.Descendants("TargetFramework").Single().Value == "net11.0" && !project.Descendants("ProjectReference").Any() && !project.Descendants("PackageReference").Any());
    }
    private static void Dependencies() => RequireNeutral(References(Sdk.Location));
    private static void Negative()
    {
        foreach (var forbidden in new[]{"Vortice.Direct2D1","YukkuriMovieMaker.Plugin","PresentationFramework","HarmonyLib","FFmpeg.AutoGen",
            "YMM4ColorManagementPlugin.Sdk","YMM4ColorManagementPlugin.ColorModel","YMM4ColorManagementPlugin.ColorPipeline","YMM4ColorManagementPlugin.Rendering.DirectX","YMM4ColorManagementPlugin.Integration",
            "System.Windows.Forms","System.Windows.Extensions","System.Drawing.Common"})
        {
            var rejected = false;
            try
            {
                RequireNeutral(References(Sdk.Location).Append(forbidden));
            }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected);
        }
        foreach (var native in new[] { typeof(object), typeof(IntPtr), typeof(UIntPtr), typeof(int).MakePointerType(), typeof(void).MakePointerType(), typeof(IntPtr).MakeByRefType() })
        {
            var rejected = false;
            try
            {
                Neutral(native);
            }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected);
        }
        foreach (var member in new[] { "HlslSource", "FunctionPrefix", "TableTextureName" })
        {
            var rejected = false;
            try
            {
                RequireNoShaderMembers(Sdk.GetType("YMM4ColorManagementPlugin.PluginApi.Color.TransferPlan", throwOnError: true)!.GetMembers().Select(value => value.Name).Append(member));
            }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected);
        }
    }
    private static void Neutral(Type type)
    {
        Check(type != typeof(object) && type != typeof(IntPtr) && type != typeof(UIntPtr) && !type.IsPointer && !type.IsFunctionPointer &&
            type.Namespace?.StartsWith("System.Runtime.InteropServices", StringComparison.Ordinal) != true);
        Check(type.Assembly == Sdk || Framework(type.Assembly.GetName().Name!));
        if (type.HasElementType)
        {
            Neutral(type.GetElementType()!);
        }

        foreach (var argument in type.GetGenericArguments())
        {
            Neutral(argument);
        }
    }
    private static void Signatures()
    {
        foreach (var type in Sdk.GetExportedTypes())
        {
            foreach (var member in type.GetMembers(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                var signatures = member switch
                {
                    MethodInfo method when method.Name != "Equals" => method.GetParameters().Select(value => value.ParameterType).Append(method.ReturnType),
                    ConstructorInfo constructor => constructor.GetParameters().Select(value => value.ParameterType),
                    PropertyInfo property => new[] { property.PropertyType },
                    FieldInfo field => new[] { field.FieldType },
                    _ => Array.Empty<Type>()
                };
                foreach (var signature in signatures)
                {
                    Neutral(signature);
                }
            }
        }
    }
    private static void ExportedSdkSurface()
    {
        CheckExports("PluginApi",
            "AlphaMode", "BitmapBackground", "BitmapConversionPlan", "Chromaticity",
            "ColorConversionConditions", "ColorConversionPlan", "ColorMapping", "ColorOrigin",
            "ColorResult`1", "ColorSpace", "ColorStatus", "ColorUpdateId", "ColorWriterSessionInfo",
            "DrawPrecision", "FrameBounds", "FrameColor", "FrameColorConversionPlan", "GamutMapping", "GamutMappingKind",
            "IccRgbFrameColor", "IccRgbProfile", "ImageTransport",
            "LuminanceDefinition", "PixelFormat", "PixelImageDescription", "PluginApiContract",
            "ProjectOutputIntent", "RgbFrameColor", "RgbGamut", "RgbPrimaries", "SceneDrawingColor", "SourcePrecision",
            "SourceReadRequest", "TimelineRgbSpace", "ToneMapping", "ToneMappingKind",
            "TransferFunction", "TransferFunctionKind", "TransferSample", "WhitePoint");
        CheckExports("Rendering.DirectX",
            "ColorBitmapView", "ColorDrawScope", "ColorEffectUpdate", "ColorFeature", "ColorManagedBitmap",
            "ColorManagedFrame", "ColorManagement", "FrameLease", "GeneratedColorOutput",
            "IColorBrushSource", "IColorFrameReader", "IColorGeneratedSource", "IColorGraphicsSession",
            "IColorManagedVideoEffectProcessor", "IColorManagementHost", "IColorTransforms",
            "IColorTransitionSource", "IColorVideoFileWriter", "IFrameColorGraphicsSession", "IFrameColorTransforms",
            "IIccRgbVideoEffectProcessor", "ITimelineColorReader", "PixelImage");
        CheckExports("ColorModel");
        CheckExports("ColorPipeline");
    }

    private static string ProductOutput(string component)
    {
        var framework = component is "PluginApi" or "ColorModel" or "ColorPipeline"
            ? "net11.0" : "net11.0-windows10.0.19041.0";
        return Path.Combine(ProductDirectory(component), "bin/Release", framework, $"YMM4ColorManagementPlugin.{component}.dll");
    }

    private static void CheckExports(string component, params string[] expected)
    {
        var path = ProductOutput(component);
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        var types = metadata.TypeDefinitions.Select(handle => metadata.GetTypeDefinition(handle))
            .Where(type => (type.Attributes & TypeAttributes.VisibilityMask) == TypeAttributes.Public)
            .Select(type => metadata.GetString(type.Name)).ToArray();
        var added = types.Except(expected, StringComparer.Ordinal).ToArray();
        var missing = expected.Except(types, StringComparer.Ordinal).ToArray();
        if (added.Length != 0 || missing.Length != 0 || types.Length != expected.Length)
        {
            throw new InvalidOperationException(
                $"{component} unexpected public types [{string.Join(", ", added)}], missing [{string.Join(", ", missing)}].");
        }
    }

    private static void Numeric()
    {
        foreach (var type in Sdk.GetExportedTypes())
        {
            RequireNoShaderMembers(type.GetMembers().Select(member => member.Name));
        }
    }
    private static void RequireNoShaderMembers(IEnumerable<string> members) => Check(!members.Any(name => name is "HlslSource" or "FunctionPrefix" or "TableTextureName"));
    private static void Registry()
    {
        var registry = Sdk.GetType("YMM4ColorManagementPlugin.PluginApi.Registration.ParticipantRegistry", throwOnError: true)!;
        Check(Sdk.GetTypes().Count(type => type.Name == registry.Name) == 1);
        Check(!Sdk.GetExportedTypes().Contains(registry));
        Check(!Sdk.GetExportedTypes().Contains(Sdk.GetType("YMM4ColorManagementPlugin.PluginApi.Registration.IRegistration", throwOnError: true)!));
        Check(!Sdk.GetExportedTypes().Contains(Sdk.GetType("YMM4ColorManagementPlugin.PluginApi.Registration.ParticipantSnapshot", throwOnError: true)!));
        Check(registry.GetConstructors().Length == 0);
        Check(registry.GetProperty("Process")!.PropertyType == registry);
    }
    private static void FeatureReferences(string component)
    {
        var path = ProductProject(component);
        var project = XDocument.Load(path);
        Check(!project.Descendants("ProjectReference").Any(reference => (string?)reference.Attribute("ReferenceOutputAssembly") != "false"));
        Check(project.Descendants("UseColorManagementPluginApi").Single().Value == "false"
            && project.Descendants("GeneratePluginArtifactManifest").Single().Value == "false");
        if (component is "FileSource.FFmpeg" or "VideoEffect.ColorSpaceTransform")
        {
            var buildOnly = project.Descendants("ProjectReference").Single().Attribute("Include")!.Value;
            var generator = Path.GetFullPath(Path.Combine(ProductDirectory(component), buildOnly));
            Check(generator == Path.Combine(Root(), "tools", "build", "shaders", "SourceShaderGenerator", "SourceShaderGenerator.csproj"));
        }
    }
    private static void CstAdapterReferences()
    {
        FeatureReferences("VideoEffect.ColorSpaceTransform");
        var component = ProductDirectory("VideoEffect.ColorSpaceTransform");
        Check(Path.GetFileName(Directory.EnumerateFiles(component, "*.cs").Single()) == "ColorSpaceTransformVideoEffect.cs");
        Check(File.Exists(Path.Combine(component, "Settings", "Serialization", "CstSettingChoices.cs")));
        using var product = new PEReader(File.OpenRead(Path.Combine(component,
            "bin/Release/net11.0-windows10.0.19041.0", ProductIdentityPrefix + ".VideoEffect.ColorSpaceTransform.dll")));
        var saved = product.GetMetadataReader();
        var savedTypes = saved.TypeDefinitions.Select(saved.GetTypeDefinition)
            .Where(type => saved.GetString(type.Namespace) == ProductIdentityPrefix + ".VideoEffect.ColorSpaceTransform.Settings.Serialization"
                && (type.Attributes & System.Reflection.TypeAttributes.VisibilityMask) == System.Reflection.TypeAttributes.Public)
            .Where(type => type.BaseType.Kind == HandleKind.TypeReference &&
                saved.GetString(saved.GetTypeReference((TypeReferenceHandle)type.BaseType).Namespace) == "System" &&
                saved.GetString(saved.GetTypeReference((TypeReferenceHandle)type.BaseType).Name) == "Enum")
            .Select(type => saved.GetString(type.Name)).ToHashSet(StringComparer.Ordinal);
        Check(new[] { "CstInputPeakSource", "CstOutputPeakSource", "CstHlgGammaMode", "CstWhiteLuminanceMode", "CstOutputTarget" }
            .All(savedTypes.Contains));
        var core = ProductDirectory("Integration");
        var output = Path.Combine(core, "bin/Release/net11.0-windows10.0.19041.0", ProductIdentityPrefix + ".Integration.dll");
        Check(!References(output).Any(reference => reference.StartsWith(ProductIdentityPrefix + ".VideoEffect.ColorSpaceTransform", StringComparison.Ordinal)));
        using var implementation = ReadEmbeddedAdapter("VideoEffect.ColorSpaceTransform", "YMM4ColorManagementPlugin.Cst.EmbeddedAdapter.dll");
        var metadata = implementation.GetMetadataReader();
        var name = metadata.GetString(metadata.GetAssemblyDefinition().Name);
        Check(name == ProductIdentityPrefix + ".VideoEffect.ColorSpaceTransform.EmbeddedAdapter");
        Check(metadata.TypeDefinitions.Count(handle =>
            metadata.GetString(metadata.GetTypeDefinition(handle).Name) == "ColorSpaceTransformFeature") == 1);
        AssertEmbeddedReferences(metadata, "VideoEffect.ColorSpaceTransform");
    }

    private static void FfmpegAdapterReferences()
    {
        FeatureReferences("FileSource.FFmpeg");
        using var implementation = ReadEmbeddedAdapter("FileSource.FFmpeg", "YMM4ColorManagementPlugin.FFmpeg.EmbeddedAdapter.dll");
        var metadata = implementation.GetMetadataReader();
        Check(metadata.GetString(metadata.GetAssemblyDefinition().Name) == ProductIdentityPrefix + ".FileSource.FFmpeg.EmbeddedAdapter");
        Check(metadata.TypeDefinitions.Count(handle =>
            metadata.GetString(metadata.GetTypeDefinition(handle).Name) == "FFmpegFileRgbAdapter") == 1);
        Check(metadata.TypeDefinitions.Count(handle =>
            metadata.GetString(metadata.GetTypeDefinition(handle).Name) == "FfmpegVideoSourceAdapter") == 1);
        AssertEmbeddedReferences(metadata, "FileSource.FFmpeg");
    }

    private static PEReader ReadEmbeddedAdapter(string component, string resourceName)
    {
        var path = Path.Combine(ProductDirectory(component), "bin/Release/net11.0-windows10.0.19041.0",
            ProductIdentityPrefix + "." + component + ".dll");
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        var payload = metadata.ManifestResources.Select(handle => metadata.GetManifestResource(handle))
            .Single(resource => metadata.GetString(resource.Name) == resourceName);
        Check(payload.Implementation.IsNil);
        var resources = pe.PEHeaders.CorHeader!.ResourcesDirectory.RelativeVirtualAddress;
        var reader = pe.GetSectionData(checked(resources + (int)payload.Offset)).GetReader();
        return new PEReader(new MemoryStream(reader.ReadBytes(reader.ReadInt32())));
    }

    private static void AssertEmbeddedReferences(MetadataReader metadata, string component)
    {
        RequireCurrentSdkReferences(metadata);
        var dependencies = metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name))
            .Where(name => name.StartsWith(ProductIdentityPrefix + ".", StringComparison.Ordinal)).Order().ToArray();
        Check(dependencies.SequenceEqual(new[] { "PluginApi", "ColorModel", "Rendering.DirectX", component }
            .Select(name => ProductIdentityPrefix + "." + name).Order()));
    }

    private static void RequireCurrentSdkReferences(MetadataReader metadata)
    {
        foreach (var handle in metadata.AssemblyReferences)
        {
            var reference = metadata.GetAssemblyReference(handle);
            var name = metadata.GetString(reference.Name);
            Check(!name.StartsWith("YMM4ColorManagement.", StringComparison.Ordinal));
            if (name is "YMM4ColorManagementPlugin.PluginApi" or "YMM4ColorManagementPlugin.Rendering.DirectX")
            {
                Check(reference.Version == Sdk.GetName().Version);
            }
        }
    }

    private static void RequireFeatureReferences(string component, IEnumerable<string> references)
    {
        foreach (var value in references)
        {
            Check(Products[component].Any(name => value == "YMM4ColorManagementPlugin." + name));
        }
    }
    private static void RetiredConnections()
    {
        string[] retired =
        [
            "GetVideoInputAvailability", "GetImageInputAvailability", "AttachVideoInput", "AttachImageInput",
            "GetWriterAvailability", "AttachLegacyStandardDisplay", "ResolveColorManagementFeature", "sdk-7",
            "CstConnection", "CstContract", "ymm4-cst-neutral-v1", "GetCstAvailability", "AttachCst",
            "UsesStandardVideoEffectFactory", "ConnectLegacyEffect", "ManagedEffectCreation",
            "ConsumeFactory", "HasConnectedFactory", "CstManagedBody", "CaptureLegacySettings",
            "CaptureLegacyExecution", "GetCstSettingsSnapshot", "GetCstExecutionSnapshot",
            "GetCstInput", "SetCstManagedOutput", "ClearCstManagedOutput", "SetCstManagedRoute",
        ];
        foreach (var component in new[] { "Integration", "VideoEffect.ColorSpaceTransform" })
        {
            var path = Path.Combine(ProductDirectory(component), "bin/Release/net11.0-windows10.0.19041.0",
                ProductIdentityPrefix + "." + component + ".dll");
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            var metadata = pe.GetMetadata().GetContent().AsSpan();
            foreach (var name in retired)
            {
                if (metadata.IndexOf(System.Text.Encoding.UTF8.GetBytes(name)) >= 0
                    || metadata.IndexOf(System.Text.Encoding.Unicode.GetBytes(name)) >= 0)
                {
                    throw new InvalidOperationException($"Retired entry {name} remains in {component}.");
                }
            }
        }
    }
    private static void PreviewBoundary()
    {
        var project = XDocument.Load(ProductProject("Integration"));
        Check(!project.Descendants("Compile").Any(item => (string?)item.Attribute("Include") is { } path
            && path.Replace('\\', '/').StartsWith("../Preview/", StringComparison.OrdinalIgnoreCase)));
        var output = Path.Combine(ProductDirectory("Integration"), "bin/Release/net11.0-windows10.0.19041.0",
            ProductIdentityPrefix + ".Integration.dll");
        using var pe = new PEReader(File.OpenRead(output));
        var metadata = pe.GetMetadata().GetContent().AsSpan();
        foreach (var name in new[] { "ManagedPreviewFeatureTypes", "PreviewTransformEndpoints", "preview-common",
            "monitor-icc-sdr", "sdr-acm-scrgb", "hdr-scrgb", "linear-bt2020-relative-white", "sc-rgb-80-nit",
            "preview-display", "NativeSharedDrawBridge", "HostSharedDrawConnection", "IColorManagedPreviewDrawHost",
            "INativePreviewTargetHost", "PreviewOwnerCoordinator", "PreviewSettingsBinding", "CanUseNativePreview" })
        {
            if (metadata.IndexOf(System.Text.Encoding.UTF8.GetBytes(name)) >= 0
                || metadata.IndexOf(System.Text.Encoding.Unicode.GetBytes(name)) >= 0)
            {
                throw new InvalidOperationException($"Built-in Preview route or type {name} remains in Integration.");
            }
        }
    }

    private static void IntegratedPreview()
    {
        FeatureReferences("Preview");
        CheckEmbeddedComponent("Preview", "Preview", "PreviewDisplayAdapter");
        using var payload = ReadEmbeddedAdapter("Preview", $"{ProductIdentityPrefix}.Preview.EmbeddedAdapter.dll");
        var adapter = payload.GetMetadataReader();
        Check(!adapter.MemberReferences.Select(adapter.GetMemberReference).Any(member =>
            member.Parent.Kind == HandleKind.TypeReference &&
            adapter.GetString(adapter.GetTypeReference((TypeReferenceHandle)member.Parent).Name) == "UpdatedTimelineDrawFrame" &&
            adapter.GetString(member.Name) is "get_Presenter" or "get_Identity"));
        var output = Path.Combine(ProductDirectory("Preview"), "bin/Release/net11.0-windows10.0.19041.0",
            "YMM4ColorManagementPlugin.Preview.dll");
        using var stream = File.OpenRead(output);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        var definitions = metadata.TypeDefinitions.Select(metadata.GetTypeDefinition).ToArray();
        string Name(TypeDefinition type) => metadata.GetString(type.Name);
        var plugin = definitions.Single(type => Name(type) == "ColorManagementPreviewPlugin");
        RequirePublic(plugin);
        Check(metadata.GetString(plugin.Namespace) == "YMM4ColorManagementPlugin.Preview");
        var page = definitions.Single(type => Name(type) == "PreviewSettings");
        RequirePublic(page);
        Check(metadata.GetString(page.Namespace) == "YMM4ColorManagementPlugin.Preview.ColorManagement");
        Check(!definitions.Any(type => Name(type) is "StandardPreviewPlugin" or "ColorManagedPreviewPlugin" or "WindowsPreviewOwner"));

        static void RequirePublic(TypeDefinition definition) =>
            Check((definition.Attributes & TypeAttributes.VisibilityMask) == TypeAttributes.Public);
    }

    private static void WriterReferences()
    {
        FeatureReferences("FileWriter.FFmpeg");
        CheckEmbeddedComponent("FileWriter.FFmpeg", "Writer", "FFmpegVideoFileWriterAdapter");
        CheckEmbeddedComponent("FileSource.WIC", "Wic", "WicOriginalImageSourceAdapter");
    }

    private static void CheckEmbeddedComponent(string component, string resource, string adapter)
    {
        using var payload = ReadEmbeddedAdapter(component, $"{ProductIdentityPrefix}.{resource}.EmbeddedAdapter.dll");
        var metadata = payload.GetMetadataReader();
        Check(metadata.GetString(metadata.GetAssemblyDefinition().Name) == $"{ProductIdentityPrefix}.{component}.EmbeddedAdapter");
        Check(metadata.TypeDefinitions.Count(handle => metadata.GetString(metadata.GetTypeDefinition(handle).Name) == adapter) == 1);
        var references = metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name)).ToArray();
        Check(references.Contains(ProductIdentityPrefix + ".PluginApi") && references.Contains(ProductIdentityPrefix + ".Rendering.DirectX"));
        Check(!references.Contains(ProductIdentityPrefix + ".Integration") && !references.Contains(ProductIdentityPrefix + ".ColorPipeline"));
    }
    private static void ArchitectureClosure() => RequireNeutral(References(typeof(BuildVerification).Assembly.Location), true);
}
