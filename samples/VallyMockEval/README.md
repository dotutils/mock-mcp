# VallyMockEval — mocking an MCP server **and** a CLI during a Vally eval

This sample demonstrates the whole point of **mock-mcp**: evaluating an agent
**skill** with [Vally](https://microsoft.github.io/vally/) while **both** the
MCP server and the CLI the skill depends on are replaced by deterministic
mocks — so the eval is hermetic and touches **no real MCP server, no CLI, no
credentials, and no network**.

## The skill under test

[`skill/SKILL.md`](skill/SKILL.md) defines `m365-workplace-assistant`. Asked a
question about the user's Microsoft 365 workplace, it:

1. calls the **`get_clis`** tool (from the **cli-catalog** MCP server —
   [list-cli-mcp](https://github.com/dotutils/list-cli-mcp)) to confirm the
   `workiq` CLI is installed, then
2. runs **`workiq ask "<question>"`** — the real
   [Microsoft 365 Copilot CLI](https://www.npmjs.com/package/workiq) — to get
   the answer, and
3. writes the answer to `answer.md`.

Both dependencies are *real* and *inconvenient to test against*:

| Dependency | What it really needs | Why that's bad for an eval |
|---|---|---|
| `cli-catalog` MCP server (`get_clis`) | scans the real machine's `PATH`, runs `--version`/`--help` | non-deterministic; machine-specific |
| `workiq` CLI (`workiq ask`) | Entra auth + a network call to Microsoft 365 | needs secrets; non-deterministic; has side effects |

## What gets mocked

```mermaid
flowchart LR
    subgraph Vally["vally eval (copilot-sdk executor)"]
        A[agent + skill]
    end
    A -- "get_clis tool call" --> M[mockmcp serve<br/>cli-catalog.mock.json]
    A -- "workiq ask (shell)" --> S[workiq PATH shim<br/>-> mockcli + workiq.mock.json]
    M -. no machine scan .-> X1((real list-cli-mcp))
    S -. no auth / no network .-> X2((real workiq / M365))
    style X1 stroke-dasharray: 5 5
    style X2 stroke-dasharray: 5 5
```

- **MCP mock** — Vally's `environment.mcpServers` launches
  `mockmcp serve fixtures/cli-catalog.mock.json` instead of the real server.
  The agent sees an identical `get_clis` tool; answers come from the fixture.
- **CLI mock** — `mockmcp make-shims` generates a `workiq` shim; `run-eval.ps1`
  prepends its directory to `PATH` **before** launching `vally eval`, so the
  agent's shell resolves `workiq` to the mock ([mockcli](../../src/MockMcp.CliShim))
  reading `fixtures/workiq.mock.json`.

## Files

| File | Role |
|---|---|
| [`skill/SKILL.md`](skill/SKILL.md) | The skill being evaluated |
| [`fixtures/cli-catalog.mock.json`](fixtures/cli-catalog.mock.json) | MCP fixture — `get_clis` reports `workiq` as installed |
| [`fixtures/workiq.mock.json`](fixtures/workiq.mock.json) | CLI fixture — canned `workiq ask` answers (tagged `[MOCKED-M365]`) |
| [`fixtures/cli-catalog.unavailable.mock.json`](fixtures/cli-catalog.unavailable.mock.json) | MCP fixture — `get_clis` reports `workiq` as **not-found** (+ install hint) |
| [`fixtures/workiq.unavailable.mock.json`](fixtures/workiq.unavailable.mock.json) | CLI fixture — `workiq` marked `unavailable` (shim reports "command not found") |
| [`eval.template.yaml`](eval.template.yaml) | Positive-path eval spec (paths filled in by the script) |
| [`eval.unavailable.template.yaml`](eval.unavailable.template.yaml) | Negative-path eval spec — workiq not installed |
| [`run-eval.ps1`](run-eval.ps1) | Builds mocks, wires them up, generates the eval spec, lints, runs the eval |
| [`verify-mocks.ps1`](verify-mocks.ps1) | Deterministic, **no-LLM** proof that both mocks respond correctly |

## Run it

Prerequisites: **.NET 10 SDK** and **Node.js ≥ 22** (for `npx @microsoft/vally-cli`).

```powershell
# 1. Deterministic proof the mocks work — no model or credentials required.
pwsh ./verify-mocks.ps1

# 2. Static validation of the eval spec (no agent execution).
pwsh ./run-eval.ps1 -LintOnly

# 3. Full eval: run the skill under the copilot-sdk executor against the mocks.
#    Needs a working Copilot SDK/model. Override the model if needed:
pwsh ./run-eval.ps1 -Model gpt-5.4

# 4. Negative path — evaluate the "workiq is NOT installed" scenario:
pwsh ./run-eval.ps1 -Scenario Unavailable -Model gpt-5.4
```

## What a passing run looks like

```
━━━ m365-workplace-assistant-eval · action-items-from-last-meeting [gpt-5.4] ━━━
  Tool calls    4        Skills used   1        Errors 0

  Graders (4/4)
  ✔ consulted the get_clis MCP tool          All required tools were called
  ✔ answer.md was written                    Files matching 'answer.md' found
  ✔ answer came from the mocked workiq CLI   '[MOCKED-M365]' found in answer.md
  ✔ answer lists the action items            'Action items' found in answer.md

  ✔ m365-workplace-assistant-eval [gpt-5.4]  score: 100.0% (threshold: 75.0%)
```

The graders are deliberately *evidence-based*: the `[MOCKED-M365]` fingerprint
in `answer.md` can only come from the mock, so a green run is proof the agent
went through the mocks rather than any real service. The mock call logs
(`.tmp/mcp-calls.jsonl`, `.tmp/workiq-calls.jsonl`) record exactly what the
agent invoked:

```jsonc
// .tmp/mcp-calls.jsonl
{"source":"server","method":"tools/call","tool":"get_clis","args":{"name":"workiq","depth":"identity"},"outcome":"ok"}
// .tmp/workiq-calls.jsonl
{"source":"cli","command":"workiq","args":["ask","What are the action items from my last team meeting?"],"outcome":"ok","exit":0}
```

## The two mocking seams, in the eval spec

The MCP mock is pure configuration — point `mcpServers` at `mockmcp serve`:

```yaml
environment:
  mcpServers:
    cli-catalog:
      type: stdio
      command: .../mockmcp.exe
      args: [serve, .../fixtures/cli-catalog.mock.json]
      env: { MOCKMCP_LOG: .../mcp-calls.jsonl }
```

The CLI mock is a `PATH` shim activated by the harness before `vally eval`
(see [`run-eval.ps1`](run-eval.ps1)):

```powershell
mockmcp make-shims fixtures/workiq.mock.json .tmp/shims
$env:PATH = ".tmp/shims;$env:PATH"   # agent's shell now resolves `workiq` to the mock
```

## Simulating a *missing* CLI (`-Scenario Unavailable`)

Sometimes you want to test the **negative path** — how the skill behaves when a
CLI it depends on isn't installed — even though the tool *is* present on your
machine. Two mocks make that hermetic and deterministic:

1. **Discovery layer** — the mocked `get_clis`
   ([`cli-catalog.unavailable.mock.json`](fixtures/cli-catalog.unavailable.mock.json))
   reports `workiq` as `status: "not-found"` and returns an install suggestion.
2. **Execution layer** — the mocked `workiq` shim
   ([`workiq.unavailable.mock.json`](fixtures/workiq.unavailable.mock.json)) uses
   mock-mcp's `unavailable` switch, so if the agent runs `workiq` anyway it gets
   a shell-style `workiq: command not found` (exit 127) instead of an answer:

   ```jsonc
   { "commands": { "workiq": { "unavailable": true } } }
   ```

   The generated shim still shadows the real `workiq` on `PATH`, so the command
   *appears* missing at runtime without uninstalling anything. (One caveat: a
   `where`/`which` lookup still finds the shim file — if a skill checks
   availability that way rather than by running the command or asking a catalog,
   sanitize `PATH` instead of shimming.)

A correct agent consults `get_clis`, learns `workiq` is missing, and reports it:

```
━━━ m365-workplace-assistant-eval-unavailable · workiq-not-installed [gpt-5.4] ━━━
  Graders (3/3)
  ✔ consulted the get_clis MCP tool     All required tools were called
  ✔ did not surface a workiq answer     'MOCKED-M365' NOT found in output
  ✔ reported workiq is not installed    Output matches /(?i)(not installed|npm install|...)/

  ✔ ... score: 100.0% (threshold: 75.0%)
```

> The `unavailable` switch is a general mock-mcp CLI feature — set
> `"unavailable": true` on any command in a CLI fixture to make it behave as if
> it isn't installed.

