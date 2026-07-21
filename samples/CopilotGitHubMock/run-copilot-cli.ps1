#!/usr/bin/env pwsh
# -----------------------------------------------------------------------------
# Run the REAL GitHub Copilot CLI against a fully mocked GitHub:
#   * the `github` MCP server is replaced by mockmcp (fixture-driven), and
#   * the `gh` CLI is intercepted by PATH shims.
#
# Prerequisites:
#   * GitHub Copilot CLI on PATH  (the `copilot` command)
#   * .NET 10 SDK (to build/run the mockmcp tool + mockcli shim runtime)
#
# Everything runs from the repo; no global installs are required.
# -----------------------------------------------------------------------------
[CmdletBinding()]
param(
    [string]$Prompt = "List the good first issues in octo-org/octo-repo using the github MCP server's search_issues tool, then run 'gh pr list' and summarize the open PRs."
)

$ErrorActionPreference = 'Stop'
$sample = $PSScriptRoot
$repo = Resolve-Path (Join-Path $sample '..' '..')
$work = Join-Path $repo '.tmp'
$shims = Join-Path $work 'shims'
$mcpLog = Join-Path $work 'copilot-mcp-calls.jsonl'
$cliLog = Join-Path $work 'gh-calls.jsonl'
New-Item -ItemType Directory -Force -Path $work | Out-Null

Push-Location $repo
try {
    # 1. Build the tool + shim runtime once, and expose `mockmcp` on PATH for this session.
    Write-Host '==> Building mockmcp + mockcli...' -ForegroundColor Cyan
    dotnet build src/MockMcp.Tool/MockMcp.Tool.csproj    -c Release | Out-Null
    dotnet build src/MockMcp.CliShim/MockMcp.CliShim.csproj -c Release | Out-Null
    $toolDir = Join-Path $repo 'src/MockMcp.Tool/bin/Release/net10.0'
    $mockmcp = { param($rest) dotnet (Join-Path $toolDir 'mockmcp.dll') @rest }

    # 2. Generate the `gh` shims and prepend them to PATH.
    Write-Host '==> Generating gh shims...' -ForegroundColor Cyan
    & $mockmcp @('make-shims', (Join-Path $sample 'gh.mock.json'), $shims)
    $env:PATH = "$shims;$env:PATH"
    $env:MOCKCLI_LOG = $cliLog

    # 3. Write an MCP config that launches the mock `github` server via the built tool.
    #    (Uses `dotnet <mockmcp.dll> serve` so no global tool install is needed.)
    $mcpConfig = Join-Path $work 'copilot-mock.json'
    $cfg = @{
        mcpServers = @{
            github = @{
                type    = 'local'
                command = 'dotnet'
                args    = @((Join-Path $toolDir 'mockmcp.dll'), 'serve', (Join-Path $sample 'github-mcp.mock.json'))
                tools   = @('*')
                env     = @{ MOCKMCP_LOG = $mcpLog }
            }
        }
    }
    $cfg | ConvertTo-Json -Depth 8 | Set-Content -Path $mcpConfig -Encoding utf8

    # 4. Run Copilot CLI: inject the mock, disable the built-in servers, deny writes.
    Write-Host '==> Running Copilot CLI against the mock...' -ForegroundColor Cyan
    if (-not (Get-Command copilot -ErrorAction SilentlyContinue)) {
        Write-Warning "The 'copilot' CLI is not installed. Skipping the live run."
        Write-Host   "Install it, then re-run. The mock is ready; you could also run:"
        Write-Host   "  copilot -p `"$Prompt`" --additional-mcp-config `"@$mcpConfig`" --allow-all-tools --disable-builtin-mcps --deny-tool=`"write`""
        return
    }

    copilot -p $Prompt `
        --additional-mcp-config "@$mcpConfig" `
        --allow-all-tools --allow-all-paths `
        --disable-builtin-mcps `
        --deny-tool="write"

    # 5. Assert on exactly what the agent did (deterministic, no NL parsing).
    Write-Host '==> Asserting on the recorded calls...' -ForegroundColor Cyan
    & $mockmcp @('assert', $mcpLog, '--tool-called', 'search_issues')
}
finally {
    Pop-Location
}
