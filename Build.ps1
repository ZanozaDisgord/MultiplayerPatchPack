param(
    [Parameter(Mandatory)][string]$MultiplayerApi,
    [Parameter(Mandatory)][string]$ManaOdysseyAssembly,
    [Parameter(Mandatory)][string]$PrepareCarefullyAssembly
)

$ErrorActionPreference = 'Stop'
$MultiplayerApi = (Resolve-Path -LiteralPath $MultiplayerApi).Path
$ManaOdysseyAssembly = (Resolve-Path -LiteralPath $ManaOdysseyAssembly).Path
$PrepareCarefullyAssembly = (Resolve-Path -LiteralPath $PrepareCarefullyAssembly).Path
$artifacts = Join-Path $PSScriptRoot 'artifacts'
$stage = Join-Path $artifacts ([Guid]::NewGuid().ToString('N'))
$mod = Join-Path $stage 'MultiplayerPatchPack'

$targets = [ordered]@{
    MapSimLod = 'Assemblies'
    RimParallel = 'Assemblies'
    RimworldMultiplayerAbandoned = 'Assemblies'
    RimworldMultiplayerOfflinePause = 'Assemblies'
    RimworldMultiplayerQuests = 'Assemblies'
    IsekaiDungeonsMultiplayer = 'Integrations/Isekai/Assemblies'
    ManaOdysseyClockFix = 'Integrations/Mana/Assemblies'
    PrepareCarefullyPresetMp = 'Integrations/PrepareCarefully/Assemblies'
}

New-Item -ItemType Directory -Path $mod -Force | Out-Null
foreach ($item in 'About', 'Defs', 'Languages', 'LoadFolders.xml', 'LICENSE', 'Licenses', 'NOTICE', 'README.md', 'MIGRATION.md') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $item) -Destination $mod -Recurse
}
foreach ($target in $targets.GetEnumerator()) {
    $assembly = $target.Key
    $project = Join-Path $PSScriptRoot "Source/$assembly/$assembly.csproj"
    $destination = Join-Path $mod $target.Value
    $buildOutput = Join-Path $stage $assembly
    dotnet build $project -c Release -o $buildOutput --nologo -p:NuGetAudit=false `
        "-p:MultiplayerApi=$MultiplayerApi" "-p:ManaOdysseyAssembly=$ManaOdysseyAssembly" `
        "-p:PrepareCarefullyAssembly=$PrepareCarefullyAssembly"
    if ($LASTEXITCODE -ne 0) { throw "Build failed for $assembly" }

    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $buildOutput "$assembly.dll") -Destination $destination
}
Copy-Item -LiteralPath $MultiplayerApi -Destination (Join-Path $mod 'Assemblies/RimworldMultiplayer.Api.v11.dll')
& (Join-Path $PSScriptRoot 'Tests/Test-Package.ps1') -ModPath $mod

$zip = Join-Path $artifacts 'MultiplayerPatchPack-8.0.0.zip'
Compress-Archive -Path $mod -DestinationPath $zip -Force
Write-Output $zip
