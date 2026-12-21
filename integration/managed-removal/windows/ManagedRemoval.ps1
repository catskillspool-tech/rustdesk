function Get-RemovalBootId {
    (Get-CimInstance -ClassName Win32_OperatingSystem -ErrorAction Stop).LastBootUpTime.ToUniversalTime().ToString('o')
}

function Read-RemovalJson([string]$Path) {
    Get-Content -LiteralPath $Path -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
}

function Save-RemovalResult([string]$Path, $Result) {
    $temporary = $Path + '.tmp'
    $Result | ConvertTo-Json | Set-Content -LiteralPath $temporary -Encoding UTF8 -ErrorAction Stop
    if ([IO.File]::Exists($Path)) {
        [IO.File]::Replace($temporary, $Path, [NullString]::Value)
    } else {
        [IO.File]::Move($temporary, $Path)
    }
}

function Test-RemovalAdministrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-RemovalPlan($Target) {
    Set-StrictMode -Version 2
    if ($Target.application -notin @('Desktop', 'RustDesk') -or
        $Target.service_name -cne $Target.application -or
        $Target.registry_key -notmatch '^HKLM:\\SOFTWARE\\(WOW6432Node\\)?Microsoft\\Windows\\CurrentVersion\\Uninstall\\[^\\]+$') {
        throw 'target_unverified'
    }
    $directory = [IO.Path]::GetDirectoryName($Target.executable)
    $allowed = @($env:ProgramFiles, ${env:ProgramFiles(x86)}) | Where-Object { $_ } | ForEach-Object {
        [IO.Path]::GetFullPath((Join-Path $_ $Target.application)).TrimEnd('\')
    }
    if (-not [IO.Path]::IsPathRooted($Target.executable) -or $directory -notin $allowed -or
        [IO.Path]::GetFileName($Target.executable) -ine ($Target.application + '.exe')) {
        throw 'target_unverified'
    }
    if ($Target.kind -eq 'msi') {
        if ($Target.product_code -notmatch '^\{[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}\}$' -or
            (Split-Path $Target.registry_key -Leaf) -ine $Target.product_code) { throw 'target_unverified' }
        return @{ FilePath = "$env:SystemRoot\System32\msiexec.exe"; Arguments = "/x $($Target.product_code) /qn /norestart" }
    }
    if ($Target.kind -ne 'exe' -or (Split-Path $Target.registry_key -Leaf) -ine $Target.application) {
        throw 'target_unverified'
    }
    @{ FilePath = $Target.executable; Arguments = '--uninstall' }
}

function Test-RemovalComplete($Target) {
    if (Test-Path -LiteralPath $Target.registry_key -ErrorAction Stop) { return $false }
    if (Test-Path -LiteralPath $Target.executable -ErrorAction Stop) { return $false }
    $services = @(Get-CimInstance -ClassName Win32_Service -Filter "Name='$($Target.service_name)'" -ErrorAction Stop)
    if ($services.Count) { return $false }
    $processes = @(Get-CimInstance -ClassName Win32_Process -Filter "Name='$($Target.application).exe'" -ErrorAction Stop)
    foreach ($process in $processes) {
        if (-not $process.ExecutablePath -or $process.ExecutablePath -ieq $Target.executable) { return $false }
    }
    return $true
}

function Assert-RemovalTarget($Target) {
    Set-StrictMode -Version 2
    if (-not (Test-Path -LiteralPath $Target.executable -PathType Leaf -ErrorAction Stop)) { throw 'target_changed' }
    $hash = (Get-FileHash -LiteralPath $Target.executable -Algorithm SHA256 -ErrorAction Stop).Hash
    if ($hash -ine $Target.sha256) { throw 'target_changed' }
    $registration = Get-ItemProperty -LiteralPath $Target.registry_key -ErrorAction Stop
    if ($registration.DisplayName -ine $Target.application -or
        [IO.Path]::GetFullPath($registration.InstallLocation).TrimEnd('\') -ine [IO.Path]::GetDirectoryName($Target.executable)) {
        throw 'target_changed'
    }
    if ($Target.kind -eq 'exe') {
        if ($registration.UninstallString.Trim() -ine ('"' + $Target.executable + '" --uninstall')) { throw 'target_changed' }
    } elseif ($registration.WindowsInstaller -ne 1) { throw 'target_changed' }
    $service = Get-CimInstance -ClassName Win32_Service -Filter "Name='$($Target.service_name)'" -ErrorAction Stop
    $expected = '^"?' + [regex]::Escape($Target.executable) + '"?(\s|$)'
    if (-not $service -or $service.PathName -notmatch $expected) { throw 'target_changed' }
}

function Start-RemovalUninstaller($Plan) {
    $process = Start-Process -FilePath $Plan.FilePath -ArgumentList $Plan.Arguments -WindowStyle Hidden -PassThru -ErrorAction Stop
    if (-not $process.WaitForExit(120000)) { return $null }
    $process.Refresh()
    return $process.ExitCode
}

function Invoke-ManagedRemoval {
    param(
        [Parameter(Mandatory=$true)][string]$RequestId,
        [string]$ManifestPath = (Join-Path $PSScriptRoot 'managed-install.json'),
        [string]$StatePath = (Join-Path $PSScriptRoot 'uninstall-state.json')
    )
    $ErrorActionPreference = 'Stop'
    $result = [pscustomobject]@{
        request_id = $RequestId; status = 'failed'; error_code = $null
        exit_code = $null; started_at = [DateTime]::UtcNow.ToString('o'); boot_id = $null
    }
    try {
        if (-not (Test-RemovalAdministrator)) { throw 'administrator_required' }
        if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) { throw 'target_unverified' }
        $target = Read-RemovalJson $ManifestPath
        $plan = Get-RemovalPlan $target
        $previous = $null
        if (Test-Path -LiteralPath $StatePath) { $previous = Read-RemovalJson $StatePath }
        if ($previous -and $previous.request_id -eq $RequestId) {
            $result = $previous
            # A failed request requires an owner-authorized retry with a new ID.
            if ($result.status -eq 'failed') { return $result }
            if (Test-RemovalComplete $target) {
                $result.status = 'confirmed'; $result.error_code = $null
            } elseif ($result.status -eq 'restart_required') {
                if ((Get-RemovalBootId) -ne $result.boot_id) {
                    $result.status = 'failed'; $result.error_code = 'verification_failed'
                }
            } elseif ($result.status -eq 'confirmed') {
                $result.status = 'failed'; $result.error_code = 'target_changed'
            } elseif (([DateTime]::UtcNow - [DateTime]::Parse($result.started_at).ToUniversalTime()).TotalMinutes -gt 10) {
                $result.status = 'failed'
                $result.error_code = if ($null -ne $result.exit_code -and $result.exit_code -ne 0) { 'uninstaller_failed' } else { 'uninstaller_timeout' }
            }
            Save-RemovalResult $StatePath $result
            return $result
        }
        if (Test-RemovalComplete $target) {
            $result.status = 'confirmed'
        } else {
            Assert-RemovalTarget $target
            $result.status = 'in_progress'
            $result.boot_id = Get-RemovalBootId
            # Persist before launch: a task restart must verify, never launch twice.
            Save-RemovalResult $StatePath $result
            $result.exit_code = Start-RemovalUninstaller $plan
            if (Test-RemovalComplete $target) { $result.status = 'confirmed' }
            elseif ($result.exit_code -in @(1641, 3010)) { $result.status = 'restart_required' }
            elseif ($target.kind -eq 'msi' -and $null -ne $result.exit_code -and $result.exit_code -ne 0) {
                $result.status = 'failed'; $result.error_code = 'uninstaller_failed'
            }
            # The upstream EXE handoff kills its own launcher. A nonzero launcher
            # exit can therefore precede successful child-script cleanup. Observe
            # actual removal until the deadline; only MSI exits are definitive.
        }
    } catch {
        $result.status = 'failed'
        $reason = $_.Exception.Message
        $result.error_code = if ($reason -in @('administrator_required', 'target_unverified', 'target_changed')) { $reason } else { 'agent_error' }
    }
    Save-RemovalResult $StatePath $result
    return $result
}

function Invoke-PortalRemoval {
    param($Response, [string]$HeartbeatToken, [string]$HeartbeatUrl)
    $ErrorActionPreference = 'Stop'
    $acknowledged = [bool]$Response.uninstalled
    if (-not $acknowledged) {
        if (-not $Response.uninstall_request_id) {
            Write-Warning 'The management server needs the version 2 uninstall protocol. Nothing was removed.'
            return
        }
        $report = @{
            hb_token = $HeartbeatToken; uninstall_protocol = 2
            uninstall_request_id = [string]$Response.uninstall_request_id
            uninstall_status = 'in_progress'
        }
        if ($Response.uninstall_status -eq 'queued') {
            $null = Invoke-RestMethod -Method Post -Uri $HeartbeatUrl -Body ($report | ConvertTo-Json) -ContentType 'application/json' -TimeoutSec 20
        }
        $result = Invoke-ManagedRemoval -RequestId $Response.uninstall_request_id
        $report.uninstall_status = $result.status
        $report.uninstall_error_code = $result.error_code
        $report.uninstall_exit_code = $result.exit_code
        $report.uninstall_complete = $result.status -eq 'confirmed'
        $reply = Invoke-RestMethod -Method Post -Uri $HeartbeatUrl -Body ($report | ConvertTo-Json) -ContentType 'application/json' -TimeoutSec 20
        $acknowledged = [bool]$reply.uninstalled
    }
    if ($acknowledged) {
        # Never delete a directory or another user's settings. The supported
        # uninstaller owns application cleanup; these are only management files.
        Unregister-ScheduledTask -TaskName 'CatskillsPoolRemoteAgent' -Confirm:$false -ErrorAction Stop
        foreach ($name in @('status-agent.ps1','managed-install.json','uninstall-state.json','uninstall-state.json.tmp','Register-ManagedInstall.ps1','Protect-AgentDirectory.ps1','ManagedRemoval.ps1')) {
            $file = Join-Path $PSScriptRoot $name
            if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file -Force -ErrorAction Stop }
        }
    }
}
