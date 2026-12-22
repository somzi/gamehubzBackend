<#
.SYNOPSIS
  The check to run before a release: every test, with the PostgreSQL ones included.
.DESCRIPTION
  The concurrent-write tests need a real PostgreSQL server and skip themselves without one, so a plain
  "dotnet test" can be green without having run them. This script refuses to start without a database.

  Use an empty, disposable local database: the tests create and drop their own schemas in it.
.EXAMPLE
  ./test-release.ps1 -Postgres "Host=127.0.0.1;Port=5499;Database=gamehubz_test;Username=test"
#>
param(
    [string]$Postgres = $env:GAMEHUBZ_QUERY_TEST_POSTGRES
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($Postgres)) {
    throw 'Pass -Postgres with a disposable local test database. Without it the PostgreSQL tests would be skipped.'
}

# Never a shared or production server: the tests write to, and drop, what they find under their names.
$settings = New-Object System.Data.Common.DbConnectionStringBuilder
$settings.set_ConnectionString($Postgres)
$server = if ($settings.ContainsKey('Host')) { [string]$settings['Host'] } else { [string]$settings['Server'] }
if ($server -notin @('localhost', '127.0.0.1', '::1')) { throw 'The test database must be on this machine.' }
if ([string]$settings['Database'] -notmatch 'test') { throw 'The database name must contain "test".' }

$previous = $env:GAMEHUBZ_QUERY_TEST_POSTGRES
$env:GAMEHUBZ_QUERY_TEST_POSTGRES = $Postgres
try {
    & dotnet test (Join-Path $PSScriptRoot 'GameHubz.Logic.Test') --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
finally {
    $env:GAMEHUBZ_QUERY_TEST_POSTGRES = $previous
}
