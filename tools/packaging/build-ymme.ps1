<#
.SYNOPSIS
Release ビルドを実行し、検査済みの .ymme を dist に出力する。

.PARAMETER Ymm4Directory
参照する YMM4 Lite の展開先。省略時は通常ビルドの YMM4DirPath 設定を使う。

.PARAMETER PrivateValuesFile
配布物に含めない値を記した UTF-8 ファイル。梱包時の検査に渡す。

.EXAMPLE
./tools/packaging/build-ymme.ps1
#>
param(
    [ValidateNotNullOrEmpty()][string] $Ymm4Directory,
    [ValidateNotNullOrEmpty()][string] $PrivateValuesFile
)

$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$buildArguments = @('build', 'YMM4ColorManagementPlugin.slnx', '-c', 'Release', '-p:SkipYmm4Copy=true', '-m:1')
if ($PSBoundParameters.ContainsKey('Ymm4Directory')) {
    $reference = (Resolve-Path -LiteralPath $Ymm4Directory).Path.Replace('\', '/').TrimEnd('/') + '/'
    $buildArguments += "-p:YMM4DirPath=$reference"
}

# リポジトリの SDK 設定でビルドし、検査用ファイルの相対パスは呼び出し元を基準にする。
Push-Location -LiteralPath $repository
try {
    dotnet @buildArguments
    if ($LASTEXITCODE -ne 0) { throw "Release build failed (exit $LASTEXITCODE)." }
} finally {
    Pop-Location
}

$packageArguments = @{}
if ($PSBoundParameters.ContainsKey('PrivateValuesFile')) {
    $packageArguments.PrivateValuesFile = $PrivateValuesFile
}
& (Join-Path $PSScriptRoot 'create-ymme.ps1') @packageArguments
