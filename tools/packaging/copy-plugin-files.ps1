<#
.SYNOPSIS
Release ビルドの成果物を指定先へ配置し、コピー後の SHA-256 を照合する。

.PARAMETER PluginDirectory
配布先のプラグインディレクトリ。相対パスは呼び出し元の作業ディレクトリを基準にする。

.PARAMETER Layout
Managed は中核と SDK を含む。Standalone は単体で動く同梱機能だけを配置する。

.PARAMETER UpdateExisting
既存の配置先を更新し、置き換え済みの旧配布ファイルを取り除く。

.PARAMETER ComponentDllsOnly
.ymme に収録するコンポーネント DLL だけをコピーする。

.EXAMPLE
./tools/packaging/copy-plugin-files.ps1 -PluginDirectory ./artifacts/test-runs/staged-plugin -Layout Managed
#>
param(
    [Parameter(Mandatory)][string] $PluginDirectory,
    [ValidateSet('Managed','Standalone')][string] $Layout = 'Managed',
    [switch] $UpdateExisting,
    [switch] $ComponentDllsOnly
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../src/YMM4ColorManagementPlugin')).Path
$tfm = 'net11.0-windows10.0.19041.0'
$destination = [IO.Path]::GetFullPath($PluginDirectory)
$sdkVersion = [version]'1.0.0.0'
$sdkAssemblies = @('YMM4ColorManagementPlugin.PluginApi', 'YMM4ColorManagementPlugin.Rendering.DirectX')
Add-Type -AssemblyName System.Reflection.Metadata
if ((Test-Path -LiteralPath $destination) -and !$UpdateExisting) {
    throw 'Choose a new package directory, or explicitly request an update.'
}

$componentLayout = Import-PowerShellDataFile -LiteralPath (Join-Path $PSScriptRoot 'PluginComponents.psd1')
$standalone = $componentLayout.Standalone
$core = $componentLayout.ManagedOnly
$retired = @(
    'YMM4ColorManagement.FileSource.FFmpegColorManagement'
    'YMM4ColorManagement.FileSource.FFmpegFileRgbAdapter'
    'YMM4ColorManagement.VideoEffect.ColorSpaceTransform.ColorManagement'
    'YMM4ColorManagement.VideoEffect.ColorSpaceTransform.ManagedAdapter'
    'YMM4ColorManagement.Preview.Standard'
    'YMM4ColorManagement.Preview.ColorManagement'
)
$retired += ($standalone + $core) | ForEach-Object {
    'YMM4ColorManagement.' + $_.Replace('/', '.')
}
if ($Layout -eq 'Standalone') {
    $retired += $core | ForEach-Object { 'YMM4ColorManagementPlugin.' + $_.Replace('/', '.') }
}
$components = $standalone
if ($Layout -eq 'Managed') { $components += $core }

# 既存の配布物を書き換える前に、対象となるビルド成果物をすべて特定する。
$files = [ordered]@{}
foreach ($component in $components) {
    $identity = 'YMM4ColorManagementPlugin.' + $component.Replace('/', '.')
    $framework = if ($component -in $componentLayout.Neutral) { 'net11.0' } else { $tfm }
    $build = Join-Path $root "$component/bin/Release/$framework"
    $dll = (Get-Item -LiteralPath (Join-Path $build "$identity.dll")).FullName
    $assembly = [Reflection.AssemblyName]::GetAssemblyName($dll)
    if ($assembly.Name -cne $identity) {
        throw "The build artifact has a different assembly identity: $dll"
    }
    if ($assembly.Name -in $sdkAssemblies -and $assembly.Version -ne $sdkVersion) {
        throw "SDK $sdkVersion is required for $dll."
    }

    # 旧バイナリを含む配置と、単体ビルドのSDK依存をコピー前に拒否する。
    $stream = [IO.File]::OpenRead($dll)
    try {
        $reader = [System.Reflection.PortableExecutable.PEReader]::new($stream,
            [System.Reflection.PortableExecutable.PEStreamOptions]::LeaveOpen)
        try {
            $metadata = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($reader)
            foreach ($handle in $metadata.AssemblyReferences) {
                $reference = $metadata.GetAssemblyReference($handle)
                $name = $metadata.GetString($reference.Name)
                if ($name -in $sdkAssemblies -and ($Layout -eq 'Standalone' -or $reference.Version -ne $sdkVersion)) {
                    throw "Invalid SDK reference in ${identity}: $name $($reference.Version) for $Layout."
                }
            }
            if ($ComponentDllsOnly -and ($component -in $standalone -or $component -eq 'Integration')) {
                $resources = foreach ($handle in $metadata.ManifestResources) {
                    $resource = $metadata.GetManifestResource($handle)
                    if ($resource.Implementation.IsNil) { $metadata.GetString($resource.Name) }
                }
                if ('EmbeddedDependencies.ja-JP.resources.dll' -cnotin $resources -or
                    ($component -in 'Integration', 'Preview' -and 'EmbeddedDependencies.0Harmony.dll' -cnotin $resources)) {
                    throw "Embedded dependencies are missing in $identity. Rebuild Release before creating a package."
                }
            }
        }
        finally { $reader.Dispose() }
    }
    finally { $stream.Dispose() }
    $files.Add("$identity.dll", $dll)
    if ($ComponentDllsOnly) { continue }
    $manifest = Join-Path $build "$identity.artifact-manifest.json"
    if (Test-Path -LiteralPath $manifest -PathType Leaf) {
        $files.Add("$identity.artifact-manifest.json", $manifest)
    }
    foreach ($culture in (Get-ChildItem -LiteralPath $build -Directory)) {
        $satellite = Join-Path $culture.FullName "$identity.resources.dll"
        if (Test-Path -LiteralPath $satellite -PathType Leaf) {
            $files.Add("$($culture.Name)/$identity.resources.dll", $satellite)
        }
    }
}

if (!$ComponentDllsOnly) {
    $harmony = Join-Path $root "Preview/bin/Release/$tfm/0Harmony.dll"
    if (!(Test-Path -LiteralPath $harmony -PathType Leaf)) {
        throw 'The preview build did not provide its Harmony dependency.'
    }
    $files.Add('0Harmony.dll', $harmony)
}

if ($UpdateExisting -and (Test-Path -LiteralPath $destination) -and
    ((Get-Item -LiteralPath $destination).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'The existing package directory must not be a symbolic link.'
}
# コピーを始める前に、配置先のファイルと親ディレクトリに再解析ポイントがないか確認する。
foreach ($key in $files.Keys) {
    $final = Join-Path $destination $key
    foreach ($path in $final, (Split-Path -Parent $final)) {
        $existing = Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
        if ($existing -and ($existing.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "The package artifact path is a symbolic link: $path"
        }
    }
}

$null = New-Item -ItemType Directory -Path $destination -Force
foreach ($artifact in $files.GetEnumerator()) {
    $final = Join-Path $destination $artifact.Key
    $null = New-Item -ItemType Directory -Path (Split-Path $final) -Force
    Copy-Item -LiteralPath $artifact.Value -Destination $final -Force
}
foreach ($identity in $retired) {
    foreach ($name in "$identity.dll", "$identity.artifact-manifest.json") {
        $file = Join-Path $destination $name
        if (Test-Path -LiteralPath $file -PathType Leaf) { Remove-Item -LiteralPath $file }
    }
    foreach ($culture in (Get-ChildItem -LiteralPath $destination -Directory)) {
        if ($culture.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
        $file = Join-Path $culture.FullName "$identity.resources.dll"
        if (Test-Path -LiteralPath $file -PathType Leaf) { Remove-Item -LiteralPath $file }
    }
}
foreach ($artifact in $files.GetEnumerator()) {
    $expected = (Get-FileHash -LiteralPath $artifact.Value).Hash
    $actual = (Get-FileHash -LiteralPath (Join-Path $destination $artifact.Key)).Hash
    if ($actual -ne $expected) { throw "The copied artifact differs: $($artifact.Key)" }
    [pscustomobject]@{ File = $artifact.Key; Sha256 = $actual }
}
