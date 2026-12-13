<#
.SYNOPSIS
同じソースの隔離コピーに固定ガンマを 0、10、100 件追加し、配布シェーダーが変化しないことを確認する。
各条件の一覧を artifacts/test-runs/shader-growth-<識別子>/ に残す。製品の出力先には書き込まない。

.PARAMETER Ymm4Directory
ビルドで参照する YMM4 Lite の展開先。

.EXAMPLE
./tools/verification/Test-ShaderDefinitionGrowth.ps1 -Ymm4Directory D:/hosts/YMM4Lite
#>
param(
    [Parameter(Mandatory)][string] $Ymm4Directory
)

$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$reference = (Resolve-Path -LiteralPath $Ymm4Directory).Path.Replace('\', '/').TrimEnd('/') + '/'
$run = Join-Path $repository ('artifacts/test-runs/shader-growth-' + [guid]::NewGuid().ToString('N').Substring(0, 12))
$snapshot = Join-Path $run 'source'

function Copy-ShaderBuildInputs([string] $Source, [string] $Destination) {
    $null = New-Item -ItemType Directory -Path $Destination
    Copy-Item -LiteralPath (Join-Path $Source 'YMM4ColorManagementPlugin.slnx') -Destination $Destination
    foreach ($directory in 'src', 'assets', 'tools/build', 'tools/packaging', 'tools/verification/BuildVerification') {
        $from = Join-Path $Source $directory
        $to = Join-Path $Destination $directory
        robocopy $from $to /E /XJ /XD bin obj /R:1 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "Copy failed for $from (exit $LASTEXITCODE)." }
    }
}

function Add-GammaPresets([string] $Tree, [int] $Count) {
    $directory = Join-Path $Tree 'src/YMM4ColorManagementPlugin/ColorModel/Presets/v1/transfers'
    $preset = Get-Content -LiteralPath (Join-Path $directory 'gamma-2.4.json') -Raw | ConvertFrom-Json
    for ($i = 1; $i -le $Count; $i++) {
        $preset.id = "shader-test-gamma-$i"
        $preset.displayName = "Test Gamma $i"
        $preset.fixedGamma = 1 + $i / 100
        $path = Join-Path $directory ($preset.id + '.json')
        if (Test-Path -LiteralPath $path) { throw "Preset already exists: $path" }
        $preset | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $path -Encoding utf8
    }
}

function Test-ShaderInventory($Baseline, $Candidate, [int] $Count) {
    if ($Candidate.TransferCount -ne $Baseline.TransferCount + $Count) {
        throw "Expected $Count extra transfer resources, found $($Candidate.TransferCount - $Baseline.TransferCount)."
    }
    $changes = Compare-Object $Baseline.Shaders $Candidate.Shaders -CaseSensitive -Property Dll, Resource, Profile, Bytes, Sha256
    if ($changes) {
        $details = $changes | Format-List | Out-String
        throw "Shader inventory changed with $Count extra presets (<= baseline, => candidate).$details"
    }
    Write-Output "PASS $Count extra presets, $($Candidate.Shaders.Count) unchanged shaders."
}

$null = New-Item -ItemType Directory -Path $run
Write-Output "Shader reports: $run"
try {
    # 同一時点のソースを使い、前の条件で生成したバイトコードを増分ビルドで再利用しない。
    Copy-ShaderBuildInputs $repository $snapshot
    foreach ($count in 0, 10, 100) {
        $tree = Join-Path $snapshot "case-$count"
        Copy-ShaderBuildInputs $snapshot $tree
        Add-GammaPresets $tree $count
        $solution = Join-Path $tree 'YMM4ColorManagementPlugin.slnx'
        dotnet build $solution -c Release "-p:YMM4DirPath=$reference" -p:SkipYmm4Copy=true -m:1 -v:q --disable-build-servers
        if ($LASTEXITCODE -ne 0) { throw "Product build failed with $count extra presets (exit $LASTEXITCODE)." }
        $gate = Join-Path $tree 'tools/verification/BuildVerification'
        dotnet build $gate -c Release -m:1 -v:q --disable-build-servers
        if ($LASTEXITCODE -ne 0) { throw "Inventory build failed (exit $LASTEXITCODE)." }
        $gateDll = Join-Path $tree 'artifacts/test-build/bin/YMM4ColorManagementPlugin.BuildVerification/Release/net11.0/YMM4ColorManagementPlugin.BuildVerification.dll'
        dotnet $gateDll --shader-inventory
        if ($LASTEXITCODE -ne 0) { throw "Shader inventory failed with $count extra presets (exit $LASTEXITCODE)." }
        $output = Join-Path $run "$count.json"
        Copy-Item -LiteralPath (Join-Path $tree 'artifacts/test-runs/shader-inventory.json') -Destination $output
        $report = Get-Content -LiteralPath $output -Raw | ConvertFrom-Json
        if ($count -eq 0) {
            $baseline = $report
        } else {
            Test-ShaderInventory $baseline $report $count
        }
    }
} finally {
    if (Test-Path -LiteralPath $snapshot) {
        $temporary = Get-Item -LiteralPath $snapshot -Force
        if ($temporary.Parent.FullName -ne $run -or ($temporary.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Unexpected shader test source directory: $snapshot"
        }
        Remove-Item -LiteralPath $temporary.FullName -Recurse -Force
    }
}
