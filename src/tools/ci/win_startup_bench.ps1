# Measure and profile backend startup on Windows.
#
# Runs pgbench with a new connection per transaction against a server
# configured like the CI test servers, once without and once under the
# Windows Performance Recorder's CPU profile.  Output goes to bench/.

$ErrorActionPreference = 'Continue'

$bench = "$PWD\bench"
$bin = "$PWD\build\tmp_install\usr\local\pgsql\bin"
$sock = "$env:RUNNER_TEMP/pgs" -replace '\\', '/'
$env:PATH = "$bin;$env:PATH"
$env:PGHOST = $sock
$env:PGUSER = 'postgres'
$env:PGDATABASE = 'postgres'

New-Item -ItemType Directory -Force $bench, $sock | Out-Null

function Check($what)
{
	if ($LASTEXITCODE -ne 0) { throw "$what failed with exit code $LASTEXITCODE" }
}

function Bench([string]$name, [string[]]$pgargs)
{
	Write-Output "::group::pgbench $name $pgargs"
	& pgbench -n -f "$bench\select1.sql" @pgargs 2>&1 | Tee-Object "$bench\pgbench-$name.txt"
	Check "pgbench $name"
	Write-Output "::endgroup::"
}

& initdb -D "$bench\data" -U postgres -A trust --no-sync; Check 'initdb'
Get-Content src\tools\ci\pg_ci_base.conf | Add-Content "$bench\data\postgresql.conf"
Add-Content "$bench\data\postgresql.conf" "listen_addresses = ''`nunix_socket_directories = '$sock'"
& pg_ctl -D "$bench\data" -l "$bench\server.log" -w start; Check 'pg_ctl start'

Set-Content "$bench\select1.sql" 'SELECT 1;'

Bench warmup @('-C', '-c', '1', '-T', '3')
Bench connect-c1 @('-C', '-c', '1', '-T', '20')
Bench connect-c4 @('-C', '-c', '4', '-j', '4', '-T', '20')
Bench noconnect-c1 @('-c', '1', '-T', '10')

Write-Output "::group::profile"
& wpr -start CPU -filemode; Check 'wpr -start'
Bench profiled-connect-c1 @('-C', '-c', '1', '-T', '20')
& wpr -stop "$bench\startup.etl"; Check 'wpr -stop'
Write-Output "::endgroup::"

& pg_ctl -D "$bench\data" -w stop; Check 'pg_ctl stop'
