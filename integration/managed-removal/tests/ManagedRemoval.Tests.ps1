. (Join-Path $PSScriptRoot '..\windows\ManagedRemoval.ps1')
. (Join-Path $PSScriptRoot '..\windows\Protect-AgentDirectory.ps1')

Describe 'Managed removal lifecycle (all system and network operations mocked)' {
    BeforeEach {
        $script:stored = $null
        $script:removed = $false
        Mock Test-RemovalAdministrator { $true }
        Mock Test-Path { $true }
        Mock Read-RemovalJson { param($Path) if ($Path -eq 'manifest') { @{ application='RustDesk'; kind='exe' } } else { $script:stored } }
        Mock Save-RemovalResult { param($Path, $Result) $script:stored = $Result }
        Mock Get-RemovalPlan { @{ FilePath='unused'; Arguments='unused' } }
        Mock Assert-RemovalTarget { }
        Mock Get-RemovalBootId { 'boot-1' }
        Mock Test-RemovalComplete { $script:removed }
        Mock Start-RemovalUninstaller { 0 }
    }

    It 'refuses an unbound installation without running an uninstaller' {
        Mock Test-Path { $false }
        $result = Invoke-ManagedRemoval -RequestId 'one' -ManifestPath 'manifest' -StatePath 'state'
        $result.status | Should Be 'failed'
        $result.error_code | Should Be 'target_unverified'
        Assert-MockCalled Start-RemovalUninstaller -Times 0 -Exactly -Scope It
    }

    It 'reports nonzero exit and waits for an explicit retry' {
        Mock Read-RemovalJson { param($Path) if ($Path -eq 'manifest') { @{ application='RustDesk'; kind='msi' } } else { $script:stored } }
        Mock Start-RemovalUninstaller { 1603 }
        $result = Invoke-ManagedRemoval -RequestId 'one' -ManifestPath 'manifest' -StatePath 'state'
        $result.error_code | Should Be 'uninstaller_failed'
        $result.exit_code | Should Be 1603
        $null = Invoke-ManagedRemoval -RequestId 'one' -ManifestPath 'manifest' -StatePath 'state'
        Assert-MockCalled Start-RemovalUninstaller -Times 1 -Exactly -Scope It
    }

    It 'verifies EXE child cleanup after the launcher terminates itself' {
        Mock Start-RemovalUninstaller { 1 }
        $result = Invoke-ManagedRemoval -RequestId 'one' -ManifestPath 'manifest' -StatePath 'state'
        $result.status | Should Be 'in_progress'
        $script:removed = $true
        $result = Invoke-ManagedRemoval -RequestId 'one' -ManifestPath 'manifest' -StatePath 'state'
        $result.status | Should Be 'confirmed'
        Assert-MockCalled Start-RemovalUninstaller -Times 1 -Exactly -Scope It
    }

    It 'reports EXE failure when the observation deadline expires' {
        Mock Start-RemovalUninstaller { 1 }
        $null = Invoke-ManagedRemoval -RequestId 'one' -ManifestPath 'manifest' -StatePath 'state'
        $script:stored.started_at = [DateTime]::UtcNow.AddMinutes(-11).ToString('o')
        $result = Invoke-ManagedRemoval -RequestId 'one' -ManifestPath 'manifest' -StatePath 'state'
        $result.status | Should Be 'failed'
        $result.error_code | Should Be 'uninstaller_failed'
        $null = Invoke-ManagedRemoval -RequestId 'one' -ManifestPath 'manifest' -StatePath 'state'
        Assert-MockCalled Start-RemovalUninstaller -Times 1 -Exactly -Scope It
    }

    It 'does not call a successful process exit a successful uninstall' {
        $result = Invoke-ManagedRemoval -RequestId 'one' -ManifestPath 'manifest' -StatePath 'state'
        $result.status | Should Be 'in_progress'
        $script:stored.started_at = [DateTime]::UtcNow.AddMinutes(-11).ToString('o')
        $result = Invoke-ManagedRemoval -RequestId 'one' -ManifestPath 'manifest' -StatePath 'state'
        $result.error_code | Should Be 'uninstaller_timeout'
        Assert-MockCalled Start-RemovalUninstaller -Times 1 -Exactly -Scope It
    }

    It 'waits for reboot then verifies without rerunning the uninstaller' {
        Mock Start-RemovalUninstaller { 3010 }
        $result = Invoke-ManagedRemoval -RequestId 'one' -ManifestPath 'manifest' -StatePath 'state'
        $result.status | Should Be 'restart_required'
        $result = Invoke-ManagedRemoval -RequestId 'one' -ManifestPath 'manifest' -StatePath 'state'
        $result.status | Should Be 'restart_required'
        $script:removed = $true
        Mock Get-RemovalBootId { 'boot-2' }
        $result = Invoke-ManagedRemoval -RequestId 'one' -ManifestPath 'manifest' -StatePath 'state'
        $result.status | Should Be 'confirmed'
        Assert-MockCalled Start-RemovalUninstaller -Times 1 -Exactly -Scope It
    }

    It 'retains the agent when the completion acknowledgement is lost' {
        $script:removed = $true
        Mock Invoke-RestMethod { throw 'simulated lost connection' }
        Mock Unregister-ScheduledTask { }
        Mock Remove-Item { }
        $caught = $false
        try {
            Invoke-PortalRemoval -Response ([pscustomobject]@{ uninstall_request_id='one'; uninstall_status='in_progress' }) -HeartbeatToken 'test-only' -HeartbeatUrl 'https://example.invalid'
        } catch { $caught = $true }
        Assert-MockCalled Invoke-RestMethod -Times 1 -Exactly -Scope It
        $caught | Should Be $true
        Assert-MockCalled Unregister-ScheduledTask -Times 0 -Exactly -Scope It
        Assert-MockCalled Remove-Item -Times 0 -Exactly -Scope It
    }

    It 'refuses a changed binary before launching its uninstaller' {
        Mock Assert-RemovalTarget { throw 'target_changed' }
        $result = Invoke-ManagedRemoval -RequestId 'one' -ManifestPath 'manifest' -StatePath 'state'
        $result.error_code | Should Be 'target_changed'
        Assert-MockCalled Start-RemovalUninstaller -Times 0 -Exactly -Scope It
    }
}

Describe 'Registered target validation' {
    It 'only builds the supported EXE command for the exact product directory' {
        $target = @{ application='Desktop'; service_name='Desktop'; executable=(Join-Path $env:ProgramFiles 'Desktop\Desktop.exe'); kind='exe'; registry_key='HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Desktop' }
        $plan = Get-RemovalPlan $target
        $plan.Arguments | Should Be '--uninstall'
        $plan.FilePath | Should Be $target.executable
        $target.executable = 'C:\Unrelated\Desktop.exe'
        $caught = $false
        try { Get-RemovalPlan $target } catch { $caught = $true }
        $caught | Should Be $true
    }

    It 'treats a remaining uninstall registration as still installed' {
        Mock Test-Path { $true }
        Mock Get-CimInstance { throw 'No service or process lookup should be necessary.' }
        Test-RemovalComplete @{ registry_key='HKLM:\unused'; executable='C:\unused' } | Should Be $false
        Assert-MockCalled Get-CimInstance -Times 0 -Exactly -Scope It
    }
}

Describe 'Management directory boundary' {
    It 'rejects a redirected management root before changing permissions' {
        $directory = Join-Path $env:ProgramData 'CatskillsPoolRemote'
        Mock Test-Path { $true }
        Mock Get-Item { [pscustomobject]@{ Attributes=[IO.FileAttributes]::ReparsePoint; LinkType='Junction'; PSIsContainer=$true; FullName=$directory } }
        Mock Get-ChildItem { @() }
        Mock Set-Acl { throw 'Must not change permissions.' }
        $caught = $false
        try { Protect-AgentDirectory $directory } catch { $caught = $true }
        $caught | Should Be $true
        Assert-MockCalled Set-Acl -Times 0 -Exactly -Scope It
    }

    It 'refuses an unrelated management path' {
        Mock Get-Item { throw 'Must not inspect unrelated files.' }
        $caught = $false
        try { Protect-AgentDirectory 'C:\Unrelated' } catch { $caught = $true }
        $caught | Should Be $true
        Assert-MockCalled Get-Item -Times 0 -Exactly -Scope It
    }
}
