param([Parameter(Mandatory=$true)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$output = [IO.Path]::GetFullPath($OutputDirectory)
$workspace = [IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent)).TrimEnd('\') + '\'
if (-not $output.StartsWith($workspace, [StringComparison]::OrdinalIgnoreCase)) { throw 'Driver output must remain inside this build checkout.' }

function Expand-ApprovedDriver($Url, $Sha256, $Prefix, $Destination, $Skip, $OnlyFile = '') {
    $archive = Join-Path $env:RUNNER_TEMP ([Guid]::NewGuid().ToString() + '.zip')
    Invoke-WebRequest -Uri $Url -OutFile $archive
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ine $Sha256) { throw 'Pinned driver archive digest mismatch.' }
    $root = [IO.Path]::GetFullPath($Destination).TrimEnd('\') + '\'
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    $count = 0
    try {
        foreach ($entry in $zip.Entries) {
            $name = $entry.FullName.Replace('\','/')
            if ($name.EndsWith('/') -or -not $name.StartsWith($Prefix, [StringComparison]::Ordinal)) { continue }
            $relative = $name.Substring($Prefix.Length)
            if (($Skip -and $relative -match $Skip) -or ($OnlyFile -and $relative -cne $OnlyFile)) { continue }
            if ($relative.Contains(':')) { throw 'Invalid driver archive path.' }
            $path = [IO.Path]::GetFullPath((Join-Path $root $relative))
            if (-not $path.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { throw 'Driver entry escapes the output directory.' }
            $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $path, $true)
            $count++
        }
    } finally { $zip.Dispose() }
    if (-not $count) { throw 'The approved driver payload was missing.' }
}

# The same vendor packages and hashes as the upstream 1.5.5 Windows workflow.
# Keep their filenames, signatures and licenses; branding applies to our client.
Expand-ApprovedDriver 'https://github.com/rustdesk-org/rdev/releases/download/usbmmidd_v2/usbmmidd_v2.zip' '629b51e9944762bae73948171c65d09a79595cf4c771a82ebc003fbba5b24f51' 'usbmmidd_v2/' (Join-Path $output 'usbmmidd_v2') '^(Win32/|deviceinstaller64\.exe$|deviceinstaller\.exe$|usbmmidd\.bat$)'
Expand-ApprovedDriver 'https://github.com/rustdesk/hbb_common/releases/download/driver/rustdesk_printer_driver_v4-1.4.zip' 'c4cf4d3b48c4d9079b243edc43bb1db03b076282bc259c9f49883e9db20fa8b5' 'rustdesk_printer_driver_v4-1.4/' (Join-Path $output 'drivers\RustDeskPrinterDriver') ''
Expand-ApprovedDriver 'https://github.com/rustdesk/hbb_common/releases/download/driver/printer_driver_adapter.zip' 'e90e5d52c8807b4c6293c78a52479338715e0bf396b1b34802777b8c452e6781' '' $output '' 'printer_driver_adapter.dll'
