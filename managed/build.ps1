param(
    [Parameter(Mandatory=$true)][string]$NativePayload,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'bin'),
    [string]$Version = '1.5.5.2'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$payload = (Resolve-Path -LiteralPath $NativePayload).Path
$info = (Get-Item -LiteralPath $payload).VersionInfo
if ($info.ProductName -ne 'Desktop' -or $info.ProductVersion -ne $Version) { throw 'Native payload metadata mismatch.' }
if ($Version -notmatch '^\d{1,5}\.\d{1,5}\.\d{1,5}\.\d{1,5}$') { throw 'Canonical four-part version required.' }
$output = [IO.Path]::GetFullPath($OutputDirectory)
$null = New-Item -ItemType Directory -Path $output -Force
$obj = Join-Path $PSScriptRoot 'obj'
$null = New-Item -ItemType Directory -Path $obj -Force
$hash = (Get-FileHash -LiteralPath $payload -Algorithm SHA256).Hash.ToLowerInvariant()
@"
using System.Reflection;
[assembly: AssemblyTitle("Desktop managed preview")]
[assembly: AssemblyProduct("Desktop")]
[assembly: AssemblyCompany("Desktop project")]
[assembly: AssemblyVersion("$Version")]
[assembly: AssemblyFileVersion("$Version")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]
namespace DesktopRemote.Management { internal static class BuildInfo { internal const string Version = "$Version"; internal const string NativePayloadHash = "$hash"; } }
"@ | Set-Content -LiteralPath (Join-Path $obj 'BuildInfo.cs') -Encoding UTF8
@'
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0"><trustInfo xmlns="urn:schemas-microsoft-com:asm.v3"><security><requestedPrivileges><requestedExecutionLevel level="requireAdministrator" uiAccess="false"/></requestedPrivileges></security></trustInfo><application xmlns="urn:schemas-microsoft-com:asm.v3"><windowsSettings><dpiAware xmlns="http://schemas.microsoft.com/SMI/2005/WindowsSettings">true</dpiAware></windowsSettings></application></assembly>
'@ | Set-Content -LiteralPath (Join-Path $obj 'admin.manifest') -Encoding UTF8
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$common = @('/nologo','/platform:x64','/optimize+','/warnaserror+', '/r:System.Net.Http.dll','/r:System.Web.Extensions.dll','/r:System.Security.dll','/r:System.ServiceProcess.dll','/r:System.Management.dll','/r:System.Windows.Forms.dll','/r:System.Drawing.dll', ('/win32manifest:' + (Join-Path $obj 'admin.manifest')))
$sources = @(Get-ChildItem (Join-Path $PSScriptRoot 'client\*.cs') | ForEach-Object FullName) + (Join-Path $obj 'BuildInfo.cs')
$icon = Join-Path $root 'flutter\windows\runner\resources\desktop_icon.ico'
if (-not (Test-Path -LiteralPath $icon)) { & (Join-Path $root 'res\make-desktop-assets.ps1') }
$common += '/win32icon:' + $icon
$manager = Join-Path $output 'DesktopManager.exe'
& $csc @common /target:winexe /main:DesktopRemote.Management.ManagerProgram ('/out:' + $manager) @sources
if ($LASTEXITCODE) { throw 'Management compilation failed.' }
$setup = Join-Path $output "DesktopRemote-Setup-$Version.exe"
$resources = @(('/resource:' + $payload + ',DesktopPayload'),('/resource:' + $manager + ',DesktopManager'),('/resource:' + (Join-Path $root 'LICENCE') + ',License'),('/resource:' + (Join-Path $root 'res\desktop-logo-original.png') + ',Logo'))
& $csc @common /target:winexe /main:DesktopRemote.Management.SetupProgram ('/out:' + $setup) @resources @sources
if ($LASTEXITCODE) { throw 'Setup compilation failed.' }
$test = Join-Path $output 'ManagedTests.exe'
& $csc @common /target:exe /main:DesktopRemote.Management.ManagedTests ('/out:' + $test) @resources @sources (Join-Path $PSScriptRoot 'tests\ManagedTests.cs')
if ($LASTEXITCODE) { throw 'Test compilation failed.' }
foreach ($file in @($manager,$setup)) {
    $metadata = (Get-Item -LiteralPath $file).VersionInfo
    if ($metadata.ProductName -ne 'Desktop' -or $metadata.ProductVersion -ne $Version) { throw 'Compiled PE metadata mismatch.' }
}
@{product='DesktopRemote'; architecture='x64'; product_version=$Version; sha256=(Get-FileHash $setup -Algorithm SHA256).Hash.ToLowerInvariant(); bytes=(Get-Item $setup).Length; windows_signature=(Get-AuthenticodeSignature $setup).Status.ToString(); native_sha256=$hash; management_sha256=(Get-FileHash $manager -Algorithm SHA256).Hash.ToLowerInvariant()} | ConvertTo-Json | Set-Content (Join-Path $output 'Package.json')
Copy-Item -LiteralPath (Join-Path $root 'LICENCE') -Destination (Join-Path $output 'LICENSE-Desktop.txt')
Write-Output 'Built self-contained managed preview installer. No installer was executed.'
