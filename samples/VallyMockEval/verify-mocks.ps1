#!/usr/bin/env pwsh
# -----------------------------------------------------------------------------
# Deterministic, no-LLM proof that BOTH mocks the eval relies on actually work:
#
#   A. MCP mock  — drive `mockmcp serve cli-catalog.mock.json` over stdio with a
#      real MCP handshake, call `get_clis`, and assert it reports `workiq` found.
#   B. CLI mock  — generate the `workiq` shim, run `workiq ask "..."` through it,
#      and assert the output is the canned [MOCKED-M365] answer.
#
# This exercises exactly the two seams the Vally eval depends on, without needing
# a model or Microsoft 365 credentials. Exit code 0 = all checks passed.
# -----------------------------------------------------------------------------
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$sample = $PSScriptRoot
$repo = Resolve-Path (Join-Path $sample '..' '..')
$work = Join-Path $sample '.tmp'
$shims = Join-Path $work 'shims'
New-Item -ItemType Directory -Force -Path $work | Out-Null
New-Item -ItemType Directory -Force -Path $shims | Out-Null

$failures = New-Object System.Collections.Generic.List[string]
function Check([string]$name, [bool]$ok) {
    if ($ok) { Write-Host "  [PASS] $name" -ForegroundColor Green }
    else { Write-Host "  [FAIL] $name" -ForegroundColor Red; $script:failures.Add($name) }
}

# Drives an mcp stdio server: writes the JSON-RPC messages, then reads response
# lines while keeping stdin open (closing it early makes the server shut down
# before flushing stdout). Returns the captured stdout as one string.
function Invoke-McpStdio {
    param([string]$Exe, [string]$Fixture, [string]$Log, [string[]]$Messages)
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $Exe
    $psi.Arguments = "serve `"$Fixture`""
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.UseShellExecute = $false
    $psi.EnvironmentVariables['MOCKMCP_LOG'] = $Log
    $p = [System.Diagnostics.Process]::Start($psi)
    foreach ($m in $Messages) { $p.StandardInput.WriteLine($m) }
    $p.StandardInput.Flush()

    $lines = New-Object System.Collections.Generic.List[string]
    while ($true) {
        $task = $p.StandardOutput.ReadLineAsync()
        if (-not $task.Wait(15000)) { break }        # per-line timeout
        $line = $task.Result
        if ($null -eq $line) { break }               # EOF
        $lines.Add($line)
        if ($line -match '"id":\s*3') { break }       # got the tools/call reply
    }
    $p.StandardInput.Close()
    if (-not $p.WaitForExit(3000)) { $p.Kill() }
    return ($lines -join "`n")
}

# --- Build -------------------------------------------------------------------
Write-Host '==> Building mockmcp + mockcli...' -ForegroundColor Cyan
dotnet build (Join-Path $repo 'src/MockMcp.Tool/MockMcp.Tool.csproj') -c Debug | Out-Null
$toolDir = Join-Path $repo 'src/MockMcp.Tool/bin/Debug/net10.0'
$mockmcp = Join-Path $toolDir 'mockmcp.exe'
if (-not (Test-Path $mockmcp)) { throw "mockmcp.exe not found at $mockmcp" }

# --- A. MCP mock: cli-catalog get_clis --------------------------------------
Write-Host "`n==> A. MCP mock — cli-catalog get_clis" -ForegroundColor Cyan
$mcpFixture = Join-Path $sample 'fixtures/cli-catalog.mock.json'
$mcpLog = Join-Path $work 'verify-mcp-calls.jsonl'
if (Test-Path $mcpLog) { Remove-Item $mcpLog }

$messages = @(
    '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"verify-mocks","version":"1.0"}}}'
    '{"jsonrpc":"2.0","method":"notifications/initialized"}'
    '{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}'
    '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"get_clis","arguments":{"name":"workiq","depth":"identity"}}}'
)

# Drive the stdio server via a Process, keeping stdin OPEN while we read the
# responses (closing stdin makes the server tear down before it flushes stdout).
$mcpOut = Invoke-McpStdio -Exe $mockmcp -Fixture $mcpFixture -Log $mcpLog -Messages $messages

Check 'tools/list advertises get_clis' ($mcpOut -match 'get_clis')
Check 'get_clis reports workiq' ($mcpOut -match 'workiq')
Check 'get_clis reports it as found' ($mcpOut -match 'found')
Check 'MCP call was logged' (Test-Path $mcpLog)
if (Test-Path $mcpLog) {
    & $mockmcp assert $mcpLog --tool-called get_clis
    Check 'mockmcp assert --tool-called get_clis' ($LASTEXITCODE -eq 0)
}

# --- B. CLI mock: workiq shim ------------------------------------------------
Write-Host "`n==> B. CLI mock — workiq shim" -ForegroundColor Cyan
& $mockmcp make-shims (Join-Path $sample 'fixtures/workiq.mock.json') $shims | Out-Null
$env:PATH = "$shims;$env:PATH"
$cliLog = Join-Path $work 'verify-workiq-calls.jsonl'
if (Test-Path $cliLog) { Remove-Item $cliLog }
$env:MOCKCLI_LOG = $cliLog

$resolved = (Get-Command workiq -ErrorAction SilentlyContinue).Source
Write-Host "    workiq resolves to: $resolved"
Check 'workiq resolves to the shim (not the real CLI)' ($resolved -like "$shims*")

$cliOut = & workiq ask 'What are the action items from my last team meeting?' 2>&1 | Out-String
Write-Host '    --- workiq output ---'
$cliOut.TrimEnd().Split("`n") | ForEach-Object { "      $_" } | Write-Host
Check 'workiq answer carries the [MOCKED-M365] fingerprint' ($cliOut -match '\[MOCKED-M365\]')
Check 'workiq answer lists action items' ($cliOut -match 'Action items')
Check 'CLI call was logged' (Test-Path $cliLog)
if (Test-Path $cliLog) {
    & $mockmcp assert $cliLog --command-called workiq
    Check 'mockmcp assert --command-called workiq' ($LASTEXITCODE -eq 0)
}

# --- C. "workiq NOT installed" scenario --------------------------------------
# Prove the negative path: the mocked cli-catalog reports workiq missing, and the
# `unavailable` shim refuses with a shell-style "command not found" (exit 127).
Write-Host "`n==> C. Unavailable scenario — workiq reported/behaves as missing" -ForegroundColor Cyan

$mcpUnavailFixture = Join-Path $sample 'fixtures/cli-catalog.unavailable.mock.json'
$mcpUnavailLog = Join-Path $work 'verify-mcp-unavailable.jsonl'
if (Test-Path $mcpUnavailLog) { Remove-Item $mcpUnavailLog }
$mcpUnavailOut = Invoke-McpStdio -Exe $mockmcp -Fixture $mcpUnavailFixture -Log $mcpUnavailLog -Messages $messages
Check 'get_clis reports workiq as not-found' ($mcpUnavailOut -match 'not-found')
Check 'get_clis returns an install suggestion' ($mcpUnavailOut -match 'npm install')

# Generate the `unavailable` shim into its own dir and invoke it directly (a
# fresh PATH lookup would be shadowed by Part B's shim in this same session).
$shimsUnavail = Join-Path $work 'shims-unavailable'
New-Item -ItemType Directory -Force -Path $shimsUnavail | Out-Null
& $mockmcp make-shims (Join-Path $sample 'fixtures/workiq.unavailable.mock.json') $shimsUnavail | Out-Null
$unavailShim = Join-Path $shimsUnavail 'workiq.cmd'
$cliUnavailOut = & $unavailShim ask 'What are the action items from my last team meeting?' 2>&1 | Out-String
$cliUnavailExit = $LASTEXITCODE
Write-Host '    --- workiq (unavailable) output ---'
$cliUnavailOut.TrimEnd().Split("`n") | ForEach-Object { "      $_" } | Write-Host
Check 'unavailable workiq reports "command not found"' ($cliUnavailOut -match 'command not found')
Check 'unavailable workiq exits 127 (missing CLI)' ($cliUnavailExit -eq 127)
Check 'unavailable workiq returns NO mocked answer' ($cliUnavailOut -notmatch 'MOCKED-M365')

# --- Summary -----------------------------------------------------------------
Write-Host ''
if ($failures.Count -eq 0) {
    Write-Host 'ALL CHECKS PASSED — MCP + CLI mocks work for both the available and unavailable scenarios.' -ForegroundColor Green
    exit 0
}
else {
    Write-Host "FAILED CHECKS ($($failures.Count)):" -ForegroundColor Red
    $failures | ForEach-Object { Write-Host "  - $_" -ForegroundColor Red }
    exit 1
}
