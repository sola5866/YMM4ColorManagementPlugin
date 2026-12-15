<#
.SYNOPSIS
公開ツリーで Release をビルドし、製品 DLL、リソース、正常な .ymme とダミー情報を加えたコピーを検査する。

.PARAMETER Ymm4Directory
ビルドで参照する YMM4 Lite の展開先。

.EXAMPLE
./tools/verification/Test-Release.ps1 -Ymm4Directory D:/hosts/YMM4Lite
#>
param(
    [Parameter(Mandatory)][string] $Ymm4Directory
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.ZipFile
Add-Type -AssemblyName System.Reflection.Metadata

$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$packageScript = Join-Path $repository 'tools/packaging/create-ymme.ps1'
$reference = (Resolve-Path -LiteralPath $Ymm4Directory).Path.Replace('\', '/').TrimEnd('/') + '/'
$solution = Join-Path $repository 'YMM4ColorManagementPlugin.slnx'
dotnet build $solution -c Release "-p:YMM4DirPath=$reference" -p:SkipYmm4Copy=true -m:1
if ($LASTEXITCODE -ne 0) { throw "Release build failed (exit $LASTEXITCODE)." }

# 製品の Release 出力を読み取るゲートを、製品ソリューションと別にビルドする。
$gate = Join-Path $PSScriptRoot 'BuildVerification/YMM4ColorManagementPlugin.BuildVerification.csproj'
dotnet build $gate -c Release -m:1
if ($LASTEXITCODE -ne 0) { throw "BuildVerification build failed (exit $LASTEXITCODE)." }
$gateDll = Join-Path $repository 'artifacts/test-build/bin/YMM4ColorManagementPlugin.BuildVerification/Release/net11.0/YMM4ColorManagementPlugin.BuildVerification.dll'
dotnet $gateDll --ymm4-dir $reference
if ($LASTEXITCODE -ne 0) { throw "BuildVerification failed (exit $LASTEXITCODE)." }

function Add-EmbeddedTestValue([byte[]] $Bytes, [string] $ResourceName, [byte[]] $Value) {
    $stream = [IO.MemoryStream]::new($Bytes, $false)
    try {
        $reader = [System.Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            $metadata = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($reader)
            $directory = $reader.PEHeaders.CorHeader.ResourcesDirectory
            $fileOffset = 0
            if (!$reader.PEHeaders.TryGetDirectoryOffset($directory, [ref]$fileOffset)) {
                throw 'Test fixture has no managed resource directory.'
            }
            foreach ($handle in $metadata.ManifestResources) {
                $resource = $metadata.GetManifestResource($handle)
                if (!$resource.Implementation.IsNil -or $metadata.GetString($resource.Name) -cne $ResourceName) { continue }
                $offset = $fileOffset + [int]$resource.Offset
                if ([BitConverter]::ToInt32($Bytes, $offset) -lt 64 -or
                    [BitConverter]::ToUInt16($Bytes, $offset + 4) -ne 0x5A4D -or $Value.Length -gt 58) {
                    throw 'Test fixture has no space in the embedded PE header.'
                }
                # MZ と PE ヘッダーの位置は保持し、間にダミーの文字列を書き込む。
                $Value.CopyTo($Bytes, $offset + 6)
                return
            }
            throw "Missing embedded test fixture: $ResourceName."
        } finally { $reader.Dispose() }
    } finally { $stream.Dispose() }
}

function Set-TestMetadataName([byte[]] $Bytes, [string] $Original, [string] $Replacement) {
    # AssemblyRef または ManifestResource の文字列を元の領域に収まる名前に置換する。
    $stream = [IO.MemoryStream]::new($Bytes, $false)
    try {
        $reader = [System.Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            $metadata = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($reader)
            $names = @(
                foreach ($handle in $metadata.AssemblyReferences) { $metadata.GetAssemblyReference($handle).Name }
                foreach ($handle in $metadata.ManifestResources) { $metadata.GetManifestResource($handle).Name }
            )
            foreach ($name in $names) {
                if ($metadata.GetString($name) -cne $Original) { continue }
                if ([Text.Encoding]::UTF8.GetByteCount($Replacement) -gt [Text.Encoding]::UTF8.GetByteCount($Original)) {
                    throw 'The replacement exceeds the test fixture string.'
                }
                $offset = $reader.PEHeaders.MetadataStartOffset +
                    [System.Reflection.Metadata.Ecma335.MetadataReaderExtensions]::GetHeapMetadataOffset($metadata, 'String') +
                    [System.Reflection.Metadata.Ecma335.MetadataTokens]::GetHeapOffset($name)
                [Text.Encoding]::UTF8.GetBytes("$Replacement`0").CopyTo($Bytes, $offset)
                return
            }
            throw "Missing metadata name in test fixture: $Original."
        } finally { $reader.Dispose() }
    } finally { $stream.Dispose() }
}

function Test-RejectedArchive(
    [string] $Case, [string] $EntryName, [byte[]] $Value, [string] $ExpectedDiagnostic,
    [string] $EmbeddedResource, [switch] $AddEntry, [string[]] $RemoveEntries,
    [string[]] $OriginalName, [string] $Replacement
) {
    $changed = Join-Path $testDirectory "$Case.ymme"
    [IO.File]::Copy($clean, $changed)
    $zip = [IO.Compression.ZipFile]::Open($changed, [IO.Compression.ZipArchiveMode]::Update)
    try {
        $entry = if ($AddEntry) { $zip.CreateEntry($EntryName) } else { $zip.GetEntry($EntryName) }
        if ($null -eq $entry) { throw "Missing test entry: $EntryName." }
        foreach ($name in $RemoveEntries) { $zip.GetEntry($name).Delete() }
        if (!$RemoveEntries) {
            Update-TestEntry $entry $Value $EmbeddedResource $OriginalName $Replacement
        }
    } finally { $zip.Dispose() }

    try {
        & $packageScript -PackagePath $changed -VerifyOnly -PrivateValuesFile $knownValues | Out-Null
    } catch {
        $message = $_.Exception.Message
        if (!$message.StartsWith($ExpectedDiagnostic, [StringComparison]::Ordinal) -or $message.Contains($dummyUrl)) { throw }
        Write-Output "PASS $Case rejected"
        return
    }
    throw "The archive check accepted $Case."
}

function Update-TestEntry($Entry, [byte[]] $Value, [string] $EmbeddedResource, [string[]] $OriginalName, [string] $Replacement) {
    $stream = $Entry.Open()
    try {
        if ($EmbeddedResource -or $OriginalName) {
            $buffer = [IO.MemoryStream]::new()
            try {
                $stream.CopyTo($buffer)
                $bytes = $buffer.ToArray()
            } finally { $buffer.Dispose() }
            if ($OriginalName) {
                foreach ($name in $OriginalName) { Set-TestMetadataName $bytes $name $Replacement }
            }
            else { Add-EmbeddedTestValue $bytes $EmbeddedResource $Value }
            $stream.Position = 0
            $stream.Write($bytes, 0, $bytes.Length)
        } else {
            $stream.Position = $stream.Length
            $stream.Write($Value, 0, $Value.Length)
        }
    } finally { $stream.Dispose() }
}

$testRoot = Join-Path $repository 'artifacts/test-runs'
$testDirectory = Join-Path $testRoot ('release-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $testDirectory
try {
    $dummyUrl = 'https://private-fixture.invalid/release'
    $knownValues = Join-Path $testDirectory 'private-values.txt'
    Set-Content -LiteralPath $knownValues -Value $dummyUrl -Encoding utf8
    $clean = Join-Path $testDirectory 'clean.ymme'
    & $packageScript -PackagePath $clean -PrivateValuesFile $knownValues | Out-Null
    & $packageScript -PackagePath $clean -VerifyOnly -RequireCurrentLayout -PrivateValuesFile $knownValues | Out-Null
    Write-Output 'PASS Release .ymme created and verified'

    $copyScript = Join-Path $repository 'tools/packaging/copy-plugin-files.ps1'
    $participants = [ordered]@{
        Video = 'FileSource.FFmpeg'
        Image = 'FileSource.WIC'
        Writer = 'FileWriter.FFmpeg'
        CST = 'VideoEffect.ColorSpaceTransform'
        Preview = 'Preview'
    }
    foreach ($label in $participants.Keys) {
        $layout = "Standalone$label"
        $directory = Join-Path $testDirectory "standalone-$label"
        $identity = "YMM4ColorManagementPlugin.$($participants[$label])"
        $dll = "$identity.dll"
        & $copyScript -PluginDirectory $directory -Layout $layout -ComponentDllsOnly | Out-Null
        $expected = @($dll, 'YMM4ColorManagementPlugin.PluginApi.dll', 'YMM4ColorManagementPlugin.Rendering.DirectX.dll')
        $actual = @(Get-ChildItem -LiteralPath $directory -Name -Force)
        if (Compare-Object -ReferenceObject $expected -DifferenceObject $actual -CaseSensitive) {
            throw "Standalone $label must contain only $dll and the two public SDK DLLs."
        }
        Write-Output "PASS standalone $label contains only the two public SDKs and $dll"

        # 更新を拒否した時点で、配置済みのファイルが上書きされていないことも調べる。
        $nested = Join-Path $directory 'previous/plugins'
        $null = New-Item -ItemType Directory -Path $nested
        $existing = Join-Path $directory $dll
        $previous = "previous $label"
        [IO.File]::WriteAllText($existing, $previous)
        $zip = [IO.Compression.ZipFile]::OpenRead($clean)
        try {
            foreach ($component in 'Integration', 'Rendering.DirectX.Runtime', 'PluginApi', 'Rendering.DirectX') {
                $name = "YMM4ColorManagementPlugin.$component.dll"
                $extra = Join-Path $nested $name
                [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry($name), $extra)
                try {
                    & $copyScript -PluginDirectory $directory -Layout $layout -ComponentDllsOnly -UpdateExisting | Out-Null
                    throw "Standalone $label update accepted a nested DLL: $name."
                } catch {
                    $expectedMessage = "Unexpected DLL in the standalone $label directory: previous/plugins/$name."
                    if (!$_.Exception.Message.StartsWith($expectedMessage, [StringComparison]::Ordinal)) { throw }
                }
                if ([IO.File]::ReadAllText($existing) -cne $previous) {
                    throw "Rejected standalone $label update overwrote an existing file."
                }
                Remove-Item -LiteralPath $extra
                Write-Output "PASS standalone $label update rejected nested $name before copying"
            }
        } finally { $zip.Dispose() }
        & $copyScript -PluginDirectory $directory -Layout $layout -ComponentDllsOnly -UpdateExisting | Out-Null
        # 参加 DLL が実際に使う SDK 参照を改変する。未使用の参照は省略される場合がある。
        $reader = [System.Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead((Join-Path $directory $dll)))
        try {
            $metadata = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($reader)
            $sdkNames = @(foreach ($handle in $metadata.AssemblyReferences) {
                $name = $metadata.GetString($metadata.GetAssemblyReference($handle).Name)
                if ($name -cin 'YMM4ColorManagementPlugin.PluginApi', 'YMM4ColorManagementPlugin.Rendering.DirectX') { $name }
            })
        } finally { $reader.Dispose() }
        Test-RejectedArchive "missing-references-$label" $dll @() "Missing product references in $identity." `
            -OriginalName $sdkNames -Replacement 'UnknownSdk'
        Test-RejectedArchive "forbidden-reference-$label" $dll @() "Forbidden product references in ${identity}:" `
            -OriginalName $sdkNames[0] -Replacement 'YMM4ColorManagementPlugin.Core'
    }
    $api = 'YMM4ColorManagementPlugin.PluginApi.dll'
    $directX = 'YMM4ColorManagementPlugin.Rendering.DirectX.dll'
    $core = @('Integration', 'ColorModel', 'ColorPipeline', 'Rendering.DirectX.Runtime')
    foreach ($layout in 'Core', 'Standalone', 'Managed') {
        $directory = Join-Path $testDirectory $layout
        $components = @()
        if ($layout -ne 'Core') { $components += $participants.Values }
        if ($layout -ne 'Standalone') { $components += $core }
        $expected = @($api, $directX) + @($components | ForEach-Object { "YMM4ColorManagementPlugin.$_.dll" })
        & $copyScript -PluginDirectory $directory -Layout $layout -ComponentDllsOnly | Out-Null
        $actual = @(Get-ChildItem -LiteralPath $directory -Name -Force)
        if (Compare-Object -ReferenceObject $expected -DifferenceObject $actual -CaseSensitive) {
            throw "Unexpected DLLs in $layout."
        }
        Write-Output "PASS $layout contains exactly $($expected.Count) product DLLs"
        $nested = New-Item -ItemType Directory -Path (Join-Path $directory 'previous')
        Copy-Item -LiteralPath (Join-Path $directory $api) -Destination $nested.FullName
        try {
            & $copyScript -PluginDirectory $directory -Layout $layout -ComponentDllsOnly -UpdateExisting | Out-Null
            throw "$layout update accepted a nested SDK."
        } catch {
            if (!$_.Exception.Message.StartsWith("Unexpected DLL in the $layout directory: previous/$api.")) { throw }
        }
        Write-Output "PASS $layout update rejected nested SDK"
    }
    Test-RejectedArchive 'missing-PluginApi' $api @() "Missing required .ymme entry: $api." -RemoveEntries $api
    Test-RejectedArchive 'missing-Rendering.DirectX' $directX @() "Missing required .ymme entry: $directX." -RemoveEntries $directX
    Test-RejectedArchive 'missing-both-sdk' $api @() "Missing required .ymme entry: $api." -RemoveEntries @($api, $directX)
    Test-RejectedArchive 'missing-documents' 'README.md' @() 'Missing required .ymme entry: README.md.' `
        -RemoveEntries @('README.md', 'LICENSE', 'THIRD-PARTY-NOTICES.txt')
    Test-RejectedArchive 'forbidden-sdk-reference' $directX @() 'Forbidden product references in YMM4ColorManagementPlugin.Rendering.DirectX:' `
        -OriginalName 'YMM4ColorManagementPlugin.PluginApi' -Replacement 'YMM4ColorManagementPlugin.Preview'
    Test-RejectedArchive 'forbidden-core-reference' 'YMM4ColorManagementPlugin.Integration.dll' @() 'Forbidden product references in YMM4ColorManagementPlugin.Integration:' `
        -OriginalName 'YMM4ColorManagementPlugin.Rendering.DirectX' -Replacement 'YMM4ColorManagementPlugin.Preview'
    Test-RejectedArchive 'extra-log' 'build.log' ([byte[]]@(0)) 'Unexpected or duplicate entry name' -AddEntry
    Test-RejectedArchive 'unknown-component' 'Unexpected.dll' ([byte[]]@(0)) 'Unexpected or duplicate entry name' -AddEntry
    Test-RejectedArchive 'private-url' 'README.md' ([Text.Encoding]::UTF8.GetBytes("`n$dummyUrl`n")) 'Configured private value in README.md'
    Test-RejectedArchive 'private-key-header' 'README.md' ([Text.Encoding]::UTF8.GetBytes("`n-----BEGIN PRIVATE KEY-----`n")) 'Private key header in README.md'
    Test-RejectedArchive 'local-path' 'YMM4ColorManagementPlugin.PluginApi.dll' (
        [Text.Encoding]::Unicode.GetBytes("`0D:\PrivateFixture\sources\test.cs`0")
    ) 'Absolute path in YMM4ColorManagementPlugin.PluginApi.dll'
    Test-RejectedArchive 'unc-path' 'YMM4ColorManagementPlugin.FileSource.FFmpeg.dll' (
        [Text.Encoding]::UTF8.GetBytes("`0//fixture-server/private-share/test.cs`0")
    ) 'Absolute path in YMM4ColorManagementPlugin.FileSource.FFmpeg.dll (UTF-8).'
    $preview = 'YMM4ColorManagementPlugin.Preview.dll'
    # Harmony は改変すると既知バイナリの検査で先に止まるため、同じ埋め込み PE の日本語リソースに混入させる。
    $satellite = 'EmbeddedDependencies.ja-JP.resources.dll'
    Test-RejectedArchive 'embedded-adapter' $preview @() 'Unexpected embedded DLL in YMM4ColorManagementPlugin.Preview:' `
        -OriginalName $satellite -Replacement 'Preview.EmbeddedAdapter.dll'
    Test-RejectedArchive 'missing-satellite' $preview @() 'Missing embedded DLL in YMM4ColorManagementPlugin.Preview:' `
        -OriginalName $satellite -Replacement 'Preview.renamed'
    Test-RejectedArchive 'embedded-private-url' $preview ([Text.Encoding]::ASCII.GetBytes($dummyUrl)) (
        "Configured private value in $preview -> $satellite"
    ) -EmbeddedResource $satellite

    # 必ず含まれるライセンスの一行をダミーの拒否値にして、作成時にも確定前に止まることを確認する。
    $licenseLine = Get-Content -LiteralPath (Join-Path $repository 'LICENSE') -Encoding utf8 |
        Where-Object { ![string]::IsNullOrWhiteSpace($_) } | Select-Object -First 1
    $blockedValues = Join-Path $testDirectory 'blocked-values.txt'
    Set-Content -LiteralPath $blockedValues -Value $licenseLine -Encoding utf8
    $blockedPackage = Join-Path $testDirectory 'blocked.ymme'
    $creationRejected = $false
    try {
        & $packageScript -PackagePath $blockedPackage -PrivateValuesFile $blockedValues | Out-Null
    } catch {
        if (!$_.Exception.Message.StartsWith('Configured private value in ', [StringComparison]::Ordinal)) { throw }
        $creationRejected = $true
    }
    if (!$creationRejected -or (Test-Path -LiteralPath $blockedPackage)) {
        throw 'Package creation published an archive containing a configured private value.'
    }
    Write-Output 'PASS package creation stopped before publishing a rejected archive'
} finally {
    $resolved = Get-Item -LiteralPath $testDirectory -Force
    if ($resolved.Parent.FullName -ne (Resolve-Path -LiteralPath $testRoot).Path -or
        ($resolved.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The temporary test output is outside artifacts/test-runs.'
    }
    Remove-Item -LiteralPath $resolved.FullName -Recurse -Force
}
