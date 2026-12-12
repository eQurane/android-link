#requires -Version 7.2
param([switch]$Offline)
$ErrorActionPreference = 'Stop'
Push-Location (Join-Path $PSScriptRoot '..')
try {
    if (Test-Path .tools/dotnet/dotnet.exe) {
        $env:DOTNET_ROOT = "$PWD\.tools\dotnet"
        $env:PATH = "$env:DOTNET_ROOT;$env:PATH"
        $env:DOTNET_CLI_HOME = "$PWD\.tools"
        $env:NUGET_PACKAGES = "$PWD\.tools\nuget"
    }
    $env:DOTNET_CLI_TELEMETRY_OPTOUT=1
    $out = 'artifacts/AndroidLink'
    $zip = 'artifacts/AndroidLink-1.0.1-win-x64.zip'
    $source = @()
    if ($Offline) { $source = @('-s',"$PWD\.tools\nuget",'-p:NuGetAudit=false') }
    dotnet restore AndroidLink.slnx -m:1 --locked-mode @source
    if ($LASTEXITCODE) { throw 'Restore failed' }
    dotnet test tests/AndroidLink.Tests --no-restore -m:1 -c Release
    if ($LASTEXITCODE) { throw 'Tests failed' }
    dotnet publish src/AndroidLink.WinUI --no-restore -m:1 -c Release -o $out
    if ($LASTEXITCODE) { throw 'Publish failed' }
    foreach ($name in 'AndroidLink.exe','AndroidLink.pri','coreclr.dll','Microsoft.ui.xaml.dll') {
        if (!(Test-Path -LiteralPath "$out/$name")) { throw "Missing $name" }
    }
    Copy-Item -LiteralPath README.md -Destination "$out/README.txt"
    $assets = Get-Content src/AndroidLink.WinUI/obj/project.assets.json -Raw | ConvertFrom-Json -AsHashtable
    $cache = @($assets.packageFolders.Keys)[0]
    $notices = "$out/ThirdPartyNotices.txt"
    'Android Link · Third-party components' | Set-Content -LiteralPath $notices
    $packages = @($assets.libraries.Values | Where-Object type -eq package | ForEach-Object path)
    $runtime = (Get-Content "$out/AndroidLink.runtimeconfig.json" -Raw | ConvertFrom-Json).runtimeOptions.includedFrameworks | Where-Object name -eq Microsoft.NETCore.App
    if ($runtime) { $packages += "microsoft.netcore.app.runtime.win-x64/$($runtime.version)" }
    foreach ($package in ($packages | Sort-Object -Unique)) {
        $folder = Join-Path $cache $package
        "----- $package -----" | Add-Content -LiteralPath $notices
        Get-ChildItem -LiteralPath $folder -File | Where-Object Name -Match '^(LICENSE|NOTICE|THIRD.PARTY.NOTICES|ThirdPartyNotices)\.(txt|md)$' | ForEach-Object {
            Get-Content -LiteralPath $_.FullName -Raw | Add-Content -LiteralPath $notices
        }
    }
    # Package only files emitted by the app build, excluding debug symbols.
    $archive = [IO.Compression.ZipFile]::Open((Join-Path $PWD "$zip.$PID.tmp"),'Create')
    try {
        $root=(Resolve-Path $out).Path
        Get-ChildItem -LiteralPath $out -Recurse -File | Where-Object Extension -ne '.pdb' | ForEach-Object {
            $entry='AndroidLink/'+[IO.Path]::GetRelativePath($root,$_.FullName).Replace('\','/')
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,$_.FullName,$entry,'Optimal')
        }
    } finally { $archive.Dispose() }
    [IO.File]::Move((Join-Path $PWD "$zip.$PID.tmp"),(Join-Path $PWD $zip),$true)
    $hash=(Get-FileHash $zip -Algorithm SHA256).Hash
    "$hash  $(Split-Path $zip -Leaf)" | Set-Content "$zip.sha256" -Encoding ascii
    Get-Item $zip | Select-Object FullName,Length
} finally { Pop-Location }
