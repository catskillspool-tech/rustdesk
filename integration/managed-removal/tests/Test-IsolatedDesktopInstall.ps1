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
$stockInstalled = Join-Path $env:ProgramFiles 'RustDesk\RustDesk.exe'
$stockKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\RustDesk'
if ((Test-Path -LiteralPath $stockInstalled) -or (Test-Path -LiteralPath $stockKey)) { throw 'Runner already has an unrelated RustDesk installation; use a fresh runner.' }

# Never contact production peers. Preseed every profile used by the upstream
# Windows service/import paths before the first invocation of the test client.
$config = "[options]`ncustom-rendezvous-server = '127.0.0.1'`nrelay-server = '127.0.0.1'`napi-server = ''`nallow-auto-update = 'N'`n"
$profiles = @($env:APPDATA, "$env:SystemRoot\ServiceProfiles\LocalService\AppData\Roaming", "$env:SystemRoot\System32\config\systemprofile\AppData\Roaming", "$env:SystemRoot\SysWOW64\config\systemprofile\AppData\Roaming", $env:ProgramData)
foreach ($application in @('Desktop','RustDesk')) {
    foreach ($profile in $profiles) {
        $directory = Join-Path $profile "$application\config"
        $null = New-Item -ItemType Directory -Path $directory -Force
        [IO.File]::WriteAllText((Join-Path $directory "$($application)2.toml"), $config, (New-Object Text.UTF8Encoding($false)))
    }
    $program = Join-Path $env:ProgramFiles "$application\$application.exe"
    $null = New-NetFirewallRule -DisplayName "Desktop CI isolate $application" -Direction Outbound -Action Block -Program $program
}
$null = New-NetFirewallRule -DisplayName 'Desktop CI prevent production connection' -Direction Outbound -Action Block -RemoteAddress '129.213.53.59'
$stockSetupPath = Join-Path $env:RUNNER_TEMP 'rustdesk-stock-1.5.5.exe'
Invoke-WebRequest -Uri 'https://github.com/rustdesk/rustdesk/releases/download/1.5.5/rustdesk-1.5.5-x86_64.exe' -OutFile $stockSetupPath -UseBasicParsing
if ((Get-FileHash -LiteralPath $stockSetupPath -Algorithm SHA256).Hash -ine '24102101febd3cecd44a31b015c36221bb21bd5369a580435252b43353888cd9') { throw 'Stock installer digest mismatch.' }
$stockSetup = Start-Process -FilePath $stockSetupPath -ArgumentList '--silent-install' -WindowStyle Hidden -PassThru
if (-not $stockSetup.WaitForExit(180000)) { throw 'Stock test setup timed out.' }
$deadline = [DateTime]::UtcNow.AddMinutes(3)
while ((-not (Test-Path -LiteralPath $stockInstalled) -or -not (Test-Path -LiteralPath $stockKey) -or -not (Get-Service RustDesk -ErrorAction SilentlyContinue)) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Seconds 2 }
if (-not (Test-Path -LiteralPath $stockInstalled) -or -not (Test-Path -LiteralPath $stockKey) -or (Get-Service RustDesk -ErrorAction Stop).Status -ne 'Running') { throw 'Stock RustDesk fixture did not install correctly.' }
$stockHash = (Get-FileHash -LiteralPath $stockInstalled -Algorithm SHA256).Hash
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
if (-not (Test-Path -LiteralPath $stockKey) -or (Get-Service RustDesk -ErrorAction Stop).Status -ne 'Running' -or
    (Get-FileHash -LiteralPath $stockInstalled -Algorithm SHA256).Hash -cne $stockHash) { throw 'The unrelated stock installation was changed.' }
Write-Output 'Verified real setup, absent shortcuts, visible tray startup and registry/service/process/executable removal. The unrelated stock RustDesk installation remains intact. No production enrollment performed.'
