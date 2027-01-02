<#
.SYNOPSIS
    Writes the pre-generated Wolverine handler code of the API and the intake worker (#53, docs/generated-code.md).

.DESCRIPTION
    Run it after adding, removing or changing a message handler (its parameters, return values or the services it takes),
    then commit the files under src/CoinOp.Api/Internal/Generated and src/CoinOp.Intake.Worker/Internal/Generated.
    Outside Development (and in every preview) the hosts load this code instead of compiling it at start-up, and they
    refuse to start when a handler has none.

    The code is generated without a database, a broker or storage: the connection strings set here are placeholders that
    nothing connects to, and appsettings.Local.json is skipped, so the output depends on the code only.

.PARAMETER Check
    Regenerates the code, then fails if it differs from what is committed (for CI, or before a pull request).

.EXAMPLE
    ./scripts/codegen.ps1
.EXAMPLE
    ./scripts/codegen.ps1 -Check
#>
param([switch] $Check)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$hosts = @('src/CoinOp.Api', 'src/CoinOp.Intake.Worker')

# Placeholders: `codegen write` builds the host but never starts it, so none of these is reached. They are put back
# afterwards, so a later `dotnet run` in the same window is not pointed at them.
$placeholders = @{
    'ConnectionStrings__coinopdb'  = 'Host=localhost;Database=codegen;Username=codegen;Password=codegen'
    'ConnectionStrings__messaging' = 'amqp://guest:guest@localhost:5672'
    'ConnectionStrings__documents' = 'UseDevelopmentStorage=true'
    'CoinOp__IgnoreLocalSettings'  = 'true'
}
$saved = @{}
foreach ($name in $placeholders.Keys) {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name)
    [Environment]::SetEnvironmentVariable($name, $placeholders[$name])
}

try {
    foreach ($project in $hosts) {
        $dir = Join-Path $root $project
        $generated = Join-Path $dir 'Internal/Generated'
        # Old code is removed first: code for a handler that is gone would no longer compile, and the host could not build.
        if (Test-Path $generated) { Remove-Item -Recurse -Force $generated }
        Push-Location $dir
        try {
            Write-Host "Generating $project ..."
            dotnet run --no-launch-profile -- codegen write | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "codegen write failed for $project (exit code $LASTEXITCODE)." }
        }
        finally {
            Pop-Location
        }
    }
}
finally {
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
}

if ($Check) {
    $paths = $hosts | ForEach-Object { "$_/Internal/Generated" }
    $changes = git -C $root status --porcelain -- @paths
    if ($changes) {
        Write-Host $changes
        throw 'The pre-generated code is stale: run scripts/codegen.ps1 and commit the result.'
    }
    Write-Host 'The pre-generated code is up to date.'
}
else {
    Write-Host 'Done. Commit the files under Internal/Generated.'
}
