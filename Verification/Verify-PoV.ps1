param(
    [Parameter(Mandatory)] [string]$BepInExPath,
    [string]$PoVDll,
    [string]$PluginDll = "$PSScriptRoot\..\bin\Debug\YouAreNotWorthy.dll",
    [string]$ManagedPath = 'C:\Program Files (x86)\Steam\steamapps\common\Valheim\valheim_Data\Managed',
    [string]$CoahDll
)
$ErrorActionPreference = 'Stop'
if (!$PoVDll) {
    $PoVDll = Join-Path $BepInExPath 'plugins\treextr-PathOfValheiman\PathOfValheiman\PathOfValheiman.dll'
}
$bep = (Resolve-Path -LiteralPath $BepInExPath).Path
$managed = (Resolve-Path -LiteralPath $ManagedPath).Path
$plugin = (Resolve-Path -LiteralPath $PluginDll).Path
$pov = (Resolve-Path -LiteralPath $PoVDll).Path
$project = Join-Path $PSScriptRoot 'PoVVerification'
$verifier = Join-Path $project 'bin\Debug\net48\YNW.PoVVerification.exe'
dotnet build "$project\PoVVerification.csproj" -c Debug "-p:BepInExPath=$bep"
if ($LASTEXITCODE -ne 0) { throw 'Verifier build failed.' }

Get-FileHash -LiteralPath $plugin, $pov, "$bep\core\0Harmony.dll", "$managed\assembly_valheim.dll" |
    ForEach-Object { Write-Output "$($_.Hash)  $($_.Path)" }
foreach ($case in 'ynw-only','ynw-first','pov-first','partial','rebuild','changed-award','changed-purchase') {
    & $verifier $case $managed $bep $plugin $pov
    if ($LASTEXITCODE -ne 0) { throw "PoV verification failed ($case, exit code $LASTEXITCODE)." }
}
if ($CoahDll) {
    $coah = (Resolve-Path -LiteralPath $CoahDll).Path
    Get-FileHash -LiteralPath $coah | ForEach-Object { Write-Output "$($_.Hash)  $($_.Path)" }
    foreach ($case in 'coah-only','coah-first','coah-partial','coah-rebuild','coah-changed','coah-gate','coah-pov') {
        & $verifier $case $managed $bep $plugin $pov $coah
        if ($LASTEXITCODE -ne 0) { throw "COAH verification failed ($case, exit code $LASTEXITCODE)." }
    }
}
