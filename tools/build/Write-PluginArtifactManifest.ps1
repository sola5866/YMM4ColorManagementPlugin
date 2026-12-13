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
if ($apiIdentity.Name -cne 'YMM4ColorManagementPlugin.PluginApi') {
    throw "Plugin API artifact has an unexpected assembly name: $($apiIdentity.Name)"
}
if ($apiIdentity.Version -ne [version]'1.0.0.0') {
    throw 'PluginApi artifacts require assembly version 1.0.0.0.'
}

$assemblyMetadata = [ordered]@{}
$layout = Import-PowerShellDataFile -LiteralPath (Join-Path $PSScriptRoot '../packaging/PluginComponents.psd1')
$directXName = 'YMM4ColorManagementPlugin.Rendering.DirectX'
Add-Type -AssemblyName System.Reflection.Metadata
. (Join-Path $PSScriptRoot '../packaging/Assert-PluginAssembly.ps1')
$stream = [System.IO.File]::OpenRead($component)
try {
    # PowerShell の実行ランタイムにかかわらず、配布 DLL をロードせずにメタデータを読む。
    $reader = [System.Reflection.PortableExecutable.PEReader]::new(
        $stream, [System.Reflection.PortableExecutable.PEStreamOptions]::LeaveOpen)
    try {
        $metadata = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($reader)
        Assert-PluginAssembly $metadata $componentIdentity.Name $layout $assemblyMetadata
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
    schemaVersion = 4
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
# 参加 DLL は未使用の AssemblyRef が省略されても、配置する SDK 2 本のハッシュを記録する。
$product = $componentIdentity.Name.Substring('YMM4ColorManagementPlugin.'.Length)
if ($product -cnotin $layout.Neutral) {
    $directXPath = Join-Path (Split-Path -Parent $sdkPath) "$directXName.dll"
    $directX = [System.Reflection.AssemblyName]::GetAssemblyName($directXPath)
    if ($directX.Name -cne $directXName -or $directX.Version -ne $apiIdentity.Version) {
        throw "Component/Rendering.DirectX assembly mismatch: $component"
    }
    $document.renderingDirectX = [ordered]@{
        fileName = [System.IO.Path]::GetFileName($directXPath)
        assemblyName = $directX.Name
        assemblyVersion = $directX.Version.ToString()
        fileVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($directXPath).FileVersion
        sha256 = (Get-FileHash -LiteralPath $directXPath -Algorithm SHA256).Hash
    }
}
[pscustomobject]$document | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $manifest -Encoding UTF8
