$ErrorActionPreference = 'Stop'

# PATH の FXC を優先し、見つからない場合は登録済みの Windows SDK を調べる。
$command = Get-Command fxc.exe -ErrorAction SilentlyContinue
if ($command) {
    $command.Source
    exit 0
}

$sdkRoot = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots' `
    -Name KitsRoot10 -ErrorAction SilentlyContinue).KitsRoot10
if (-not $sdkRoot) {
    throw 'FXC was not found. Install the Windows 10 SDK or supply FxcPath to MSBuild.'
}

$architecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
# OS のアーキテクチャに合う FXC を、SDK の版が新しい順に探す。
$candidate = Get-ChildItem -LiteralPath (Join-Path $sdkRoot 'bin') -Directory -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
    Sort-Object { [Version]$_.Name } -Descending |
    ForEach-Object { Join-Path $_.FullName "$architecture\fxc.exe" } |
    Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
    Select-Object -First 1

if (-not $candidate) {
    throw 'FXC was not found. Install the Windows 10 SDK or supply FxcPath to MSBuild.'
}
$candidate
