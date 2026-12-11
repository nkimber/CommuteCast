param(
    [Parameter(Mandatory)][string]$FeedFolder,
    [Parameter(Mandatory)][string]$PublicKeyFile,
    [string]$Workspace = (Join-Path $env:LOCALAPPDATA 'CommuteCast')
)
$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath $Workspace -PathType Container)) { throw 'Choose an existing CommuteCast workspace.' }
$key = Get-Content -LiteralPath $PublicKeyFile -Raw
$rsa = [Security.Cryptography.RSA]::Create()
try { $rsa.ImportFromPem($key) } finally { $rsa.Dispose() }
@{ Enabled = $true; FeedFolder = [IO.Path]::GetFullPath($FeedFolder); PublicKeyPem = $key } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $Workspace 'updates.json')
Write-Output 'Automatic updates enabled. Restart CommuteCast to check immediately.'
