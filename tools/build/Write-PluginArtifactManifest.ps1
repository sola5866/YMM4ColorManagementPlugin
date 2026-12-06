[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ComponentPath,

    [Parameter(Mandatory = $true)]
    [string]$PluginApiPath,

    [Parameter(Mandatory = $true)]
    [string]$ManifestPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$component = [System.IO.Path]::GetFullPath($ComponentPath)
$sdkPath = [System.IO.Path]::GetFullPath($PluginApiPath)
$manifest = [System.IO.Path]::GetFullPath($ManifestPath)
foreach ($path in @($component, $sdkPath)) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Artifact manifest input is missing: $path"
    }
}

$componentIdentity = [System.Reflection.AssemblyName]::GetAssemblyName($component)
$apiIdentity = [System.Reflection.AssemblyName]::GetAssemblyName($sdkPath)
if ($apiIdentity.Name -ne 'YMM4ColorManagementPlugin.PluginApi') {
    throw "Plugin API artifact has an unexpected assembly name: $($apiIdentity.Name)"
}
if ($apiIdentity.Version -ne [version]'1.0.0.0') {
    throw 'PluginApi artifacts require assembly version 1.0.0.0.'
}

$assemblyMetadata = [ordered]@{}
Add-Type -AssemblyName System.Reflection.Metadata
$stream = [System.IO.File]::OpenRead($component)
try {
    # PowerShell の実行ランタイムにかかわらず、配布 DLL をロードせずにメタデータを読む。
    $reader = [System.Reflection.PortableExecutable.PEReader]::new(
        $stream, [System.Reflection.PortableExecutable.PEStreamOptions]::LeaveOpen)
    try {
        $metadata = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($reader)
        if ($component -ne $sdkPath) {
            $apiReferenceVersion = $null
            foreach ($handle in $metadata.AssemblyReferences) {
                $reference = $metadata.GetAssemblyReference($handle)
                if ($metadata.GetString($reference.Name) -ceq $apiIdentity.Name) {
                    $apiReferenceVersion = $reference.Version
                    break
                }
            }
            if ($null -eq $apiReferenceVersion) {
                throw "Component does not reference YMM4ColorManagementPlugin.PluginApi: $component"
            }
            if ($apiReferenceVersion -ne $apiIdentity.Version) {
                throw "Component/API assembly version mismatch: $($componentIdentity.Name) references $apiReferenceVersion, artifact is $($apiIdentity.Version)"
            }
        }

        foreach ($handle in $metadata.GetAssemblyDefinition().GetCustomAttributes()) {
            $attribute = $metadata.GetCustomAttribute($handle)
            if ($attribute.Constructor.Kind -ne 'MemberReference') { continue }
            $constructor = $metadata.GetMemberReference([System.Reflection.Metadata.MemberReferenceHandle]$attribute.Constructor)
            if ($constructor.Parent.Kind -ne 'TypeReference') { continue }
            $type = $metadata.GetTypeReference([System.Reflection.Metadata.TypeReferenceHandle]$constructor.Parent)
            if ($metadata.GetString($type.Namespace) -cne 'System.Reflection' -or
                $metadata.GetString($type.Name) -cne 'AssemblyMetadataAttribute') {
                continue
            }

            $arguments = $metadata.GetBlobReader($attribute.Value)
            if ($arguments.ReadUInt16() -ne 1) {
                throw "Invalid AssemblyMetadataAttribute in $component"
            }
            $key = [string]$arguments.ReadSerializedString()
            $value = [string]$arguments.ReadSerializedString()
            if (-not [string]::IsNullOrWhiteSpace($key)) {
                $assemblyMetadata[$key] = $value
            }
        }
    } finally {
        $reader.Dispose()
    }
} finally {
    $stream.Dispose()
}

$componentVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($component)
$apiVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($sdkPath)
$directory = Split-Path -Parent $manifest
New-Item -ItemType Directory -Force -Path $directory | Out-Null
$document = [ordered]@{
    schemaVersion = 3
    component = [pscustomobject]@{
        fileName = [System.IO.Path]::GetFileName($component)
        assemblyName = $componentIdentity.Name
        assemblyVersion = $componentIdentity.Version.ToString()
        fileVersion = $componentVersion.FileVersion
        sha256 = (Get-FileHash -LiteralPath $component -Algorithm SHA256).Hash
        assemblyMetadata = $assemblyMetadata
    }
}
$contract = [ordered]@{
        fileName = [System.IO.Path]::GetFileName($sdkPath)
        assemblyVersion = $apiIdentity.Version.ToString()
        fileVersion = $apiVersion.FileVersion
        sha256 = (Get-FileHash -LiteralPath $sdkPath -Algorithm SHA256).Hash
        minimumMinor = 0
        maximumMinor = 0
}
$contract.assemblyName = $apiIdentity.Name
$contract.major = $apiIdentity.Version.Major
$contract.minor = $apiIdentity.Version.Minor
$document.pluginApi = [pscustomobject]$contract
[pscustomobject]$document | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $manifest -Encoding UTF8
