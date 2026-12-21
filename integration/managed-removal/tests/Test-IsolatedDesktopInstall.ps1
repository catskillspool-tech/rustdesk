param([Parameter(Mandatory=$true)][string]$SetupPath)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'This destructive lifecycle test is restricted to a disposable GitHub-hosted Windows runner.'
}
. (Join-Path $PSScriptRoot '..\windows\ManagedRemoval.ps1')
. (Join-Path $PSScriptRoot '..\windows\Protect-AgentDirectory.ps1')
$installed = Join-Path $env:ProgramFiles 'Desktop\Desktop.exe'
$key = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Desktop'
if ((Test-Path -LiteralPath $installed) -or (Test-Path -LiteralPath $key)) { throw 'Runner already has Desktop installed.' }

# Never contact production peers. Preseed every profile used by the upstream
# Windows service/import paths before the first invocation of the test client.
$config = "[options]`ncustom-rendezvous-server = '127.0.0.1'`nrelay-server = '127.0.0.1'`napi-server = ''`nallow-auto-update = 'N'`n"
$profiles = @($env:APPDATA, "$env:SystemRoot\ServiceProfiles\LocalService\AppData\Roaming", "$env:SystemRoot\System32\config\systemprofile\AppData\Roaming", "$env:SystemRoot\SysWOW64\config\systemprofile\AppData\Roaming", $env:ProgramData)
foreach ($profile in $profiles) {
    $directory = Join-Path $profile 'Desktop\config'
    $null = New-Item -ItemType Directory -Path $directory -Force
    [IO.File]::WriteAllText((Join-Path $directory 'Desktop2.toml'), $config, (New-Object Text.UTF8Encoding($false)))
}
$null = New-NetFirewallRule -DisplayName 'Desktop CI prevent production connection' -Direction Outbound -Action Block -RemoteAddress '129.213.53.59'
$setup = Start-Process -FilePath (Resolve-Path -LiteralPath $SetupPath).Path -ArgumentList '--silent-install' -WindowStyle Hidden -PassThru
if (-not $setup.WaitForExit(180000)) { throw 'Setup process timed out.' }
$deadline = [DateTime]::UtcNow.AddMinutes(3)
while ((-not (Test-Path -LiteralPath $installed) -or -not (Test-Path -LiteralPath $key) -or -not (Get-Service -Name Desktop -ErrorAction SilentlyContinue)) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Seconds 2 }
if (-not (Test-Path -LiteralPath $installed) -or -not (Test-Path -LiteralPath $key) -or -not (Get-Service -Name Desktop -ErrorAction SilentlyContinue)) { throw 'Installation did not register the expected executable, service and uninstall entry.' }
foreach ($shortcut in @("$env:PUBLIC\Desktop\Desktop.lnk", "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\Desktop", "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\Startup\Desktop Tray.lnk")) {
    if (Test-Path -LiteralPath $shortcut) { throw "Unexpected shortcut: $shortcut" }
}
$startup = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run').'Desktop Tray'
if ($startup -cne ('"' + $installed + '" --tray')) { throw 'Missing visible tray startup registration.' }
$management = Join-Path $env:ProgramData 'CatskillsPoolRemote'
Protect-AgentDirectory $management
Copy-Item -Path (Join-Path $PSScriptRoot '..\windows\*.ps1') -Destination $management
& (Join-Path $management 'Register-ManagedInstall.ps1') -Application Desktop -ExecutablePath $installed -UninstallRegistryKey $key
if (-not $?) { throw 'Managed binding registration failed.' }
$request = [Guid]::NewGuid().ToString()
$deadline = [DateTime]::UtcNow.AddMinutes(3)
do {
    $result = Invoke-ManagedRemoval -RequestId $request -ManifestPath (Join-Path $management 'managed-install.json') -StatePath (Join-Path $management 'uninstall-state.json')
    if ($result.status -eq 'failed' -or $result.status -eq 'restart_required') { throw "Removal requires attention: $($result.error_code), exit=$($result.exit_code), status=$($result.status)" }
    if ($result.status -ne 'confirmed') { Start-Sleep -Seconds 2 }
} until ($result.status -eq 'confirmed' -or [DateTime]::UtcNow -ge $deadline)
if ($result.status -ne 'confirmed') { throw 'Real uninstall did not reach verified completion.' }
if ((Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run').'Desktop Tray') { throw 'Tray startup registration remained after removal.' }
Write-Output 'Verified real setup, absent shortcuts, visible tray startup and registry/service/process/executable removal. No production enrollment performed.'
