#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Installer,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ExpectedSha256,
    [Parameter(Mandatory)][version]$Version,
    [string]$ExpectedPublisher,
    [switch]$InspectOnly
)
$ErrorActionPreference='Stop'
$f=Get-Item -LiteralPath $Installer
if($f.Extension -ine '.exe' -or ($f.Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Regular EXE required.'}
$stream=[IO.File]::Open($f.FullName,'Open','Read','Read')
try {
    $hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream))
    if ($hash -ine $ExpectedSha256) { throw 'SHA-256 mismatch' }
    $stream.Position=0
    $pe=[System.Reflection.PortableExecutable.PEReader]::new($stream,[System.Reflection.PortableExecutable.PEStreamOptions]::LeaveOpen)
    try {
        if ($pe.PEHeaders.CoffHeader.Machine.ToString() -ne 'Amd64') {throw 'Wrong architecture'}
    } finally { $pe.Dispose() }
    $info=$f.VersionInfo
    if ($info.ProductName -cne 'Desktop' -or $info.ProductVersion -cne $Version.ToString()) {throw 'Wrong product or version'}
    $signature=Get-AuthenticodeSignature -LiteralPath $f.FullName
    if ($InspectOnly) {
        return [pscustomobject]@{Product=$info.ProductName;Version=$info.ProductVersion;SHA256=$hash;Signature=$signature.Status.ToString();ReleaseApproved=$false}
    }
    if ($signature.Status -ne 'Valid' -or !$signature.TimeStamperCertificate -or $signature.SignatureType -ne 'Authenticode') {throw 'Timestamped Authenticode signature required'}
    if (!$ExpectedPublisher -or $signature.SignerCertificate.Subject -cne $ExpectedPublisher) {throw 'Unexpected publisher'}
    if ($f.Name -cne "DesktopRemote-Setup-$Version.exe" -or $Version -le [version]'1.5.5.2') {throw 'Review builds are ineligible for publication'}
    $hash.ToLowerInvariant()
} finally { $stream.Dispose() }
