#Requires -Version 7.0
param(
  [Parameter(Mandatory)]
  [string]$BootstrapPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$source = Get-Item -LiteralPath $BootstrapPath
if ($source.PSIsContainer -or $source.Length -gt 65536) {
  throw 'Expected a POC application bootstrap smaller than 64 KiB.'
}

$plain = $null
try {
  $plain = [Security.Cryptography.ProtectedData]::Unprotect(
    [IO.File]::ReadAllBytes($source.FullName), $null,
    [Security.Cryptography.DataProtectionScope]::CurrentUser)
  $bootstrap = [Text.Encoding]::UTF8.GetString($plain) | ConvertFrom-Json -AsHashtable
  $keys = @($bootstrap['production_pc_sign_keys'])
  $secret = $bootstrap['client_secret_by_environment']['0']
  if ($bootstrap['schema'] -ne 1 -or $keys.Count -lt 1 -or $keys.Count -gt 4 -or
      $secret -isnot [string] -or [string]::IsNullOrWhiteSpace($secret)) {
    throw 'Invalid application bootstrap.'
  }
  foreach ($key in $keys) {
    if ([Convert]::FromBase64String($key).Length -ne 32) {
      throw 'Invalid application signing key.'
    }
  }
  # Select application fields only; never import account/session data.
  $client = [ordered]@{
    schema = 1
    productionPcSignKeys = $keys
    clientSecret = $secret
  }
  $directory = Join-Path (Split-Path $PSScriptRoot -Parent) '.local'
  [IO.Directory]::CreateDirectory($directory) | Out-Null
  $destination = Join-Path $directory 'ea-client.json'
  $temporary = $destination + '.tmp'
  try {
    [IO.File]::WriteAllText($temporary, ($client | ConvertTo-Json -Compress), [Text.UTF8Encoding]::new($false))
    [IO.File]::Move($temporary, $destination, $true)
  }
  finally {
    if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
  }
}
catch {
  throw 'Could not import the EA application bootstrap. Use the POC bootstrap protected by the current Windows account.'
}
finally {
  if ($null -ne $plain) { [Array]::Clear($plain) }
}

Write-Output 'EA application build input provisioned in .local. No account data was imported.'
