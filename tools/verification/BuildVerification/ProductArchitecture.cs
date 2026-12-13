using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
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
            ("The public SDK exports the final graph and surface contracts", () => VerifySdkSurface()),
            ("Product assemblies exclude retired SDK and rendering paths", VerifyCutoverReferences),
            ("Sdk numeric plans contain no HLSL program members", Numeric),
            ("Sdk keeps its lifetime registry internal", Registry),
            ("Build verification references only the neutral SDK and framework", ArchitectureClosure),
            ("WIC participates through the two public SDKs without an embedded adapter", WicReferences),
            ("CST participates through the two public SDKs without an embedded adapter", CstReferences),
            ("All components exclude feature RPC and the retired neutral entry points", RetiredConnections),
            ("FFmpeg video input participates through the two public SDKs without an embedded adapter", FfmpegReferences),
            ("Preview consumes the two public SDKs and retains its plugin and settings page", IntegratedPreview),
            ("Integration contains no built-in Preview sources or routes", PreviewBoundary),
            ("Writer participates through the two public SDKs without an embedded adapter", WriterReferences),
            ("All source products and solution references match the current topology", ProductTopology),
            ("All product artifacts match their dependency and manifest contracts", ProductArtifacts),
            ("Participants use only public SDK types and members", PublicSdkReferences),
            ("Current product artifacts contain no retired LittleCMS native imports", NoRetiredNativeImports),
            ("All 12 YMM4 entry types have the expected public identity and constructor", EntryTypes),
            ("Product assemblies have no embedded adapters or providers", NoEmbeddedAdapters),
            ("Required shaders, LUTs, ICC, presets and Harmony are embedded and readable", RequiredResources),
            ("Shader inventory records embedded DXBC profiles, sizes and hashes", WriteShaderInventory),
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
        ["Rendering.DirectX"] = ["PluginApi"],
        ["Rendering.DirectX.Runtime"] = ["PluginApi", "ColorModel", "Rendering.DirectX"],
        ["Integration"] = ["PluginApi", "ColorModel", "ColorPipeline", "Rendering.DirectX", "Rendering.DirectX.Runtime"],
        ["FileSource.WIC"] = ["PluginApi", "Rendering.DirectX"],
        ["FileSource.FFmpeg"] = ["PluginApi", "Rendering.DirectX"],
        ["VideoEffect.ColorSpaceTransform"] = ["PluginApi", "Rendering.DirectX"],
        ["FileWriter.FFmpeg"] = ["PluginApi", "Rendering.DirectX"],
        ["Preview"] = ["PluginApi", "Rendering.DirectX"],
    };
    private static readonly string[] Participants =
        ["FileSource.FFmpeg", "FileSource.WIC", "VideoEffect.ColorSpaceTransform", "FileWriter.FFmpeg", "Preview"];

    private static void RequireProductReferences(string product, IEnumerable<string> references)
    {
        var actual = references.Where(n => n.StartsWith(ProductIdentityPrefix + ".", StringComparison.OrdinalIgnoreCase)).ToArray();
        var allowed = Products[product].Select(n => ProductIdentityPrefix + "." + n).ToArray();
        // 参加側で未使用の SDK 参照はコンパイラーが省く。プロジェクトと配布物では両方を必須とする。
        if (Participants.Contains(product))
        {
            Check(actual.Length > 0 && actual.All(name => allowed.Contains(name, StringComparer.Ordinal)));
            return;
        }

        RequireSameNames(product, actual, allowed);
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
        => Path.Combine(Root(), "src", ProductSourceDirectory,
            product == "Rendering.DirectX.Runtime" ? Path.Combine("Rendering", "DirectX.Runtime") : product.Replace('.', Path.DirectorySeparatorChar));

    private static string ProductProject(string product) =>
        Path.Combine(ProductDirectory(product), $"{ProductIdentityPrefix}.{product}.csproj");

    private static IEnumerable<string> ProductProjects(string directory)
    {
        foreach (var project in Directory.EnumerateFiles(directory, "*.csproj"))
        {
            yield return project;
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

        var retiredBuild = Path.Combine(root, "tools", "build", "embedded-adapters");
        Check(!Directory.Exists(retiredBuild) || !Directory.EnumerateFiles(retiredBuild, "*", SearchOption.AllDirectories).Any());
        var solutionProjects = XDocument.Load(Path.Combine(root, SolutionFileName))
            .Descendants("Project")
            .Select(project => project.Attribute("Path")!.Value.Replace('\\', '/'))
            .Where(path => path.StartsWith("src/", StringComparison.OrdinalIgnoreCase));
        RequireSameNames(SolutionFileName, [.. solutionProjects],
            [.. Products.Keys.Select(name => Path.GetRelativePath(root, ProductProject(name)).Replace('\\', '/'))]);
        foreach (var (product, deps) in Products)
        {
            var projectPath = ProductProject(product);
            var project = XDocument.Load(projectPath);
            Check(!project.Descendants().Any(element => element.Name.LocalName.StartsWith("EmbeddedAdapter", StringComparison.Ordinal)));
            Check(!project.Descendants("Import").Any(import =>
                (string?)import.Attribute("Project") is { } path && path.EndsWith("EmbeddedAdapter.targets", StringComparison.OrdinalIgnoreCase)));
            var references = project.Descendants("ProjectReference")
                .Where(p => (string?)p.Attribute("ReferenceOutputAssembly") != "false")
                .Select(p => Path.GetFullPath(p.Attribute("Include")!.Value, ProductDirectory(product)));
            RequireSameNames(product, [.. references], [.. deps.Select(ProductProject)]);
            if (product is "FileSource.FFmpeg" or "VideoEffect.ColorSpaceTransform" or "Preview" or "Integration")
            {
                CheckShaderGenerator(product, project);
            }
            else
            {
                Check(!project.Descendants("ProjectReference").Any(p => (string?)p.Attribute("ReferenceOutputAssembly") == "false"));
            }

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
            using var stream = File.OpenRead(ProductOutput(product));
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
        var sdkHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(ProductOutput("PluginApi"))));
        var directXHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(ProductOutput("Rendering.DirectX"))));
        foreach (var product in Products.Keys)
        {
            var name = "YMM4ColorManagementPlugin." + product;
            var output = ProductOutput(product);
            using var pe = new PEReader(File.OpenRead(output));
            var metadata = pe.GetMetadataReader();
            Check(metadata.GetString(metadata.GetAssemblyDefinition().Name) == name);
            RequireCurrentSdkReferences(metadata);
            Ymm4PatchTargets.VerifyOwners(product, metadata);
            CheckNoParticipantInternals(metadata);
            RequireProductReferences(product, metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name)));
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(output, "artifact-manifest.json")));
            var doc = manifest.RootElement;
            var api = doc.GetProperty("pluginApi");
            Check(doc.GetProperty("schemaVersion").GetInt32() == 4 && !doc.TryGetProperty("sdk", out _) &&
                 api.GetProperty("assemblyName").GetString() == Sdk.GetName().Name &&
                 api.GetProperty("assemblyVersion").GetString() == Sdk.GetName().Version!.ToString() &&
                 api.GetProperty("major").GetInt32() == PluginApiContract.Major &&
                 api.GetProperty("minor").GetInt32() == PluginApiContract.Minor &&
                 api.GetProperty("sha256").GetString() == sdkHash &&
                 doc.GetProperty("component").GetProperty("assemblyName").GetString() == name &&
                 doc.GetProperty("component").GetProperty("assemblyVersion").GetString() == AssemblyName.GetAssemblyName(output).Version!.ToString() &&
                doc.GetProperty("component").GetProperty("sha256").GetString() == Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(output))));
            var hasDirectX = doc.TryGetProperty("renderingDirectX", out var directX);
            Check(hasDirectX == (name == DirectXSdk || Products[product].Contains("Rendering.DirectX")));
            if (hasDirectX)
            {
                Check(directX.GetProperty("assemblyName").GetString() == DirectXSdk &&
                    directX.GetProperty("assemblyVersion").GetString() == Sdk.GetName().Version!.ToString() &&
                    directX.GetProperty("sha256").GetString() == directXHash);
            }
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
    private static string ProductOutput(string component)
    {
        var framework = component is "PluginApi" or "ColorModel" or "ColorPipeline"
            ? "net11.0" : "net11.0-windows10.0.19041.0";
        return Path.Combine(ProductDirectory(component), "bin/Release", framework, $"YMM4ColorManagementPlugin.{component}.dll");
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
    private static void CheckShaderGenerator(string component, XDocument project)
    {
        var buildOnly = project.Descendants("ProjectReference")
            .Single(reference => (string?)reference.Attribute("ReferenceOutputAssembly") == "false");
        var generator = Path.GetFullPath(Path.Combine(ProductDirectory(component), buildOnly.Attribute("Include")!.Value));
        Check(generator == Path.Combine(Root(), "tools", "build", "shaders", "SourceShaderGenerator", "SourceShaderGenerator.csproj"));
    }

    private static void CstReferences()
    {
        const string cst = "VideoEffect.ColorSpaceTransform";
        CheckPublicParticipant(cst, "IColorVideoEffectProcessor");
        var component = ProductDirectory(cst);
        Check(Path.GetFileName(Directory.EnumerateFiles(component, "*.cs").Single()) == "ColorSpaceTransformVideoEffect.cs");
        Check(File.Exists(Path.Combine(component, "Settings", "Serialization", "CstSettingChoices.cs")));
        using var product = new PEReader(File.OpenRead(ProductOutput(cst)));
        var saved = product.GetMetadataReader();
        var savedTypes = saved.TypeDefinitions.Select(saved.GetTypeDefinition)
            .Where(type => saved.GetString(type.Namespace) == ProductIdentityPrefix + ".VideoEffect.ColorSpaceTransform.Settings.Serialization"
                && (type.Attributes & System.Reflection.TypeAttributes.VisibilityMask) == System.Reflection.TypeAttributes.Public)
            .Where(type => type.BaseType.Kind == HandleKind.TypeReference &&
                saved.GetString(saved.GetTypeReference((TypeReferenceHandle)type.BaseType).Namespace) == "System" &&
                saved.GetString(saved.GetTypeReference((TypeReferenceHandle)type.BaseType).Name) == "Enum")
            .ToDictionary(type => saved.GetString(type.Name), StringComparer.Ordinal);
        CheckSavedValues("CstInputPeakSource", "Metadata=0", "Manual=1");
        CheckSavedValues("CstOutputPeakSource", "Project=0", "Manual=1");
        CheckSavedValues("CstHlgGammaMode", "Manual=0", "Automatic=1");
        CheckSavedValues("CstWhiteLuminanceMode", "Manual=0", "Automatic=1");
        CheckSavedValues("CstOutputTarget", "Timeline=1", "Explicit=2");
        Check(!References(ProductOutput("Integration")).Any(reference =>
            reference.StartsWith(ProductIdentityPrefix + "." + cst, StringComparison.Ordinal)));
        Check(saved.TypeReferences.Select(saved.GetTypeReference).Any(type =>
            saved.GetString(type.Namespace) == DirectXSdk && saved.GetString(type.Name) == "IColorTransformNode"));

        void CheckSavedValues(string type, params string[] expected)
        {
            var actual = new List<string>();
            foreach (var field in savedTypes[type].GetFields().Select(saved.GetFieldDefinition))
            {
                if ((field.Attributes & FieldAttributes.Literal) != 0)
                {
                    var constant = saved.GetConstant(field.GetDefaultValue());
                    Check(constant.TypeCode == ConstantTypeCode.Int32);
                    actual.Add($"{saved.GetString(field.Name)}={saved.GetBlobReader(constant.Value).ReadInt32()}");
                }
            }
            RequireSameNames(type, [.. actual], expected);
        }
    }

    private static void FfmpegReferences()
        => CheckPublicParticipant("FileSource.FFmpeg", "IVideoColorInputPlugin", "FFmpegVideoFileSourcePlugin");

    private static void WicReferences()
        => CheckPublicParticipant("FileSource.WIC", "IStandardWicOriginalImageSource", "WICImageFileSourcePlugin");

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
        foreach (var component in Products.Keys)
        {
            using var stream = File.OpenRead(ProductOutput(component));
            using var pe = new PEReader(stream);
            var reader = pe.GetMetadataReader();
            for (var handle = reader.GetNextHandle(default(UserStringHandle)); !handle.IsNil; handle = reader.GetNextHandle(handle))
            {
                var feature = reader.GetUserString(handle);
                if (component is "Integration" or "ColorModel" or "ColorPipeline" or "Rendering.DirectX.Runtime"
                    && Participants.Any(name => feature == $"{ProductIdentityPrefix}.{name}"
                        || feature.StartsWith($"{ProductIdentityPrefix}.{name}.", StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException($"Bundled participant lookup in {component}: {feature}.");
                }

                // Writer の失敗段階の名前にも color-transform を使う。解決メソッド自体は全 DLL で禁止する。
                if (feature is "video-input" or "file-rgb-read" or "image-input" or "input-to-canonical" or "video-effect"
                    or "timeline-rgb-read" or "writer-output" or "export-output"
                    || feature == "color-transform" && component != "FileWriter.FFmpeg")
                {
                    throw new InvalidOperationException($"Retired feature {feature} remains in {component}.");
                }
            }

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
        using var pe = new PEReader(File.OpenRead(ProductOutput("Integration")));
        var metadata = pe.GetMetadata().GetContent().AsSpan();
        foreach (var name in new[] { "ManagedPreviewFeatureTypes", "PreviewTransformEndpoints", "preview-common",
            "monitor-icc-sdr", "sdr-acm-scrgb", "hdr-scrgb", "linear-bt2020-relative-white", "sc-rgb-80-nit",
            "preview-display", "NativeSharedDrawBridge", "HostSharedDrawConnection", "IColorManagedPreviewDrawHost",
            "INativePreviewTargetHost", "PreviewOwnerCoordinator", "PreviewSettingsBinding", "CanUseNativePreview",
            "NativePreviewUpdateBoundary", "IPreviewTimelineState", "displayActive" })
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
        using var pe = new PEReader(File.OpenRead(ProductOutput("Preview")));
        var metadata = pe.GetMetadataReader();
        var contracts = metadata.TypeReferences.Select(metadata.GetTypeReference)
            .Where(type => metadata.GetString(type.Namespace) == DirectXSdk)
            .Select(type => metadata.GetString(type.Name)).ToHashSet(StringComparer.Ordinal);
        Check(contracts.Contains("IColorGraphicsSession") && contracts.Contains("IExternalColorDrawing") &&
            contracts.Contains("IExternalColorDrawScope") && contracts.Contains("IColorTimelineUpdates"));
        var definitions = metadata.TypeDefinitions.Select(metadata.GetTypeDefinition).ToArray();
        string Name(TypeDefinition type) => metadata.GetString(type.Name);
        var plugin = definitions.Single(type => Name(type) == "ColorManagementPreviewPlugin");
        RequirePublic(plugin);
        Check(metadata.GetString(plugin.Namespace) == "YMM4ColorManagementPlugin.Preview");
        var page = definitions.Single(type => Name(type) == "PreviewSettings");
        RequirePublic(page);
        Check(metadata.GetString(page.Namespace) == "YMM4ColorManagementPlugin.Preview.ColorManagement");
        Check(!definitions.Any(type => Name(type) is "StandardPreviewPlugin" or "ColorManagedPreviewPlugin"));

        static void RequirePublic(TypeDefinition definition) =>
            Check((definition.Attributes & TypeAttributes.VisibilityMask) == TypeAttributes.Public);
    }

    private static void WriterReferences()
        => CheckPublicParticipant("FileWriter.FFmpeg", "IColorVideoFileWriter");

    private static void CheckPublicParticipant(string participant, string contract, string? entry = null)
    {
        using var pe = new PEReader(File.OpenRead(ProductOutput(participant)));
        var metadata = pe.GetMetadataReader();
        var names = new Ymm4PatchMetadata.SignatureNames();
        // ファイル入力の契約は、YMM4 が選ぶプラグイン自体が実装する。
        IEnumerable<TypeDefinition> participants = entry is null
            ? metadata.TypeDefinitions.Select(metadata.GetTypeDefinition)
            : [FindType(metadata, $"{ProductIdentityPrefix}.{participant}.{entry}")];
        Check(participants.Any(type =>
            type.GetInterfaceImplementations().Select(metadata.GetInterfaceImplementation)
                .Any(implementation => names.TypeName(metadata, implementation.Interface) == DirectXSdk + "." + contract)));
    }

    private static void ArchitectureClosure() => RequireNeutral(References(typeof(BuildVerification).Assembly.Location), true);
}
