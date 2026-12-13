# ビルド時のマニフェスト、配置、.ymme の再検査で同じ参照条件を使う。
function Assert-PluginAssembly(
    [System.Reflection.Metadata.MetadataReader] $Metadata,
    [string] $Identity,
    [hashtable] $Layout,
    [System.Collections.IDictionary] $AssemblyMetadata
) {
    $prefix = 'YMM4ColorManagementPlugin.'
    $sdk = @($Layout.Sdk | ForEach-Object { $prefix + $_.Replace('/', '.') })
    $sdkVersion = [version]'1.0.0.0'
    $assembly = $Metadata.GetAssemblyDefinition()
    if (!$Identity.StartsWith($prefix, [StringComparison]::Ordinal) -or
        $Metadata.GetString($assembly.Name) -cne $Identity -or $assembly.Version -ne $sdkVersion) {
        throw "Invalid product assembly identity for $Identity."
    }

    $component = $Identity.Substring($prefix.Length)
    $participant = $component -cin @($Layout.Participants | ForEach-Object { $_.Replace('/', '.') })
    if (!$participant -and $component -cnotin $Layout.References.Keys) {
        throw "Unknown product assembly: $Identity."
    }
    $allowed = if ($participant) { $sdk } else { $Layout.References[$component] | ForEach-Object { $prefix + $_ } }
    $references = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($handle in $Metadata.AssemblyReferences) {
        $reference = $Metadata.GetAssemblyReference($handle)
        $name = $Metadata.GetString($reference.Name)
        if ($name.StartsWith('YMM4ColorManagement.', [StringComparison]::OrdinalIgnoreCase)) {
            throw "Forbidden product references in ${Identity}: $name."
        }
        if (!$name.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { continue }
        if ($name -cnotin $allowed -or $reference.Version -ne $sdkVersion -or !$references.Add($name)) {
            throw "Forbidden product references in ${Identity}: $name $($reference.Version)."
        }
    }
    # コンパイラーが参加 DLL で未使用の SDK 参照を省いた場合も、配置には 2 本とも必要。
    if (($participant -and $references.Count -eq 0) -or
        (!$participant -and $references.Count -ne @($Layout.References[$component]).Count)) {
        throw "Missing product references in $Identity."
    }
    foreach ($handle in $assembly.GetCustomAttributes()) {
        $attribute = $Metadata.GetCustomAttribute($handle)
        if ($attribute.Constructor.Kind -ne 'MemberReference') { continue }
        $constructor = $Metadata.GetMemberReference([System.Reflection.Metadata.MemberReferenceHandle]$attribute.Constructor)
        if ($constructor.Parent.Kind -ne 'TypeReference') { continue }
        $type = $Metadata.GetTypeReference([System.Reflection.Metadata.TypeReferenceHandle]$constructor.Parent)
        $attributeType = $Metadata.GetString($type.Namespace) + '.' + $Metadata.GetString($type.Name)
        if ($attributeType -cnotin 'System.Reflection.AssemblyMetadataAttribute', 'System.Runtime.CompilerServices.InternalsVisibleToAttribute') {
            continue
        }
        $arguments = $Metadata.GetBlobReader($attribute.Value)
        if ($arguments.ReadUInt16() -ne 1) { throw "Invalid $attributeType in $Identity." }
        $key = [string]$arguments.ReadSerializedString()
        if ($attributeType -ceq 'System.Runtime.CompilerServices.InternalsVisibleToAttribute') {
            $friend = ($key -split ',', 2)[0].Trim()
            if ($friend.EndsWith('.EmbeddedAdapter', [StringComparison]::OrdinalIgnoreCase) -or
                $friend -in @($Layout.Participants | ForEach-Object { $prefix + $_.Replace('/', '.') })) {
                throw "Unexpected friend assembly in $Identity."
            }
        } elseif ($key -eq 'YMM4ColorManagementPlugin.AdapterProvider.v1') {
            throw "Unexpected adapter provider in $Identity."
        } elseif ($null -ne $AssemblyMetadata -and ![string]::IsNullOrWhiteSpace($key)) {
            $AssemblyMetadata[$key] = [string]$arguments.ReadSerializedString()
        }
    }

    $required = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    if ($participant -or $component -ceq 'Integration') {
        $null = $required.Add('EmbeddedDependencies.ja-JP.resources.dll')
    }
    if ($component -cin $Layout.Harmony) {
        $null = $required.Add('EmbeddedDependencies.0Harmony.dll')
    }
    foreach ($handle in $Metadata.ManifestResources) {
        $resource = $Metadata.GetManifestResource($handle)
        $name = $Metadata.GetString($resource.Name)
        if ($name.EndsWith('.dll', [StringComparison]::OrdinalIgnoreCase) -and
            (!$resource.Implementation.IsNil -or !$required.Remove($name))) {
            throw "Unexpected embedded DLL in ${Identity}: $name."
        }
    }
    if ($required.Count) { throw "Missing embedded DLL in ${Identity}: $($required -join ', ')." }
}
