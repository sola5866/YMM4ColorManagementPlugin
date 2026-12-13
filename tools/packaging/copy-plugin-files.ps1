<#
.SYNOPSIS
Release ビルドの成果物を指定先へ配置し、コピー後の SHA-256 を照合する。

.PARAMETER PluginDirectory
配布先のプラグインディレクトリ。相対パスは呼び出し元の作業ディレクトリを基準にする。

.PARAMETER Layout
Managed は全製品、Core は SDK と中核、Standalone は SDK と同梱機能を配置する。
単体配置では公開 SDK 2 本と指定した機能だけを配置する。
StandaloneVideo は FFmpeg 動画入力、StandaloneImage は WIC 静止画入力、
StandaloneWriter は FFmpeg Writer、StandaloneCst は CST、StandalonePreview は Preview を含む。

.PARAMETER UpdateExisting
既存の配置先を更新し、置き換え済みの旧配布ファイルを取り除く。

.PARAMETER ComponentDllsOnly
配布用 .ymme に収録するコンポーネント DLL だけをコピーする。

.EXAMPLE
./tools/packaging/copy-plugin-files.ps1 -PluginDirectory ./artifacts/test-runs/staged-plugin -Layout Managed

.EXAMPLE
./tools/packaging/copy-plugin-files.ps1 -PluginDirectory ./artifacts/test-runs/writer -Layout StandaloneWriter -ComponentDllsOnly

.EXAMPLE
./tools/packaging/copy-plugin-files.ps1 -PluginDirectory ./artifacts/test-runs/cst -Layout StandaloneCst -ComponentDllsOnly
#>
param(
    [Parameter(Mandatory)][string] $PluginDirectory,
    [ValidateSet('Managed','Core','Standalone','StandaloneVideo','StandaloneImage','StandaloneWriter','StandaloneCst','StandalonePreview')][string] $Layout = 'Managed',
    [switch] $UpdateExisting,
    [switch] $ComponentDllsOnly
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../src/YMM4ColorManagementPlugin')).Path
$tfm = 'net11.0-windows10.0.19041.0'
$destination = [IO.Path]::GetFullPath($PluginDirectory)
Add-Type -AssemblyName System.Reflection.Metadata
. (Join-Path $PSScriptRoot 'Assert-PluginAssembly.ps1')
if ((Test-Path -LiteralPath $destination) -and !$UpdateExisting) {
    throw 'Choose a new package directory, or explicitly request an update.'
}

$componentLayout = Import-PowerShellDataFile -LiteralPath (Join-Path $PSScriptRoot 'PluginComponents.psd1')
$standalone = $componentLayout.Participants
$core = $componentLayout.Core
$single = @{
    StandaloneVideo = 'FileSource/FFmpeg'
    StandaloneImage = 'FileSource/WIC'
    StandaloneWriter = 'FileWriter/FFmpeg'
    StandalonePreview = 'Preview'
    StandaloneCst = 'VideoEffect/ColorSpaceTransform'
}
$components = if ($single.ContainsKey($Layout)) {
    $componentLayout.Sdk + @($single[$Layout])
} elseif ($Layout -eq 'Managed') {
    $componentLayout.Sdk + $standalone + $core
} elseif ($Layout -eq 'Core') {
    $componentLayout.Sdk + $core
} else {
    $componentLayout.Sdk + $standalone
}
$retired = @(
    'YMM4ColorManagement.FileSource.FFmpegColorManagement'
    'YMM4ColorManagement.FileSource.FFmpegFileRgbAdapter'
    'YMM4ColorManagement.VideoEffect.ColorSpaceTransform.ColorManagement'
    'YMM4ColorManagement.VideoEffect.ColorSpaceTransform.ManagedAdapter'
    'YMM4ColorManagement.Preview.Standard'
    'YMM4ColorManagement.Preview.ColorManagement'
)
$retired += ($componentLayout.Sdk + $standalone + $core) | ForEach-Object {
    'YMM4ColorManagement.' + $_.Replace('/', '.')
}
if ($Layout -eq 'Standalone') {
    $retired += $core | ForEach-Object { 'YMM4ColorManagementPlugin.' + $_.Replace('/', '.') }
}

function Assert-ManifestEntry($Entry, [string] $Identity, [string] $Path) {
    if ($Entry.assemblyName -cne $Identity -or $Entry.fileName -cne "$Identity.dll" -or
        $Entry.assemblyVersion -cne [Reflection.AssemblyName]::GetAssemblyName($Path).Version.ToString() -or
        $Entry.fileVersion -cne [Diagnostics.FileVersionInfo]::GetVersionInfo($Path).FileVersion -or
        $Entry.sha256 -cne (Get-FileHash -LiteralPath $Path).Hash) {
        throw "Build manifest identity or hash mismatch for $Identity."
    }
}

# 既存の配布物を書き換える前に、対象となるビルド成果物をすべて特定する。
$files = [ordered]@{}
foreach ($component in $components) {
    $identity = 'YMM4ColorManagementPlugin.' + $component.Replace('/', '.')
    $framework = if ($component -in $componentLayout.Neutral) { 'net11.0' } else { $tfm }
    $build = Join-Path $root "$component/bin/Release/$framework"
    $dll = (Get-Item -LiteralPath (Join-Path $build "$identity.dll")).FullName
    $stream = [IO.File]::OpenRead($dll)
    try {
        $reader = [System.Reflection.PortableExecutable.PEReader]::new($stream,
            [System.Reflection.PortableExecutable.PEStreamOptions]::LeaveOpen)
        try {
            $metadata = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($reader)
            Assert-PluginAssembly $metadata $identity $componentLayout
        }
        finally { $reader.Dispose() }
    }
    finally { $stream.Dispose() }
    $files.Add("$identity.dll", $dll)
    $manifest = Join-Path $build "$identity.artifact-manifest.json"
    # 同じアセンブリ版の SDK に任意機能が加わるため、ビルド時のバイナリとの一致も必要。
    $record = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
    $needsDirectX = $component -cnotin $componentLayout.Neutral
    if ($record.schemaVersion -ne 4 -or $needsDirectX -ne ('renderingDirectX' -cin $record.PSObject.Properties.Name)) {
        throw "Invalid build manifest for $identity."
    }
    Assert-ManifestEntry $record.component $identity $dll
    Assert-ManifestEntry $record.pluginApi 'YMM4ColorManagementPlugin.PluginApi' $files['YMM4ColorManagementPlugin.PluginApi.dll']
    if ($needsDirectX) {
        Assert-ManifestEntry $record.renderingDirectX 'YMM4ColorManagementPlugin.Rendering.DirectX' $files['YMM4ColorManagementPlugin.Rendering.DirectX.dll']
    }
    if ($ComponentDllsOnly) { continue }
    $files.Add("$identity.artifact-manifest.json", $manifest)
    foreach ($culture in (Get-ChildItem -LiteralPath $build -Directory)) {
        $satellite = Join-Path $culture.FullName "$identity.resources.dll"
        if (Test-Path -LiteralPath $satellite -PathType Leaf) {
            $files.Add("$($culture.Name)/$identity.resources.dll", $satellite)
        }
    }
}

if (!$ComponentDllsOnly -and 'Preview' -in $components) {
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
if ($UpdateExisting -and (Test-Path -LiteralPath $destination)) {
    $label = if ($single.ContainsKey($Layout)) { 'standalone ' + $Layout.Substring('Standalone'.Length) } else { $Layout }
    # YMM4 はサブディレクトリも探索する。旧版の SDK が別の階層に残っていれば同名でも拒否する。
    foreach ($item in Get-ChildItem -LiteralPath $destination -Recurse -Force) {
        $relative = [IO.Path]::GetRelativePath($destination, $item.FullName).Replace('\', '/')
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Unexpected reparse point in the $label directory: $relative."
        }
        if (!$item.PSIsContainer -and $item.Extension -ieq '.dll' -and !$files.Contains($relative)) {
            # 一括更新で除去する旧製品だけを許す。別フォルダーの SDK は上書き対象に含まれない。
            if (!$single.ContainsKey($Layout) -and
                (($relative -replace '\.dll$', '') -in $retired -or
                 ($relative -match '^[^/]+/([^/]+)\.resources\.dll$' -and $Matches[1] -in $retired))) {
                continue
            }
            throw "Unexpected DLL in the $label directory: $relative. Choose a new directory."
        }
    }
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
