param([Parameter(Mandatory)][string]$ModPath)

$ErrorActionPreference = 'Stop'
$manifest = [xml](Get-Content -Raw -LiteralPath (Join-Path $ModPath 'About/About.xml'))
$folders = [xml](Get-Content -Raw -LiteralPath (Join-Path $ModPath 'LoadFolders.xml'))
$expectedDependencies = 'brrainz.harmony', 'rimworld.multiplayer'
if ($manifest.ModMetaData.packageId -ne 'zanozadisgord.mapsimlod' -or
    (Compare-Object @($manifest.ModMetaData.modDependencies.li.packageId) $expectedDependencies)) {
    throw 'Unexpected package identity or mandatory dependencies'
}

$expectedBase = 'MapSimLod.dll', 'RimParallel.dll', 'RimworldMultiplayerAbandoned.dll',
    'RimworldMultiplayerOfflinePause.dll', 'RimworldMultiplayerQuests.dll', 'RimworldMultiplayer.Api.v11.dll'
$base = @(Get-ChildItem (Join-Path $ModPath 'Assemblies') -Filter '*.dll' -File | Select-Object -ExpandProperty Name)
if ($base.Count -ne $expectedBase.Count -or (Compare-Object $base $expectedBase)) {
    throw 'Unexpected base assemblies'
}

$expectedIntegrations = @{
    'poupun.isekaidungeonsaddon' = @('Integrations/Isekai', 'IsekaiDungeonsMultiplayer.dll')
    'jellycreative.amanaodyssey' = @('Integrations/Mana', 'ManaOdysseyClockFix.dll')
    'vengie.edbpreparecarefullyexpanded' = @('Integrations/PrepareCarefully', 'PrepareCarefullyPresetMp.dll')
}
$entries = @($folders.loadFolders.'v1.7'.li)
if ($entries.Count -ne 4 -or $entries[0] -ne '/') { throw 'Unexpected load folders' }
foreach ($entry in $entries[1..3]) {
    $expected = $expectedIntegrations[$entry.IfModActive]
    if (!$expected -or $entry.InnerText -ne $expected[0]) { throw "Unexpected load condition: $entry" }
    $dll = @(Get-ChildItem (Join-Path $ModPath "$($expected[0])/Assemblies") -Filter '*.dll' -File)
    if ($dll.Count -ne 1 -or $dll[0].Name -ne $expected[1]) { throw "Unexpected integration assembly: $entry" }
    $expectedIntegrations.Remove($entry.IfModActive)
}

$definitions = [xml](Get-Content -Raw -LiteralPath (Join-Path $ModPath 'Defs/WorldObjectDefs/AbandonedColonies.xml'))
if ('RMA_AbandonedColony' -notin @($definitions.Defs.WorldObjectDef.defName)) {
    throw 'Legacy ruin definition is missing'
}
Write-Output 'Package metadata, dependency gates, assembly layout and legacy ruin definition verified.'
