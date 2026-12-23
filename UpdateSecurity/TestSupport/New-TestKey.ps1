# Test builds only. Keep this directory outside the repositories and release staging.
param([Parameter(Mandatory = $true)][string]$OutDir)
$ErrorActionPreference = 'Stop'
$destination = [IO.Directory]::CreateDirectory($OutDir).FullName
$pub = Join-Path $destination 'TestKey.pub'
$private = Join-Path $destination 'TestKey.xml'
if ((Test-Path -LiteralPath $pub) -or (Test-Path -LiteralPath $private)) { throw 'Use a new, empty test key directory.' }
$rsa = if ($PSVersionTable.PSVersion.Major -ge 7) { [Security.Cryptography.RSA]::Create(3072) } else { New-Object Security.Cryptography.RSACng -ArgumentList 3072 }
try {
    [IO.File]::WriteAllBytes($pub, $rsa.ExportParameters($false).Modulus)
    [IO.File]::WriteAllText($private, $rsa.ToXmlString($true))
} finally { $rsa.Dispose() }
