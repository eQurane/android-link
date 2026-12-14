#requires -Version 7.2
[CmdletBinding()]
param([switch]$Offline, [switch]$Bootstrap, [string]$Tag)

$ErrorActionPreference='Stop'
$root=$PSScriptRoot
$tools=Join-Path $root '.tools'
$artifacts=Join-Path $root 'artifacts'
$target='x86_64-pc-windows-gnu'
$env:CARGO_HOME=Join-Path $tools 'cargo'
$env:RUSTUP_HOME=Join-Path $tools 'rustup'
$env:CARGO_TARGET_DIR=Join-Path $tools 'target'
$env:PATH="$env:CARGO_HOME\bin;$tools\mingw64\bin;$env:PATH"
$env:CARGO_NET_OFFLINE=if ($Offline) {'true'} else {'false'}
$null=New-Item -ItemType Directory -Force $tools,$artifacts
function Invoke-Checked([string]$Program, [string[]]$Arguments) {
    & $Program @Arguments
    if ($LASTEXITCODE) {throw "$Program exited with $LASTEXITCODE"}
}
function Get-Verified([string]$Uri,[string]$Destination,[string]$Hash) {
    if (!(Test-Path -LiteralPath $Destination)) {
        if ($Offline) {throw "Missing $Destination"}
        Invoke-Checked curl.exe @('-fLsS','--retry','2',$Uri,'-o',$Destination)
    }
    if ((Get-FileHash -LiteralPath $Destination -Algorithm SHA256).Hash -ne $Hash) {throw "SHA256 mismatch for $Destination"}
}
if ($Bootstrap) {
    if (!(Test-Path "$tools\mingw64\bin\windres.exe")) {
        $url='https://github.com/brechtsanders/winlibs_mingw/releases/download/16.2.0posix-23.1.3-14.0.0-ucrt-r3/winlibs-x86_64-posix-seh-gcc-16.2.0-mingw-w64ucrt-14.0.0-r3.zip'
        Get-Verified $url "$tools\mingw.zip" '3C69305081E4A647144339A936244FCF7D3D9E558319E1AD7BE2CD2886D4B6A1'
        Invoke-Checked tar.exe @('-xf',"$tools\mingw.zip",'-C',$tools)
    }
    if (!(Test-Path "$env:CARGO_HOME\bin\cargo.exe")) {
        if ($Offline) {throw 'Rust installation requires network access'}
        $url="https://static.rust-lang.org/rustup/dist/$target/rustup-init.exe"
        $hash=((Invoke-RestMethod "$url.sha256").Trim() -split '\s+')[0]
        Get-Verified $url "$tools\rustup-init.exe" $hash
        Invoke-Checked "$tools\rustup-init.exe" @('-y','--no-modify-path','--default-host',$target,'--profile','minimal','--default-toolchain','1.100.1','--component','clippy,rustfmt')
    }
}
Push-Location $PSScriptRoot
try {
    if (!(Get-Command cargo.exe -ErrorAction SilentlyContinue) -or !(Get-Command windres.exe -ErrorAction SilentlyContinue)) {throw 'Run publish.ps1 -Bootstrap first'}
    if (!(rustc -vV | Select-String "host: $target")) {throw "Use a native $target toolchain"}
    $metadata = cargo.exe metadata --format-version 1 --no-deps --locked | ConvertFrom-Json
    if ($LASTEXITCODE) {throw 'Cannot read Cargo.toml'}
    $version = $metadata.packages[0].version
    if ($Tag -and $Tag -cne "v$version") {throw "Expected tag v$version, received $Tag"}
    Invoke-Checked cargo.exe @('fmt','--check')
    Invoke-Checked cargo.exe @('test','--release','--locked')
    Invoke-Checked cargo.exe @('clippy','--release','--locked','--all-targets','--','-D','warnings')
    Invoke-Checked cargo.exe @('build','--release','--locked')
    $exe=Join-Path $artifacts 'AndroidLink.exe'
    $zip=Join-Path $artifacts "AndroidLink-$version-win-x64.zip"
    Copy-Item -LiteralPath "$env:CARGO_TARGET_DIR\release\android-link-slint.exe" -Destination $exe
    Compress-Archive -LiteralPath $exe,"$PSScriptRoot\docs\quickstart.md" -DestinationPath $zip -CompressionLevel Optimal -Force
    $hash=(Get-FileHash -LiteralPath $zip).Hash
    Set-Content -LiteralPath "$zip.sha256" -Encoding ascii -Value "$hash  $(Split-Path $zip -Leaf)"
    Get-Item $exe,$zip | Select-Object FullName,Length
} finally { Pop-Location }
