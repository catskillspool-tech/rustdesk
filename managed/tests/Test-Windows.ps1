param([Parameter(Mandatory=$true)][string]$PackageDirectory)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Disposable GitHub Windows runner required.' }
$package = (Resolve-Path -LiteralPath $PackageDirectory).Path
$setup = Join-Path $package 'Desktop-Custom-Review-1.5.5.2-R3.exe'
$launcher = Join-Path $package 'Desktop-Custom-R3.bat'
& $launcher --verify-only
if ($LASTEXITCODE -ne 0) { throw 'Review launcher verification failed.' }
$fixture = New-Item -ItemType Directory -Path (Join-Path $env:RUNNER_TEMP 'bad-r3')
Copy-Item $launcher $fixture.FullName
$copy = Join-Path $fixture.FullName 'Desktop-Custom-R3.bat'
& $copy --verify-only
if ($LASTEXITCODE -ne 1) { throw 'Missing EXE accepted.' }
Set-Content (Join-Path $fixture.FullName (Split-Path $setup -Leaf)) 'changed'
& $copy --verify-only
if ($LASTEXITCODE -ne 1) { throw 'Changed EXE accepted.' }
$global:LASTEXITCODE=0
$tests = Join-Path $package 'ManagedTests.exe'
$app = Join-Path $env:ProgramFiles 'Desktop\Desktop.exe'
$stock = Join-Path $env:ProgramFiles 'RustDesk\RustDesk.exe'
$component = Join-Path $env:ProgramFiles 'DesktopRemoteManagement\DesktopManager.exe'
$state = Join-Path $env:ProgramData 'DesktopRemoteManagement'
if ((Test-Path $app) -or (Test-Path $stock) -or (Test-Path $component) -or (Test-Path $state)) { throw 'Use a clean VM.' }
function Run-Checked([string]$File,[string]$Arguments,[int]$Timeout=240000) {
    Write-Output ('Running '+[IO.Path]::GetFileName($File)+' '+$Arguments)
    $process = Start-Process -FilePath $File -ArgumentList $Arguments -PassThru -WindowStyle Hidden
    if (-not $process.WaitForExit($Timeout)) { throw 'Test child timed out; no competing operation was started.' }
    if ($process.ExitCode -ne 0) {
        foreach($diagnostic in @((Join-Path $state 'setup-error.json'),(Join-Path $package 'LastVmResult.json'))) { if(Test-Path $diagnostic) {Get-Content $diagnostic} }
        Get-CimInstance Win32_Process -Filter "Name='Desktop.exe'" | Select-Object ProcessId,ExecutablePath | Format-Table | Out-String | Write-Output
        if(Test-Path 'HKLM:\SYSTEM\CurrentControlSet\Services\Desktop') { (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Services\Desktop').ImagePath | Write-Output }
        throw ('Test child '+[IO.Path]::GetFileName($File)+' failed with exit ' + $process.ExitCode)
    }
}
function Uninstall-Native {
    $process=Start-Process -FilePath $app -ArgumentList '--uninstall' -PassThru -WindowStyle Hidden
    if(-not $process.WaitForExit(120000)) { throw 'Local uninstaller launcher timed out.' }
    # Native removal can terminate its own EXE launcher. The checks below,
    # rather than that launcher's exit code, establish actual removal.
}
function Wait-Fixture([string]$File,[string]$Name) {
    $deadline=[DateTime]::UtcNow.AddMinutes(3)
    do {
        $service=Get-Service $Name -ErrorAction SilentlyContinue
        $maintenance=@(Get-CimInstance Win32_Process -Filter ("Name='"+$Name+".exe'") | Where-Object { $_.CommandLine -match '(?:^|\s)--(?:silent-install|update)(?:\s|$)' })
        if((Test-Path $File) -and (Test-Path ("HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\"+$Name)) -and $service -and $service.Status -eq 'Running' -and $maintenance.Count -eq 0) { return }
        Start-Sleep -Seconds 2
    } while([DateTime]::UtcNow -lt $deadline)
    throw ('Fixture installation did not complete: '+$Name)
}
function Run-SystemTest([string]$Arguments) {
    $taskName='DesktopDisposableMockRemoval'
    if($Arguments -notin @('--vm-remove','--vm-result-retry','--vm-receipt')) {throw 'Unknown disposable SYSTEM test.'}
    $systemScript=Join-Path $package 'Run-SystemFixture.ps1'
    @"
`$env:GITHUB_ACTIONS='true'
`$env:RUNNER_ENVIRONMENT='github-hosted'
& '$($tests.Replace("'","''"))' '$Arguments'
exit `$LASTEXITCODE
"@ | Set-Content -LiteralPath $systemScript
    $action=New-ScheduledTaskAction -Execute (Join-Path $PSHOME 'powershell.exe') -Argument ('-NoProfile -NonInteractive -File "'+$systemScript+'"')
    $principal=New-ScheduledTaskPrincipal -UserId 'S-1-5-18' -LogonType ServiceAccount -RunLevel Highest
    $null=Register-ScheduledTask -TaskName $taskName -Action $action -Principal $principal -Force
    try {
        $started=Get-Date
        Start-ScheduledTask -TaskName $taskName
        $deadline=[DateTime]::UtcNow.AddMinutes(7)
        do {
            Start-Sleep -Seconds 1
            $task=Get-ScheduledTask -TaskName $taskName
            $info=Get-ScheduledTaskInfo -TaskName $taskName
        } until(($info.LastRunTime -ge $started.AddSeconds(-2) -and $task.State -eq 'Ready') -or [DateTime]::UtcNow -ge $deadline)
        if($task.State -ne 'Ready' -or $info.LastTaskResult -ne 0) {
            $result=Join-Path $package 'LastVmResult.json'
            if(Test-Path $result) { Get-Content $result }
            throw ('SYSTEM lifecycle assertion failed or timed out, code '+$info.LastTaskResult)
        }
    } finally { Unregister-ScheduledTask -TaskName $taskName -Confirm:$false }
}
# Block live traffic before either native application starts. Keep stock and
# branded identities/configurations separate; no production devices are used.
$config = "[options]`ncustom-rendezvous-server = '127.0.0.1'`nrelay-server = '127.0.0.1'`napi-server = ''`napprove-mode = 'click'`ndirect-server = 'Y'`nallow-auto-update = 'N'`n"
$profiles = @($env:APPDATA,"$env:WINDIR\ServiceProfiles\LocalService\AppData\Roaming","$env:WINDIR\System32\config\systemprofile\AppData\Roaming","$env:WINDIR\SysWOW64\config\systemprofile\AppData\Roaming",$env:ProgramData)
foreach($name in @('Desktop','RustDesk')) {
    foreach($profile in $profiles) {
        $directory=Join-Path $profile "$name\config"; $null=New-Item -ItemType Directory -Path $directory -Force
        [IO.File]::WriteAllText((Join-Path $directory "$($name)2.toml"),$config,(New-Object Text.UTF8Encoding($false)))
    }
    foreach($direction in @('Inbound','Outbound')) {
        $null=New-NetFirewallRule -DisplayName "Desktop managed test isolate $name $direction" -Direction $direction -Action Block -Program (Join-Path $env:ProgramFiles "$name\$name.exe") -RemoteAddress @('0.0.0.0-126.255.255.255','128.0.0.0-255.255.255.255','::2-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff')
    }
}
$null=New-NetFirewallRule -DisplayName 'Desktop test isolate manager' -Direction Outbound -Action Block -Program $component
$null=New-NetFirewallRule -DisplayName 'Desktop test isolate production server' -Direction Outbound -Action Block -RemoteAddress '129.213.53.59'
$stockSetup=Join-Path $env:RUNNER_TEMP 'stock-fixture.exe'
Invoke-WebRequest 'https://github.com/rustdesk/rustdesk/releases/download/1.5.5/rustdesk-1.5.5-x86_64.exe' -OutFile $stockSetup -UseBasicParsing
if((Get-FileHash $stockSetup -Algorithm SHA256).Hash -ine '24102101febd3cecd44a31b015c36221bb21bd5369a580435252b43353888cd9') { throw 'Stock fixture hash mismatch.' }
$invalid = Start-Process -FilePath $setup -ArgumentList '--quiet' -PassThru -WindowStyle Hidden
if (-not $invalid.WaitForExit(30000) -or $invalid.ExitCode -ne 87 -or (Test-Path $app)) { throw 'Unexpected silent setup behavior.' }
Run-Checked $stockSetup '--silent-install'
Wait-Fixture $stock 'RustDesk'
$stockHash=(Get-FileHash $stock -Algorithm SHA256).Hash
# The reviewed 1.5.5.1 needs a deliberate maintenance window. Its profiles and
# real identity are checked by the new payload's canonical configuration audit.
Run-Checked (Join-Path $package 'LegacySetup.exe') '--silent-install'
Wait-Fixture $app 'Desktop'
Stop-Service Desktop -ErrorAction Stop
foreach($process in @(Get-Process Desktop -ErrorAction SilentlyContinue)) { if($process.Path -ieq $app) { Stop-Process -Id $process.Id -Force; if(-not $process.WaitForExit(30000)) {throw 'Legacy fixture process did not exit.'} } }
Run-Checked $tests '--vm-viewer'
if((Get-Item $app).VersionInfo.ProductVersion -ne '1.5.5.2') { throw 'Legacy maintenance migration failed.' }
Uninstall-Native
$deadline=[DateTime]::UtcNow.AddSeconds(90)
while(((Test-Path $app) -or (Test-Path $component)) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Seconds 2 }
if((Test-Path $app) -or (Test-Path $component)) { throw 'Legacy migration fixture cleanup incomplete.' }
Run-Checked $tests '--vm-viewer'
if(-not(Test-Path $app) -or -not(Test-Path $component)) { throw 'Bundled installation incomplete.' }
if((Get-FileHash $component -Algorithm SHA256).Hash -cne (Get-FileHash (Join-Path $package 'DesktopManager.exe') -Algorithm SHA256).Hash) { throw 'Installed management component does not match the embedded build.' }
if((Get-Item $app).VersionInfo.ProductVersion -ne '1.5.5.2') { throw 'Installed PE version mismatch.' }
if((Get-ItemProperty 'HKLM:\SOFTWARE\DesktopRemote\Management').Mode -ne 'viewer') { throw 'Fresh install enabled incoming management.' }
if(Test-Path (Join-Path $state 'enrollment.dpapi')) { throw 'Viewer was enrolled without consent.' }
if(Get-Service DesktopRemoteManagement -ErrorAction SilentlyContinue) { throw 'No-weekly viewer unexpectedly started management service.' }
foreach($shortcut in @("$env:PUBLIC\Desktop\Desktop.lnk","$env:ProgramData\Microsoft\Windows\Start Menu\Programs\Desktop","$env:ProgramData\Microsoft\Windows\Start Menu\Programs\Startup\Desktop Tray.lnk")) { if(Test-Path $shortcut) { throw 'Unexpected shortcut.' } }
if((Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run').'Desktop Tray' -cne ('"'+$app+'" --tray')) { throw 'Visible tray startup missing.' }
if(-not(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Desktop').UninstallString) { throw 'Windows uninstall missing.' }
$uninstall=Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Desktop'
if($uninstall.SystemComponent -eq 1 -or $uninstall.NoRemove -eq 1) { throw 'Windows uninstall was hidden or disabled.' }
$desktopHandler=(Get-ItemProperty 'Registry::HKEY_CLASSES_ROOT\desktop\shell\open\command').'(default)'
$stockHandler=(Get-ItemProperty 'Registry::HKEY_CLASSES_ROOT\rustdesk\shell\open\command').'(default)'
if(-not $desktopHandler.Contains($app) -or -not $stockHandler.Contains($stock)) { throw 'Viewer-side launch handlers were not kept separate.' }
Run-Checked $tests '--pure'
Run-Checked $tests '--screenshots'
$nativeConnectionError=$null
try { & (Join-Path $PSScriptRoot 'Test-NativeConnection.ps1') -HarnessPath $tests }
catch {
    $nativeConnectionError=$_.Exception.Message
    Write-Output ('Native connection test failed; retaining its failure while testing the remaining lifecycle: '+$nativeConnectionError)
    foreach($process in @(Get-Process Desktop -ErrorAction SilentlyContinue)) { if($process.Path -ieq $app) {Stop-Process -Id $process.Id -Force; $null=$process.WaitForExit(30000)} }
}
Run-Checked $tests '--vm-pair'
if((Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Desktop').DisplayVersion -ne '1.5.5.2') { throw 'Pairing truncated the Installed apps version.' }
# Stop the network transport service while the in-process mock owns check-ins.
Stop-Service DesktopRemoteManagement -ErrorAction Stop
Run-Checked $tests '--vm-viewer'
Stop-Service DesktopRemoteManagement -ErrorAction Stop
Stop-Service Desktop -ErrorAction Stop
foreach($process in @(Get-Process Desktop -ErrorAction SilentlyContinue)) { if($process.Path -ieq $app) { Stop-Process -Id $process.Id -Force } }
Run-Checked $tests '--vm-rollback'
Run-Checked $tests '--vm-binding'
Run-SystemTest '--vm-remove'
Run-SystemTest '--vm-result-retry'
Run-SystemTest '--vm-receipt'
$deadline=[DateTime]::UtcNow.AddSeconds(90)
while(((Test-Path $component) -or (Test-Path (Join-Path $state 'enrollment.dpapi')) -or (Get-Service DesktopRemoteManagement -ErrorAction SilentlyContinue) -or (Get-Process DesktopManager -ErrorAction SilentlyContinue)) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Seconds 2 }
if(Test-Path $app) { throw 'Native executable remained.' }
if(Get-Service Desktop -ErrorAction SilentlyContinue) { throw 'Native service remained.' }
if(Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Desktop') { throw 'Native uninstall entry remained.' }
if(Test-Path $component) { throw 'Independent reporter cleanup incomplete.' }
if((Test-Path (Join-Path $state 'enrollment.dpapi')) -or (Get-Service DesktopRemoteManagement -ErrorAction SilentlyContinue) -or (Get-Process DesktopManager -ErrorAction SilentlyContinue)) { throw 'Reporter service, process or credential remained after acknowledgment.' }
if(-not(Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\RustDesk') -or (Get-FileHash $stock -Algorithm SHA256).Hash -cne $stockHash -or (Get-Service RustDesk).Status -ne 'Running') { throw 'Unrelated stock installation changed.' }
# Verify standalone Windows uninstall without any portal credential/connection.
Run-Checked $tests '--vm-viewer'
Uninstall-Native
$deadline=[DateTime]::UtcNow.AddSeconds(90)
while(((Test-Path $app) -or (Test-Path $component)) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Seconds 2 }
if((Test-Path $app) -or (Test-Path $component)) { throw 'Independent local uninstall incomplete.' }
@{runner=$env:ImageOS; windows=[Environment]::OSVersion.VersionString; assertions='reviewed 1.5.5.1 maintenance migration, bundled viewer install, explicit mock pairing, same-version update and rollback binding, exact-device native removal, lost receipt retry, stock coexistence, local uninstall'; native_connection=if($nativeConnectionError){$nativeConnectionError}else{'passed visible approval, video frame and active-session deferral'}; portal='mock only; real two-account/browser/trash tests pending'; reboot='persisted reporter restart tested; actual OS reboot pending'} | ConvertTo-Json | Set-Content (Join-Path $package 'WindowsResults.json')
if($nativeConnectionError) { throw $nativeConnectionError }
Write-Output 'Disposable Windows lifecycle tests passed; production and real portal were not used.'
