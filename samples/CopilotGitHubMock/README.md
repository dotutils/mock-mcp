# Sample: hermetic GitHub + custom-MCP mocking for Copilot

A runnable demo that mocks every external channel an agent uses — the **GitHub MCP
server**, the **`gh` CLI**, and a **custom MCP server** — so a run is deterministic
and side‑effect‑free.

Step‑by‑step guide: [`docs/copilot-github-mocking-walkthrough.md`](../../docs/copilot-github-mocking-walkthrough.md).

## Files

| File | Purpose |
|---|---|
| `github-mcp.mock.json` | Mock GitHub **MCP server** fixture (`search_issues`, `get_issue`, `list_pull_requests`, `create_pull_request`). |
| `gh.mock.json` | Mock **`gh` CLI** fixture (`auth status`, `pr list`, `issue list`, `pr create`, `pr merge`). |
| `clicatalog-mcp.mock.json` | Mock **custom MCP server** fixture — the [CLI Catalog server](https://github.com/dotutils/list-cli-mcp) `get_clis` tool (replacement mode). |
| `clicatalog-proxy.json` | **Transparent proxy** config wrapping the *real* custom server, overriding only selected `get_clis` calls (fidelity mode). |
| `copilot.mock-config.json` | Copilot CLI MCP config that launches the mock `github` server. |
| `Program.cs` | A **Copilot‑SDK‑host stand‑in** — connects to the mock GitHub + custom MCP servers, calls tools, runs `gh` via shims, and asserts. |
| `run-copilot-cli.ps1` | Runs the **real Copilot CLI** against the mocks and asserts. |

## Run it

```powershell
# SDK-app scenario (self-contained; no external tools needed)
dotnet run --project samples/CopilotGitHubMock

# Copilot CLI scenario (requires the `copilot` CLI)
./samples/CopilotGitHubMock/run-copilot-cli.ps1
```

Both scenarios record every call to a JSONL log and assert on it. The `Program.cs`
run prints each step (GitHub MCP tools, the `gh` shim, and the custom `cli-catalog`
MCP server) and finishes with `OK  all assertions passed.`
