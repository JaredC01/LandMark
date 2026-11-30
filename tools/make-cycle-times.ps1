<#
  Builds LandMark.Core/Resources/cycle-times.json: the cycle time (ms) of every module that can neut, nos or jam
  a ship, from EVE's official ESI (https://esi.evetech.net). Combat alerts use it to know when an effect has ended
  (the module's cycle passed without the log showing it again). Run it when the developers add or rebalances modules:

      pwsh tools/make-cycle-times.ps1

  Ship modules: Energy Neutralizer (group 71), Energy Nosferatu (68), ECM (201). Structure modules: every group
  in the Structure Module category (66) whose name mentions a neutralizer, nosferatu, ECM or a burst projector.
  The value is dogma attribute 73 ("duration"). Nothing is downloaded at run time; the app only reads the file.
#>
$ErrorActionPreference = 'Stop'
$esi = 'https://esi.evetech.net/latest'
$headers = @{ 'User-Agent' = 'LandMark cycle-time table builder' }
$out = Join-Path $PSScriptRoot '..\LandMark.Core\Resources\cycle-times.json'

function Get-Esi($path) {
    for ($try = 1; ; $try++) {
        try { return Invoke-RestMethod "$esi$path" -Headers $headers }
        catch { if ($try -ge 4) { throw }; Start-Sleep -Seconds (2 * $try) }
    }
}

$groups = [System.Collections.Generic.List[int]]::new()
71, 68, 201 | ForEach-Object { $groups.Add($_) }
foreach ($gid in (Get-Esi '/universe/categories/66/').groups) {
    $g = Get-Esi "/universe/groups/$gid/"
    if ($g.name -match 'Neutraliz|Nosferatu|ECM|Burst' -and $g.name -notmatch 'Rig') { Write-Host "Structure group $gid $($g.name)"; $groups.Add($gid) }
}

$table = [ordered]@{}
foreach ($gid in $groups) {
    $g = Get-Esi "/universe/groups/$gid/"
    foreach ($id in $g.types) {
        $t = Get-Esi "/universe/types/$id/"
        $d = ($t.dogma_attributes | Where-Object attribute_id -eq 73 | Select-Object -First 1).value
        if ($d -gt 0) { $table[$t.name] = [int]$d }
    }
    Write-Host ("{0,-40} {1,4} types" -f $g.name, $g.types.Count)
}

$sorted = [ordered]@{}
foreach ($k in ($table.Keys | Sort-Object)) { $sorted[$k] = $table[$k] }
New-Item -ItemType Directory -Force (Split-Path $out) | Out-Null
[ordered]@{ source = 'EVE ESI (esi.evetech.net), dogma attribute 73 (duration, ms)'; built = (Get-Date -Format 'yyyy-MM-dd'); modules = $sorted } |
    ConvertTo-Json -Depth 3 | Set-Content -Encoding utf8 $out
Write-Host "Wrote $($sorted.Count) modules to $out"
