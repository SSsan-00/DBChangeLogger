# Run in the checkout after .\Publish.ps1 -DemoOnly. Extracted builds never need Git.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Assert-ZipEntries([string]$name, [string[]]$expected) {
    $zip = [System.IO.Compression.ZipFile]::OpenRead((Join-Path $PSScriptRoot "artifacts\$name"))
    try {
        $actual = @($zip.Entries | ForEach-Object { $_.FullName })
        $diff = Compare-Object $expected $actual -CaseSensitive
        if ($diff) { throw "$name (<= missing, => unexpected): $($diff | Out-String)" }
        Write-Output "$name OK ($($actual.Count) files)"
    } finally { $zip.Dispose() }
}

# Independent of the publisher's allowlist. Reject extra entries, including untracked files.
$tracked = git -C $PSScriptRoot ls-files -- App Core Configure Tests
if ($LASTEXITCODE -ne 0) { throw 'Cannot enumerate tracked project files.' }
$required = @('DBChangeLogger/Configure/PrivateConnections.example.txt')
foreach ($path in $tracked) {
    if ($path -match '\.(cs|csproj)$' -and $path -notmatch '\.local\.cs$|/(bin|obj|artifacts)/') {
        $required += "DBChangeLogger/$path"
    }
}
Assert-ZipEntries 'DBChangeLogger-Source.zip' $required
Assert-ZipEntries 'DBChangeLogger-Windows-x64.zip' @('DBChangeLogger.exe', 'Microsoft.Data.SqlClient.SNI.dll')
