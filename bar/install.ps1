# Builds and installs (or updates) tpfan-bar for the current user and starts it at logon. No admin needed:
#   powershell -ExecutionPolicy Bypass -File .\bar\install.ps1
#   powershell -ExecutionPolicy Bypass -File .\bar\install.ps1 -Aot        # NativeAOT (needs the C++ build tools)
#   powershell -ExecutionPolicy Bypass -File .\bar\install.ps1 -Uninstall
# It also removes tpfan-tray (the earlier tray-icon version) if it is installed.
param([switch]$Uninstall, [switch]$Aot)
$ErrorActionPreference = 'Stop'
$dest = "$env:LOCALAPPDATA\Programs\tpfan-bar"
$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'

# Closing the bar's window lets it give the task buttons their width back (a killed bar leaves them narrowed until
# Explorer's next layout, or until the next bar widens them); kill only what is still running after that.
if (Get-Process tpfan-bar -ErrorAction SilentlyContinue) { taskkill /im tpfan-bar.exe | Out-Null }
for ($i = 0; $i -lt 20 -and (Get-Process tpfan-bar -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 100 }
Get-Process tpfan-bar, tpfan-tray -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500
Remove-ItemProperty $run -Name tpfan-tray -ErrorAction SilentlyContinue
Remove-Item "$env:LOCALAPPDATA\Programs\tpfan-tray" -Recurse -Force -ErrorAction SilentlyContinue

if ($Uninstall) {
    Remove-ItemProperty $run -Name tpfan-bar -ErrorAction SilentlyContinue
    Remove-Item $dest -Recurse -Force -ErrorAction SilentlyContinue
    'tpfan-bar removed'
    return
}

$props = if ($Aot) { @('-p:PublishAot=true', '-r', 'win-x64') } else { @() }
dotnet publish $PSScriptRoot -c Release -o $dest --nologo -v quiet @props
if ($LASTEXITCODE) { throw "dotnet publish exit $LASTEXITCODE" }
# The charge-limit toggle talks to the Lenovo PM Service with Lenovo's own RPC client, taken from Vantage's add-ins
# (Lenovo's file, so not in the repo). Without this copy the bar looks for it in the add-ins at run time.
$rpc = Get-ChildItem "$env:ProgramData\Lenovo\Vantage\Addins\*\*\x64\PowerRpcClient.dll" -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if ($rpc) { Copy-Item $rpc.FullName $dest -Force }
else { Write-Warning 'PowerRpcClient.dll not found in Lenovo Vantage''s add-ins: the charge-limit toggle will say n/a' }
Set-ItemProperty $run -Name tpfan-bar -Value "`"$dest\tpfan-bar.exe`""
Start-Process "$dest\tpfan-bar.exe"
"tpfan-bar installed in $dest, starts at logon"
