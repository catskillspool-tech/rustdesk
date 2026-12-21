#Requires -RunAsAdministrator
param(
    [Parameter(Mandatory=$true)][ValidateSet('Desktop','RustDesk')][string]$Application,
    [Parameter(Mandatory=$true)][string]$ExecutablePath,
    [Parameter(Mandatory=$true)][string]$UninstallRegistryKey,
    [ValidateSet('exe','msi')][string]$Kind = 'exe'
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ManagedRemoval.ps1')
. (Join-Path $PSScriptRoot 'Protect-AgentDirectory.ps1')
$target = [pscustomobject]@{
    application = $Application
    executable = [IO.Path]::GetFullPath($ExecutablePath)
    registry_key = $UninstallRegistryKey
    service_name = $Application
    kind = $Kind
    product_code = if ($Kind -eq 'msi') { Split-Path $UninstallRegistryKey -Leaf } else { $null }
    sha256 = (Get-FileHash -LiteralPath $ExecutablePath -Algorithm SHA256).Hash
}
$null = Get-RemovalPlan $target
Assert-RemovalTarget $target
# This directory also holds the existing per-device token. Only administrators
# and SYSTEM may modify the management scripts and enrollment metadata.
$agentDirectory = Join-Path $env:ProgramData 'CatskillsPoolRemote'
if ([IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\') -ine [IO.Path]::GetFullPath($agentDirectory).TrimEnd('\')) {
    throw 'Copy the reviewed agent files into ProgramData\CatskillsPoolRemote before registration.'
}
Protect-AgentDirectory $agentDirectory
$manifestPath = Join-Path $agentDirectory 'managed-install.json'
if (Test-Path -LiteralPath $manifestPath) {
    $previous = Read-RemovalJson $manifestPath
    foreach ($field in @('application','executable','registry_key','service_name','kind','product_code')) {
        if ($previous.$field -ine $target.$field) { throw 'Refusing to replace a different managed installation. Review migration explicitly.' }
    }
}
$statePath = Join-Path $agentDirectory 'uninstall-state.json'
if (Test-Path -LiteralPath $statePath) { throw 'Resolve the existing uninstall request before updating the managed binding.' }
Save-RemovalResult $manifestPath $target
Protect-AgentDirectory $agentDirectory
Write-Output 'Registered this exact installation for authorized remote removal. No uninstall was requested.'
