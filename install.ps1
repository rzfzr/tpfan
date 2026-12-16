# Builds and installs or updates the tpfan service and its config. Run elevated from the repo root:
#   powershell -ExecutionPolicy Bypass -File .\install.ps1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dest = 'C:\Program Files\tpfan'
$data = 'C:\ProgramData\tpfan'
Start-Transcript "$root\install.log" -Force | Out-Null
trap { "FAILED: $_"; Stop-Transcript | Out-Null; exit 1 }

if (-not (Test-Path 'C:\Program Files\PawnIO\PawnIOLib.dll')) { throw 'PawnIO is not installed (https://pawnio.eu)' }
# Always rebuilt, so an install never ships a publish\ older than the source
dotnet publish "$root\src" -c Release -o "$root\publish" --nologo -v quiet --disable-build-servers
if ($LASTEXITCODE) { throw "dotnet publish exit $LASTEXITCODE" }

# Config: the repo's config.json replaces the live one, keeping the live "Mode" (tpfan-bar rewrites it on a click) if
# the new config still has that mode. Checked before the service stops, so a bad config leaves everything as it was.
$cfg = "$data\config.json"
$utf8 = New-Object System.Text.UTF8Encoding $false
$new = [IO.File]::ReadAllText("$root\config.json")
$old = if (Test-Path $cfg) { [IO.File]::ReadAllText($cfg) }
$modeRx = '("Mode"\s*:\s*")([^"]*)(")'
$live = if ($old) { [regex]::Match($old, $modeRx) }
if ($live.Success -and $new -match ('"Name"\s*:\s*"' + [regex]::Escape($live.Groups[2].Value) + '"')) {
    $new = ([regex]$modeRx).Replace($new, '${1}' + $live.Groups[2].Value.Replace('$', '$$') + '${3}', 1)
}
$tmp = [IO.Path]::GetTempFileName()
[IO.File]::WriteAllText($tmp, $new, $utf8)
& "$root\publish\tpfan.exe" check $tmp
$bad = $LASTEXITCODE
Remove-Item $tmp
if ($bad) { throw "the repo's config.json is invalid; nothing was changed" }

# Another fan controller fighting over EC register 0x2F would make both useless
Get-Process TPFanControl -ErrorAction SilentlyContinue | ForEach-Object { "stopping $($_.Name)"; $_ | Stop-Process -Force }

if (Get-Service tpfan -ErrorAction SilentlyContinue) { Stop-Service tpfan -Force; Start-Sleep 2 }
New-Item -ItemType Directory -Force $dest, $data | Out-Null
Copy-Item "$root\publish\*" $dest -Recurse -Force
Copy-Item "$root\uninstall.ps1" $dest -Force

# A live config that differs is kept as config.json.bak. Written in place, so the file keeps its permissions.
if ($old -eq $null) { 'config created' }
elseif ($old -ne $new) { Copy-Item $cfg "$cfg.bak" -Force; 'config updated (previous one in config.json.bak)' }
else { 'config unchanged' }
[IO.File]::WriteAllText($cfg, $new, $utf8)
icacls $cfg /grant '*S-1-5-32-545:M' | Out-Null

if (-not (Get-Service tpfan -ErrorAction SilentlyContinue)) {
    New-Service -Name tpfan -BinaryPathName "`"$dest\tpfan.exe`" service" -StartupType Automatic -DependsOn PawnIO `
        -DisplayName 'tpfan (ThinkPad fan control)' `
        -Description "Hybrid fan control: BIOS auto in the normal range, faster steps above it. Config: $data\config.json" | Out-Null
} else {
    sc.exe config tpfan depend= PawnIO | Out-Null
}
sc.exe failure tpfan reset= 86400 actions= restart/5000/restart/5000/restart/30000 | Out-Null
Start-Service tpfan
Start-Sleep 3
Get-Service tpfan | Format-Table -AutoSize Name, Status, StartType
Get-Content "$data\tpfan.log" -Tail 3
Get-Content "$data\status.txt"
Stop-Transcript | Out-Null
