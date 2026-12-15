<#
.SYNOPSIS
Release の Managed 配置に含まれる DLL、README、ライセンス文書を .ymme にまとめて検査する。

.PARAMETER PackagePath
作成先または再検査する .ymme のパス。省略時はリポジトリ直下の dist/YMM4ColorManagementPlugin.ymme を使う。

.PARAMETER VerifyOnly
既存の .ymme を開いて、収録ファイルと埋め込み DLL を検査する。

.PARAMETER RequireCurrentLayout
    既存のコマンドとの互換用。省略時も現行の配布 DLL と文書の一覧との一致を検査する。

.PARAMETER PrivateValuesFile
    配布物に含めない文字列を1行に1件記した、配布ツリー外の UTF-8 ファイル。診断には一致した値を出力しない。

.EXAMPLE
./tools/packaging/create-ymme.ps1
#>
param(
    [ValidateNotNullOrEmpty()][string] $PackagePath,
    [switch] $VerifyOnly,
    [switch] $RequireCurrentLayout,
    [ValidateNotNullOrEmpty()][string] $PrivateValuesFile
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Reflection.Metadata
Add-Type -AssemblyName System.IO.Compression.ZipFile
. (Join-Path $PSScriptRoot 'Assert-PluginAssembly.ps1')

$packageDocuments = [ordered]@{
    'README.md' = 'assets/README.md'
    'LICENSE' = 'LICENSE'
    'THIRD-PARTY-NOTICES.txt' = 'THIRD-PARTY-NOTICES.txt'
}
$componentLayout = Import-PowerShellDataFile -LiteralPath (Join-Path $PSScriptRoot 'PluginComponents.psd1')
$componentNames = @($componentLayout.Sdk + $componentLayout.Core + $componentLayout.Participants | ForEach-Object {
    'YMM4ColorManagementPlugin.' + $_.Replace('/', '.') + '.dll'
})
$releaseNames = $componentNames + @($packageDocuments.Keys)
$privateValues = @()
if ($PSBoundParameters.ContainsKey('PrivateValuesFile')) {
    $privateValues = @(Get-Content -LiteralPath $PrivateValuesFile -Encoding utf8 | Where-Object {
        ![string]::IsNullOrWhiteSpace($_)
    })
    if ($privateValues.Count -eq 0) { throw 'The private values file is empty.' }
}

$harmonySha256 = '7F75D6DA67C5E98F2187F87E06D7B8E52D0D88A722F715FB1EF12191A1E68843'
$harmonyInformationalVersion = '3.0.0.0-rc.9+477ef545b8928425b10d12515fb63e9d5d29efed'
$harmonyPaths = @(
    '/home/runner/work/Harmony/Harmony/Lib.Harmony/bin/Release/net11.0/ILRepack-2702-295600/0Harmony.pdb'
    '/home/runner/work/MonoMod/MonoMod/tools/../artifacts/obj/MonoMod.Core/release_net11.0/arm64/macos.dylib'
    '/usr/lib/dyld'
    '/usr/lib/libSystem.B.dylib'
    '/tmp/mm-exhelper.so.XXXXXX'
    '/tmp/mm-exhelper.dylib.XXXXXX'
    '/proc/self/auxv'
    '/system/build.prop'
)
$absolutePath = [regex] @"
(?ix)
    (?<![A-Z0-9:/\\]) [A-Z]:[\\/]+
        (?: [\p{L}\p{N}_.~%$() -]+[\\/]+(?=[\p{L}\p{N}_.~%$])
          | [\p{L}_.~%$][\p{L}\p{N}_.~%$() -]*(?=[\x00\r\n"']|$) )
  | (?<![A-Z0-9:/\\]) (?:\\{2,4}|//) [A-Z0-9_.?$-]+ [\\/]+ (?=[A-Z0-9_.~$-])
  | \b file: [\\/]
  | (?<![\p{L}\p{N}:/\\._~%-]) / [A-Z][A-Z0-9_.~-]{2,} / (?=[A-Z0-9_.~-])
"@

$commitIdPattern = '\A[0-9a-f]{7,64}\z'
$commitMetadataKeys = @(
    'SourceRevisionId', 'RepositoryCommit', 'RepositoryCommitId', 'RepositoryCommitHash',
    'GitCommit', 'GitCommitId', 'GitCommitHash', 'GitSha', 'CommitId', 'CommitHash'
)

function Get-ByteHash([byte[]] $Bytes) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Bytes))
}

function Assert-PublicText([string] $Text, [string] $Name, [string] $Encoding, [string[]] $KnownPaths) {
    foreach ($value in $privateValues) {
        if ($Text.Contains($value, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Configured private value in $Name ($Encoding)."
        }
    }
    if ($Text -cmatch '-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY-----') {
        throw "Private key header in $Name ($Encoding)."
    }
    foreach ($knownPath in $KnownPaths) { $Text = $Text.Replace($knownPath, '') }
    if ($absolutePath.IsMatch($Text)) { throw "Absolute path in $Name ($Encoding)." }
}

function Assert-PublicContent([byte[]] $Bytes, [string] $Name, [string[]] $KnownPaths) {
    # PE のメタデータと .NET の文字列リテラルを検査する。UTF-16LE は開始位置の偶奇を両方調べる。
    Assert-PublicText ([Text.Encoding]::UTF8.GetString($Bytes)) $Name 'UTF-8' $KnownPaths
    for ($offset = 0; $offset -lt 2 -and $offset -lt $Bytes.Length; $offset++) {
        $text = [Text.Encoding]::Unicode.GetString($Bytes, $offset, $Bytes.Length - $offset)
        Assert-PublicText $text $Name 'UTF-16LE' $KnownPaths
    }
}

function Assert-NoCommitId(
    [System.Reflection.Metadata.MetadataReader] $Metadata,
    [string] $Name,
    [string] $KnownInformationalVersion
) {
    if (!$Metadata.IsAssembly) { return }

    # DLL をロードせずに、Git のリビジョンを記録するアセンブリ属性を読む。
    foreach ($handle in $Metadata.GetAssemblyDefinition().GetCustomAttributes()) {
        $attribute = $Metadata.GetCustomAttribute($handle)
        if ($attribute.Constructor.Kind -ne 'MemberReference') { continue }
        $constructor = $Metadata.GetMemberReference([System.Reflection.Metadata.MemberReferenceHandle]$attribute.Constructor)
        if ($constructor.Parent.Kind -ne 'TypeReference') { continue }
        $type = $Metadata.GetTypeReference([System.Reflection.Metadata.TypeReferenceHandle]$constructor.Parent)
        if ($Metadata.GetString($type.Namespace) -cne 'System.Reflection') { continue }
        $attributeName = $Metadata.GetString($type.Name)
        if ($attributeName -cnotin 'AssemblyInformationalVersionAttribute', 'AssemblyMetadataAttribute') { continue }

        $arguments = $Metadata.GetBlobReader($attribute.Value)
        if ($arguments.ReadUInt16() -ne 1) { throw "Invalid $attributeName in $Name." }
        $value = $arguments.ReadSerializedString()
        if ($attributeName -ceq 'AssemblyInformationalVersionAttribute') {
            if ($value -ceq $KnownInformationalVersion) { continue }
            # SDK は既存のビルドメタデータがあれば、ピリオドで区切ってコミット ID を追記する。
            $versionParts = $value -split '\+', 2
            if ($value -match $commitIdPattern -or
                ($versionParts.Count -eq 2 -and ($versionParts[1] -split '\.') -match $commitIdPattern)) {
                throw "Git commit ID in $Name (AssemblyInformationalVersion)."
            }
        } elseif ($value -in $commitMetadataKeys -and $arguments.ReadSerializedString() -match $commitIdPattern) {
            throw "Git commit ID in $Name (AssemblyMetadata: $value)."
        }
    }
}

function Test-AssemblyContents([byte[]] $Bytes, [string] $Name, [System.Collections.IDictionary] $Counts, [string] $ParentIdentity, [version] $ParentVersion) {
    # NuGet の Harmony は、確認済みのバイナリに限り既知のパスと上流バージョンを許容する。
    $isHarmony = $Name.EndsWith(' -> EmbeddedDependencies.0Harmony.dll', [StringComparison]::Ordinal)
    $isKnownHarmony = $isHarmony -and (Get-ByteHash $Bytes) -ceq $harmonySha256
    if ($isHarmony -and !$isKnownHarmony) { throw "Unexpected Harmony binary in $Name." }
    $knownVersion = if ($isKnownHarmony) { $harmonyInformationalVersion }
    $knownPaths = if ($isKnownHarmony) {
        $Counts.KnownDependencyDlls++
        $harmonyPaths
    }
    $stream = [IO.MemoryStream]::new($Bytes, $false)
    try {
        $reader = [System.Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            foreach ($entry in $reader.ReadDebugDirectory()) {
                if ($entry.Type -eq 'CodeView') {
                    $path = $reader.ReadCodeViewDebugDirectoryData($entry).Path
                    if ($path -cnotin $knownPaths -and $path -match '^([A-Z]:[\\/]|[\\/]|file:)') {
                        throw "Absolute path in $Name (CodeView)."
                    }
                }
                if ($entry.Type -eq 'EmbeddedPortablePdb') {
                    $provider = $reader.ReadEmbeddedPortablePdbDebugDirectoryData($entry)
                    try {
                        $pdb = $provider.GetMetadataReader()
                        foreach ($document in $pdb.Documents) {
                            $path = $pdb.GetString($pdb.GetDocument($document).Name)
                            if ($path -match '^([A-Z]:[\\/]|[\\/]|file:)') {
                                throw "Absolute path in $Name (embedded PDB document)."
                            }
                        }
                    } finally { $provider.Dispose() }
                }
            }

            if (!$reader.HasMetadata) { throw "Missing assembly metadata for $Name." }
            $metadata = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($reader)
            Assert-NoCommitId $metadata $Name $knownVersion
            $assembly = $metadata.GetAssemblyDefinition()
            $identity = $metadata.GetString($assembly.Name)
            if (!$ParentIdentity) {
                Assert-PluginAssembly $metadata ([IO.Path]::GetFileNameWithoutExtension($Name)) $componentLayout
            } elseif (!$isKnownHarmony) {
                # 日本語リソース名を付けた別の実行コードの混入も拒否する。
                if ($identity -cne "$ParentIdentity.resources" -or $assembly.Version -ne $ParentVersion -or
                    $metadata.GetString($assembly.Culture) -cne 'ja-JP' -or
                    $metadata.MethodDefinitions.Count -ne 0 -or $metadata.ManifestResources.Count -eq 0) {
                    throw "Unexpected satellite assembly in $Name."
                }
            }

            # 管理リソースを展開せずに読み、DLL の中に格納された PE も同じ条件で検査する。
            $address = $reader.PEHeaders.CorHeader.ResourcesDirectory.RelativeVirtualAddress
            if ($address -ne 0) {
                $section = $reader.GetSectionData($address)
                $resourceFileOffset = 0
                if (!$reader.PEHeaders.TryGetDirectoryOffset($reader.PEHeaders.CorHeader.ResourcesDirectory, [ref]$resourceFileOffset)) {
                    throw "Invalid managed resource location in $Name."
                }
                foreach ($handle in $metadata.ManifestResources) {
                    $resource = $metadata.GetManifestResource($handle)
                    if (!$resource.Implementation.IsNil) { continue }
                    $offset = [int]$resource.Offset
                    $blob = $section.GetReader($offset, $section.Length - $offset)
                    $length = $blob.ReadInt32()
                    if ($length -lt 0 -or $length -gt $blob.RemainingBytes) {
                        throw "Invalid managed resource length in $Name."
                    }
                    $resourceName = $metadata.GetString($resource.Name)
                    if ($length -lt 2 -or $blob.ReadUInt16() -ne 0x5A4D) {
                        if ($resourceName -like '*.dll') { throw "Invalid embedded DLL in $Name -> $resourceName." }
                        continue
                    }
                    if ($ParentIdentity -or $resourceName -cnotin 'EmbeddedDependencies.0Harmony.dll', 'EmbeddedDependencies.ja-JP.resources.dll') {
                        throw "Unexpected embedded PE in $Name -> $resourceName."
                    }
                    $blob.Offset = $blob.Offset - 2
                    $Counts.EmbeddedDlls++
                    Test-AssemblyContents ($blob.ReadBytes($length)) "$Name -> $resourceName" $Counts $identity $assembly.Version
                    # 内部 DLL の検査後、その領域を除いて親 DLL の絶対パスを調べる。
                    [Array]::Clear($Bytes, $resourceFileOffset + $offset + 4, $length)
                }
            }

            # メタデータテーブルの行には数値とヒープへの参照が並ぶ。文字列本体を含むヒープは検査対象に残す。
            $tableReader = [System.Reflection.Metadata.Ecma335.MetadataReaderExtensions]
            foreach ($table in [enum]::GetValues([System.Reflection.Metadata.Ecma335.TableIndex])) {
                $rowCount = $tableReader::GetTableRowCount($metadata, $table)
                if ($rowCount -eq 0) { continue }
                $tableOffset = $reader.PEHeaders.MetadataStartOffset + $tableReader::GetTableMetadataOffset($metadata, $table)
                $tableSize = $rowCount * $tableReader::GetTableRowSize($metadata, $table)
                [Array]::Clear($Bytes, $tableOffset, $tableSize)
            }
        } finally { $reader.Dispose() }
    } finally { $stream.Dispose() }
    Assert-PublicContent $Bytes $Name $knownPaths
}

function Test-PluginArchive([string] $Path, [System.Collections.IDictionary] $ExpectedHashes) {
    $counts = [ordered]@{ Files = 0; Dlls = 0; EmbeddedDlls = 0; KnownDependencyDlls = 0 }
    $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        foreach ($entry in $zip.Entries) {
            $name = $entry.FullName
            $isDocument = $name -cin $packageDocuments.Keys
            if ($name -cnotin $releaseNames -or !$names.Add($name)) {
                throw 'Unexpected or duplicate entry name in the .ymme.'
            }
            $stream = $entry.Open()
            $buffer = [IO.MemoryStream]::new()
            try {
                $stream.CopyTo($buffer)
                $bytes = $buffer.ToArray()
            } finally {
                $buffer.Dispose()
                $stream.Dispose()
            }
            if ($null -ne $ExpectedHashes -and
                (!$ExpectedHashes.Contains($name) -or (Get-ByteHash $bytes) -cne $ExpectedHashes[$name])) {
                throw "The archived file differs from the staged file: $name."
            }

            $counts.Files++
            if ($name.EndsWith('.dll', [StringComparison]::OrdinalIgnoreCase)) {
                $counts.Dlls++
                Test-AssemblyContents $bytes $name $counts
            } else {
                Assert-PublicContent $bytes $name
            }
            if ($isDocument) {
                if ($bytes.Length -eq 0) { throw "The package document is empty: $name." }
            }
        }
        foreach ($requiredName in $releaseNames) {
            if (!$names.Contains($requiredName)) { throw "Missing required .ymme entry: $requiredName." }
        }
        if ($counts.KnownDependencyDlls -ne 2 -or $counts.EmbeddedDlls -ne 8) {
            throw 'Expected six Japanese satellite assemblies and two known Harmony DLLs.'
        }
    } finally { $zip.Dispose() }
    [pscustomobject] $counts
}

$repository = Join-Path $PSScriptRoot '../..'
$useDefaultPath = !$PSBoundParameters.ContainsKey('PackagePath')
if ($useDefaultPath) {
    $PackagePath = Join-Path $repository 'dist/YMM4ColorManagementPlugin.ymme'
}
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($PackagePath)
if ([IO.Path]::GetExtension($destination) -ine '.ymme') { throw 'Specify a .ymme file.' }
if ($VerifyOnly) {
    Test-PluginArchive $destination
    return
}
if (!$useDefaultPath -and (Test-Path -LiteralPath $destination)) { throw 'Choose a new .ymme path.' }

$parentPath = Split-Path -Parent $destination
if ($useDefaultPath) { $null = [IO.Directory]::CreateDirectory($parentPath) }
$parent = Get-Item -LiteralPath $parentPath -Force
if (!$parent.PSIsContainer) { throw 'Choose an existing package directory.' }
if ($useDefaultPath -and ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'The default dist directory must not be a symbolic link.'
}
$documents = foreach ($document in $packageDocuments.GetEnumerator()) {
    $source = Get-Item -LiteralPath (Join-Path $repository $document.Value) -ErrorAction SilentlyContinue
    if (!$source -or $source.PSIsContainer -or $source.Length -eq 0) {
        throw "Required package document is missing or empty: $($document.Value)."
    }
    [pscustomobject]@{ Name = $document.Key; Path = $source.FullName; Sha256 = (Get-FileHash -LiteralPath $source.FullName).Hash }
}

$tempFile = Join-Path $parent.FullName ('.' + [guid]::NewGuid().ToString('N') + '.tmp')
$tempDirectory = [IO.Directory]::CreateTempSubdirectory('ymm4-color-distribution-')
try {
    $staging = Join-Path $tempDirectory.FullName 'YMM4ColorManagementPlugin'
    $components = foreach ($file in (& (Join-Path $PSScriptRoot 'copy-plugin-files.ps1') -PluginDirectory $staging -Layout Managed -ComponentDllsOnly)) {
        [pscustomobject]@{ Name = $file.File; Path = (Join-Path $staging $file.File); Sha256 = $file.Sha256 }
    }
    $hashes = [ordered]@{}
    $zip = [IO.Compression.ZipFile]::Open($tempFile, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in ($components + $documents)) {
            $hashes.Add($file.Name, $file.Sha256)
            $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $zip, $file.Path, $file.Name, [IO.Compression.CompressionLevel]::Optimal)
        }
    } finally { $zip.Dispose() }

    # ZIP を読み直し、SHA-256、絶対パス、コミット ID の検査が済んでから配布名に変更する。
    $result = Test-PluginArchive $tempFile $hashes
    # 既定の出力先では、検査済みの ZIP で前回の配布物を置き換える。
    [IO.File]::Move($tempFile, $destination, $useDefaultPath)
    $result
} finally {
    if (Test-Path -LiteralPath $tempFile -PathType Leaf) { Remove-Item -LiteralPath $tempFile }
    $tempDirectory.Delete($true)
}
