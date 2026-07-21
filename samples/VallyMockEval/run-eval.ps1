#!/usr/bin/env pwsh
# -----------------------------------------------------------------------------
# Run the Vally eval for the `m365-workplace-assistant` skill with BOTH the MCP
# server and the CLI mocked by mock-mcp — no real cli-catalog scan, no workiq
# auth, and no Microsoft 365 network calls.
#
# Steps:
#   1. Build the mockmcp tool + shim runtime.
#   2. Generate the `workiq` PATH shim and prepend it to PATH (mocks the CLI).
#   3. Materialize eval.yaml from eval.template.yaml with absolute paths.
#   4. `vally lint`  — static validation (no LLM).
#   5. `vally eval`  — run the skill under the copilot-sdk executor (needs a
#      working Copilot SDK/model). Skip with -LintOnly.
#
# Prerequisites: .NET 10 SDK, Node.js >= 22 (for `npx @microsoft/vally-cli`).
# -----------------------------------------------------------------------------
[CmdletBinding()]
param(
    # Which scenario to evaluate:
    #   Available   — workiq is installed; the skill answers (positive path).
    #   Unavailable — workiq is NOT installed; the skill must report that
    #                 instead of answering (negative path). Uses the *.unavailable
    #                 fixtures and the `unavailable` CLI-shim feature.
    [ValidateSet('Available', 'Unavailable')]
    [string]$Scenario = 'Available',
    # Model passed to `vally eval`. Ignored by -LintOnly. Override if this model
    # name isn't available in your environment (e.g. -Model auto, -Model gpt-4o).
    [string]$Model = 'gpt-5.4',
    # Vally CLI version to run via npx.
    [string]$VallyVersion = '0.8.0',
    # Only build the mocks + lint; do not run the (LLM-dependent) eval.
    [switch]$LintOnly
)

$ErrorActionPreference = 'Stop'
$sample = $PSScriptRoot
$repo = Resolve-Path (Join-Path $sample '..' '..')
$work = Join-Path $sample '.tmp'
$shims = Join-Path $work 'shims'
New-Item -ItemType Directory -Force -Path $work | Out-Null
New-Item -ItemType Directory -Force -Path $shims | Out-Null

# Per-scenario inputs: which fixtures back the mocks and which eval template runs.
if ($Scenario -eq 'Unavailable') {
    $cliFixture = Join-Path $sample 'fixtures/workiq.unavailable.mock.json'
    $template = Join-Path $sample 'eval.unavailable.template.yaml'
    $evalPath = Join-Path $sample 'eval.unavailable.yaml'
}
else {
    $cliFixture = Join-Path $sample 'fixtures/workiq.mock.json'
    $template = Join-Path $sample 'eval.template.yaml'
    $evalPath = Join-Path $sample 'eval.yaml'
}
Write-Host "==> Scenario: $Scenario" -ForegroundColor Magenta

function ToForward([string]$p) { return ($p -replace '\\', '/') }

Push-Location $repo
try {
    # 1. Build mockmcp (the tool and the mockcli shim runtime ship together).
    Write-Host '==> Building mockmcp + mockcli...' -ForegroundColor Cyan
    dotnet build (Join-Path $repo 'src/MockMcp.Tool/MockMcp.Tool.csproj') -c Debug | Out-Null
    $toolDir = Join-Path $repo 'src/MockMcp.Tool/bin/Debug/net10.0'
    $mockmcp = Join-Path $toolDir 'mockmcp.exe'
    if (-not (Test-Path $mockmcp)) { throw "mockmcp.exe not found at $mockmcp" }

    # 2. CLI MOCK: generate the `workiq` shim and put it first on PATH so the
    #    agent's shell resolves `workiq` to the mock instead of the real client.
    #    In the Unavailable scenario the fixture marks workiq `unavailable`, so
    #    the shim reports "command not found" (exit 127).
    Write-Host "==> Generating workiq shim (CLI mock) from $(Split-Path $cliFixture -Leaf)..." -ForegroundColor Cyan
    & $mockmcp make-shims $cliFixture $shims
    $env:PATH = "$shims;$env:PATH"
    $env:MOCKCLI_LOG = Join-Path $work 'workiq-calls.jsonl'

    $resolved = (Get-Command workiq -ErrorAction SilentlyContinue).Source
    Write-Host "    workiq now resolves to: $resolved"
    if (-not $resolved -or ($resolved -notlike "$shims*")) {
        Write-Warning "workiq did not resolve to the shim dir ($shims). The eval may hit the real CLI."
    }

    # 3. Materialize the eval spec from the scenario's template with absolute
    #    (forward-slash) paths.
    Write-Host "==> Materializing $(Split-Path $evalPath -Leaf) from template..." -ForegroundColor Cyan
    $eval = Get-Content $template -Raw
    $eval = $eval.Replace('__SAMPLE_DIR__', (ToForward $sample))
    $eval = $eval.Replace('__TOOL_DIR__', (ToForward $toolDir))
    $eval = $eval.Replace('__WORK_DIR__', (ToForward $work))
    $eval = $eval.Replace('__MODEL__', $Model)
    Set-Content -Path $evalPath -Value $eval -Encoding utf8
    Write-Host "    wrote $evalPath"

    # 4. Lint (static; no agent execution, no LLM).
    Write-Host '==> vally lint...' -ForegroundColor Cyan
    npx --yes "@microsoft/vally-cli@$VallyVersion" lint --eval-spec $evalPath
    if ($LASTEXITCODE -ne 0) { throw "vally lint failed with exit code $LASTEXITCODE" }

    if ($LintOnly) {
        Write-Host '==> Lint-only requested; skipping the eval run.' -ForegroundColor Yellow
        return
    }

    # 5. Run the eval. Requires a working Copilot SDK/model.
    Write-Host '==> vally eval (mocked MCP + mocked CLI)...' -ForegroundColor Cyan
    npx --yes "@microsoft/vally-cli@$VallyVersion" eval `
        --eval-spec $evalPath `
        --model $Model `
        --output-dir (Join-Path $work 'results') `
        --verbose
    $evalExit = $LASTEXITCODE

    Write-Host '==> Mock call logs:' -ForegroundColor Cyan
    if (Test-Path $env:MOCKCLI_LOG) {
        Write-Host "    workiq (CLI): $($env:MOCKCLI_LOG)"
        Get-Content $env:MOCKCLI_LOG | ForEach-Object { "      $_" } | Write-Host
    }
    $mcpLog = Join-Path $work 'mcp-calls.jsonl'
    if (Test-Path $mcpLog) {
        Write-Host "    cli-catalog (MCP): $mcpLog"
        Get-Content $mcpLog | ForEach-Object { "      $_" } | Write-Host
    }

    exit $evalExit
}
finally {
    Pop-Location
}
