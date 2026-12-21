param([Parameter(Mandatory=$true)][string]$SetupPath)
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Disposable Windows runner required.' }
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$app=Join-Path $env:ProgramFiles 'Desktop\Desktop.exe'
$stock=Join-Path $env:ProgramFiles 'RustDesk\RustDesk.exe'
$hash=(Get-FileHash $app -Algorithm SHA256).Hash
$null=Start-Process -FilePath $app -ArgumentList '--connect 127.0.0.1:21118' -PassThru
$accepted=$false
$deadline=[DateTime]::UtcNow.AddSeconds(90)
do {
    foreach($process in @(Get-Process RustDesk -ErrorAction SilentlyContinue)) {
        if($process.Path -ine $stock -or $process.MainWindowHandle -eq 0) { continue }
        $window=[Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
        if($null -eq $window) { continue }
        $condition=New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Button)
        foreach($button in $window.FindAll([Windows.Automation.TreeScope]::Descendants,$condition)) {
            if($button.Current.Name -ceq 'Accept') {
                $invoke=$button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)
                $invoke.Invoke(); $accepted=$true; break
            }
        }
        if($accepted) { break }
    }
    if(-not $accepted) { Start-Sleep -Milliseconds 750 }
} until($accepted -or [DateTime]::UtcNow -ge $deadline)
if(-not $accepted) {
    Get-Process Desktop,RustDesk -ErrorAction SilentlyContinue | Select-Object Id,Path,MainWindowHandle,MainWindowTitle | Format-Table | Out-String | Write-Output
    Get-NetTCPConnection -LocalPort 21118 -ErrorAction SilentlyContinue | Select-Object LocalAddress,State,OwningProcess | Format-Table | Out-String | Write-Output
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing
    $bounds=[Windows.Forms.SystemInformation]::VirtualScreen
    $image=New-Object Drawing.Bitmap($bounds.Width,$bounds.Height)
    $graphics=[Drawing.Graphics]::FromImage($image)
    try {
        $graphics.CopyFromScreen($bounds.Location,[Drawing.Point]::Empty,$bounds.Size)
        $image.Save((Join-Path (Split-Path $SetupPath) 'screenshots/native-loopback-observed.png'))
    } finally { $graphics.Dispose();$image.Dispose() }
    throw 'Native loopback local-approval button was not observable on this runner; connection test is not passed.'
}
$frame=$false
$deadline=[DateTime]::UtcNow.AddSeconds(90)
do {
    foreach($log in @(Get-ChildItem (Join-Path $env:APPDATA 'Desktop\log') -Filter '*.log' -Recurse -ErrorAction SilentlyContinue)) {
        if(Select-String -LiteralPath $log.FullName -SimpleMatch 'Received first video frame' -Quiet) { $frame=$true; break }
    }
    if(-not $frame) { Start-Sleep -Seconds 1 }
} until($frame -or [DateTime]::UtcNow -ge $deadline)
if(-not $frame) { throw 'Native loopback did not receive a video frame; process startup is insufficient.' }
$update=Start-Process -FilePath (Resolve-Path $SetupPath).Path -ArgumentList '--install-viewer --no-weekly --quiet' -PassThru -WindowStyle Hidden
if(-not $update.WaitForExit(30000) -or $update.ExitCode -ne 1) { throw 'An active-session update was not refused.' }
if((Get-FileHash $app -Algorithm SHA256).Hash -cne $hash) { throw 'An active session changed native files.' }
# Only this disposable viewer fixture is closed. Never target the stock peer.
foreach($process in @(Get-Process Desktop -ErrorAction SilentlyContinue)) {
    if($process.Path -ieq $app) { $null=$process.CloseMainWindow() }
}
Start-Sleep -Seconds 3
foreach($process in @(Get-Process Desktop -ErrorAction SilentlyContinue)) {
    if($process.Path -ieq $app) { Stop-Process -Id $process.Id -Force }
}
Write-Output 'Native loopback approval was visible, the user-approved session received a video frame, and an active-session update was refused.'
