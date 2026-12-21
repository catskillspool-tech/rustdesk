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
    if (-not (Test-Path -LiteralPath $Directory)) {
        # Windows PowerShell 5.1 / .NET Framework creates the directory with its
        # protected ACL atomically; never stage a briefly user-writable root.
        $initial = New-Object Security.AccessControl.DirectorySecurity
        $initial.SetAccessRuleProtection($true, $false)
        $initial.SetOwner($administrators)
        foreach ($sid in @($administrators, $system)) {
            $null = $initial.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
        }
        $null = [IO.Directory]::CreateDirectory($Directory, $initial)
    }
    $root = Get-Item -LiteralPath $Directory
    if ($root.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'The management directory must not be a link.' }
    $items = @($root) + @(Get-ChildItem -LiteralPath $Directory -Force)
    # Validate everything before changing ACLs. Never follow links or recursively
    # take ownership of unrelated paths supplied by a non-administrator.
    foreach ($item in $items) {
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.LinkType -eq 'HardLink' -or
            ($item.PSIsContainer -and $item.FullName -ine $Directory)) {
            throw 'Management files must be ordinary files in the dedicated directory.'
        }
        $owner = (Get-Acl -LiteralPath $item.FullName).GetOwner([Security.Principal.SecurityIdentifier]).Value
        if ($owner -notin @($administrators.Value, $system.Value)) {
            throw 'Management directory has an untrusted owner. An administrator must review and repair it before enrollment.'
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
