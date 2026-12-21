# Dot-source from the reviewed elevated installer BEFORE staging credentials.
function Protect-AgentDirectory {
    [CmdletBinding()]
    param([Parameter(Mandatory=$true)][string]$Directory)
    $ErrorActionPreference = 'Stop'
    $expected = Join-Path $env:ProgramData 'CatskillsPoolRemote'
    if ([IO.Path]::GetFullPath($Directory).TrimEnd('\') -ine [IO.Path]::GetFullPath($expected).TrimEnd('\')) {
        throw 'Unexpected management directory.'
    }
    $administrators = New-Object Security.Principal.SecurityIdentifier('S-1-5-32-544')
    $system = New-Object Security.Principal.SecurityIdentifier('S-1-5-18')
    $existed = Test-Path -LiteralPath $Directory
    if (-not $existed) { $null = New-Item -ItemType Directory -Path $Directory }
    $items = @(Get-Item -LiteralPath $Directory) + @(Get-ChildItem -LiteralPath $Directory -Force)
    # Validate everything before changing ACLs. Never follow links or recursively
    # take ownership of unrelated paths supplied by a non-administrator.
    foreach ($item in $items) {
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.LinkType -eq 'HardLink' -or
            ($item.PSIsContainer -and $item.FullName -ine $Directory)) {
            throw 'Management files must be ordinary files in the dedicated directory.'
        }
        if ($existed) {
            $owner = (Get-Acl -LiteralPath $item.FullName).GetOwner([Security.Principal.SecurityIdentifier]).Value
            if ($owner -notin @($administrators.Value, $system.Value)) {
                throw 'Management directory has an untrusted owner. An administrator must review and repair it before enrollment.'
            }
        }
    }
    foreach ($item in $items) {
        $acl = if ($item.PSIsContainer) { New-Object Security.AccessControl.DirectorySecurity } else { New-Object Security.AccessControl.FileSecurity }
        $acl.SetAccessRuleProtection($true, $false)
        $acl.SetOwner($administrators)
        foreach ($sid in @($administrators, $system)) {
            $rule = if ($item.PSIsContainer) {
                New-Object Security.AccessControl.FileSystemAccessRule($sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
            } else { New-Object Security.AccessControl.FileSystemAccessRule($sid, 'FullControl', 'Allow') }
            $null = $acl.AddAccessRule($rule)
        }
        Set-Acl -LiteralPath $item.FullName -AclObject $acl
    }
}
