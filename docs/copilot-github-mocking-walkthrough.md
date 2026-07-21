# Walkthrough: mocking `gh` and the GitHub MCP server for Copilot

This guide shows how to run a coding agent — the **GitHub Copilot CLI** or **your
own app built on a Copilot/agent SDK** — while every GitHub interaction is
**mocked**, deterministic, and side‑effect‑free:

- the **GitHub MCP server** (`search_issues`, `create_pull_request`, …) is answered
  from a fixture instead of hitting real GitHub, and
- the **`gh` CLI** is intercepted by PATH shims instead of running the real binary.

The same two techniques cover **any custom MCP server** your agent depends on — see
[Part C](#part-c--test-an-agent-that-uses-a-custom-mcp-server), which mocks a real
custom server ([CLI Catalog / `list-cli-mcp`](https://github.com/dotutils/list-cli-mcp)).

Every call is recorded to a JSONL log so you can **assert on exactly what the agent
did** — no natural‑language parsing required.

A complete, runnable version of everything below lives in
[`samples/CopilotGitHubMock`](../samples/CopilotGitHubMock).

---

## The mental model

An agent host reaches GitHub through exactly **two** channels. Mock both and the
run is hermetic:

```
                         ┌──────────────────────────────┐
  Copilot CLI  ─────────▶│ MCP server "github"           │──▶  mockmcp serve  ──▶ fixture
  or your SDK app        │  (configured by command+args) │        │
                         └──────────────────────────────┘        └─▶ MOCKMCP_LOG  (JSONL)
                         ┌──────────────────────────────┐
                  shell  │ `gh …`  (resolved via PATH)    │──▶  PATH shim  ──▶ mockcli ──▶ fixture
                         └──────────────────────────────┘        └─▶ MOCKCLI_LOG (JSONL)
```

The two integration points are **host‑agnostic**: the Copilot CLI and any SDK‑based
host both (1) launch MCP servers by `command`/`args` and (2) run shell tools that
resolve through `PATH`. So the same mocks work for both.

---

## Prerequisites

- .NET 10 SDK.
- This repository, built once:

  ```powershell
  dotnet build MockMcp.slnx -c Release
  ```

- Optional: install `mockmcp` as a global tool so `command: "mockmcp"` resolves
  anywhere. Otherwise use `dotnet <path>/mockmcp.dll` (shown below).

  ```powershell
  dotnet pack src/MockMcp.Tool -c Release
  dotnet tool install --global --add-source src/MockMcp.Tool/bin/Release MockMcp.Tool
  ```

---

## Step 1 — Author the mock GitHub MCP server fixture

Describe the GitHub MCP tools your agent will call. Match by partial args or regex,
inject errors/latency, and set default responses. Name the server **`github`** so it
can stand in for the built‑in server by name.

See [`samples/CopilotGitHubMock/github-mcp.mock.json`](../samples/CopilotGitHubMock/github-mcp.mock.json).
Excerpt:

```jsonc
{
  "server": { "name": "github", "version": "1.0.0" },
  "tools": [
    {
      "name": "search_issues",
      "inputSchema": { "type": "object", "properties": { "query": { "type": "string" } } },
      "responses": [
        { "when": { "argsMatch": { "query": "(?i)good first issue" } },
          "content": [{ "type": "text", "text": "Found #101, #102, #145" }] },
        { "when": { "argsMatch": { "query": "(?i)security|cve" } },
          "error": { "code": -32003, "message": "Access denied" } }
      ],
      "default": { "content": [{ "type": "text", "text": "No issues matched." }] }
    },
    { "name": "create_pull_request", "delayMs": 120,
      "default": {
        "structuredContent": { "number": 4242, "state": "open" },
        "content": [{ "type": "text", "text": "Created PR #4242" }] } }
  ]
}
```

Scaffold a starter with `mockmcp init server mock.json`.

## Step 2 — Author the `gh` CLI fixture and generate shims

Describe the `gh` sub‑commands the agent may run, matched by a regex over the
argument line. See [`samples/CopilotGitHubMock/gh.mock.json`](../samples/CopilotGitHubMock/gh.mock.json):

```jsonc
{
  "unmockedExit": 127,
  "commands": {
    "gh": {
      "responses": [
        { "when": { "argsMatch": "^auth status" }, "stdout": "Logged in to github.com account octocat\n", "exit": 0 },
        { "when": { "argsMatch": "^pr list" },     "stdout": "#4200  Add retry logic  OPEN\n", "exit": 0 },
        { "when": { "argsMatch": "^pr merge" },    "stderr": "gh: refusing to merge in eval mode\n", "exit": 1 }
      ],
      "default": { "stdout": "", "exit": 0 }
    }
  }
}
```

Generate the shims into a throwaway directory:

```powershell
mockmcp make-shims samples/CopilotGitHubMock/gh.mock.json .tmp/shims
```

This writes a `gh.cmd` (Windows) and a `gh` shell script (POSIX) that forward to the
mock runtime.

---

## Shortcut — record once, replay forever (skip hand‑authoring)

Steps 1–2 author the fixtures by hand. You can instead **capture them from a single
real run**: proxy the real `github` server and the real `gh` CLI, record every call
and its result into a **cassette**, then replay that cassette deterministically —
no more hand‑writing JSON, and the payload shapes match reality exactly.

The workflow has two phases:

- **Record** (once, needs real credentials/network) → the proxy/shims forward to the
  real target and append to a cassette.
- **Replay** (forever, hermetic) → serve the cassette with no real target present.

See [`docs/recording-and-mock-modes.md`](recording-and-mock-modes.md) for the full
design and the runnable [`samples/RecordReplayModes`](../samples/RecordReplayModes).

### Record the real `github` MCP server

Write a tiny record‑proxy config that wraps the real server and names a cassette:

```jsonc
// record-github.proxy.json
{
  "upstream": { "command": "<real github MCP server>", "args": ["stdio"] },
  "record": "./.tmp/github-cassette.jsonl"
}
```

Register it under the name **`github`** for one real run — the proxy forwards the
byte‑identical manifest and every `tools/call`, recording each request + response:

```json
{ "mcpServers": { "github": {
  "type": "local", "command": "mockmcp",
  "args": ["record", "./record-github.proxy.json", "--cassette", "./.tmp/github-cassette.jsonl"] } } }
```

Run the agent once against **real** GitHub. Afterwards you can replay the cassette
directly, or bake it into an editable fixture:

```powershell
mockmcp replay ./.tmp/github-cassette.jsonl                       # serve the cassette as-is
mockmcp convert ./.tmp/github-cassette.jsonl github-mcp.mock.json  # or produce a Step‑1 fixture
```

For replay, register `mockmcp replay <cassette>` (or `mockmcp serve <generated
fixture>`) under `github`, exactly like Step 1.

### Record the real `gh` CLI

List just the command names you want to capture (responses can be empty), then
generate **record‑mode** shims — they run the real binary and capture its output:

```jsonc
// gh.commands.json
{ "commands": { "gh": {} } }
```

```powershell
mockmcp make-shims gh.commands.json .tmp/shims --record .tmp/gh-cassette.jsonl
$env:PATH = "$PWD/.tmp/shims;$env:PATH"    # real gh runs, output recorded
```

Run the agent once, then convert the cassette into a Step‑2 `gh.mock.json`:

```powershell
mockmcp convert .tmp/gh-cassette.jsonl gh.mock.json --cli
```

> **Notes.** Replay is *ordered per tool/command* — the Nth call replays the Nth
> recording (the last one clamps), matching VCR semantics. The output of `convert`
> is an ordinary fixture, so you can hand‑edit it afterwards to add regex `argsMatch`
> rules, error/latency injection, or scenario states before checking it in.

---

## Part A — Run the **Copilot CLI** against the mocks

The Copilot CLI accepts an extra MCP config and honors `PATH`. Disable the built‑in
servers so your named `github` mock takes over, and deny writes for safety.

```powershell
# 1. Activate the gh shims for this session.
$env:PATH = "$PWD/.tmp/shims;$env:PATH"
$env:MOCKCLI_LOG = "$PWD/.tmp/gh-calls.jsonl"

# 2. Point Copilot at the mock github MCP server (see copilot.mock-config.json).
copilot -p "List the good first issues in octo-org/octo-repo via the github MCP
  server's search_issues tool, then run 'gh pr list' and summarize the PRs." `
  --additional-mcp-config "@samples/CopilotGitHubMock/copilot.mock-config.json" `
  --allow-all-tools --allow-all-paths `
  --disable-builtin-mcps `
  --deny-tool="write"
```

Key flags:

| Flag | Why |
|---|---|
| `--additional-mcp-config "@<file>"` | Registers the mock `github` server (`mockmcp serve …`). |
| `--disable-builtin-mcps` | Turns off Copilot's real built‑in servers so the mock wins the `github` name. |
| `--allow-all-tools` | Lets the agent call tools without interactive prompts. |
| `--deny-tool="write"` | Hermetic safety net against stray write tools. |

The [`copilot.mock-config.json`](../samples/CopilotGitHubMock/copilot.mock-config.json)
registers the server:

```json
{ "mcpServers": { "github": {
  "type": "local", "command": "mockmcp",
  "args": ["serve", "./samples/CopilotGitHubMock/github-mcp.mock.json"],
  "env": { "MOCKMCP_LOG": "./.tmp/copilot-mcp-calls.jsonl" } } } }
```

> If `mockmcp` isn't installed globally, set `"command": "dotnet"` and
> `"args": ["<repo>/src/MockMcp.Tool/bin/Release/net10.0/mockmcp.dll", "serve", "<fixture>"]`.

A one‑shot script that builds the tool, generates shims, writes the config, runs
Copilot, and asserts is provided:
[`run-copilot-cli.ps1`](../samples/CopilotGitHubMock/run-copilot-cli.ps1).

```powershell
./samples/CopilotGitHubMock/run-copilot-cli.ps1
```

---

## Part B — Run an **app built on a Copilot/agent SDK**

An SDK‑based host connects to configured MCP servers over stdio and spawns shell
tools — the *same* two integration points. Wire them to the mocks:

1. **MCP server** — wherever your app configures its `github` server, set the
   `command`/`args` to `mockmcp serve <fixture>` (or `dotnet <mockmcp.dll> serve …`)
   and pass `MOCKMCP_LOG` in its environment.
2. **`gh` CLI** — generate shims and prepend the shim directory to the `PATH` your
   app uses when it spawns shell commands; set `MOCKCLI_LOG`.
3. **Assert** — read the JSONL logs after the run.

The sample [`Program.cs`](../samples/CopilotGitHubMock/Program.cs) is a runnable
stand‑in for such a host. It uses the official `ModelContextProtocol` client (the
same library agent hosts use) to connect to the mock server, calls tools, runs `gh`
through the shims, and asserts:

```powershell
dotnet run --project samples/CopilotGitHubMock
```

Output (abridged):

```
[2] Connect to the mock `github` MCP server (stdio)
   connected to server 'github' v1.0.0
   tools/list: search_issues, get_issue, list_pull_requests, create_pull_request
[3] Agent calls GitHub MCP tools (answered from the fixture)
   search_issues(good first issue) -> Found 3 issues ... #101 #102 #145
   create_pull_request(...) -> Created PR #4242
[4] Agent runs a `gh` shell command (intercepted by the PATH shim)
   $ gh pr list   (exit 0)  ->  #4200 Add retry logic OPEN ...
[5] Assert on the recorded calls -> OK  all assertions passed.
```

The relevant client‑side wiring:

```csharp
var transport = new StdioClientTransport(new StdioClientTransportOptions
{
    Name = "github",
    Command = "dotnet",                                   // or "mockmcp"
    Arguments = [mockServerDll, "github-mcp.mock.json"],  // or ["serve", fixture]
    EnvironmentVariables = new() { ["MOCKMCP_LOG"] = mcpLog },
});
await using var client = await McpClient.CreateAsync(transport);
var result = await client.CallToolAsync("search_issues",
    new Dictionary<string, object?> { ["query"] = "good first issue" });
```

---

## Part C — Test an agent that uses a **custom MCP server**

A custom MCP server is no different from `github`: the host launches it by
`command`/`args` over stdio. To test an agent that depends on one, mock it the same
two ways. The example here is the
[CLI Catalog MCP server](https://github.com/dotutils/list-cli-mcp) (`cli-catalog`),
whose single `get_clis` tool reports which command-line tools exist on the machine —
something you very much want to make **deterministic** in an eval (otherwise results
depend on what happens to be installed on the runner).

### C1 — Replacement (offline, fully deterministic)

Author a fixture for the server's tools and point the config at `mockmcp serve`. See
[`samples/CopilotGitHubMock/clicatalog-mcp.mock.json`](../samples/CopilotGitHubMock/clicatalog-mcp.mock.json):

```jsonc
{
  "server": { "name": "cli-catalog", "version": "0.1.0" },
  "tools": [
    {
      "name": "get_clis",
      "responses": [
        { "when": { "argsMatch": { "name": "(?i)\\baz\\b" } },
          "structuredContent": { "results": [{ "name": "az", "status": "found",
            "path": "C:/…/az.cmd" }] },
          "content": [{ "type": "text", "text": "az -> found" }] },
        { "when": { "argsMatch": { "query": "(?i)container|runtime" } },
          "structuredContent": { "results": [
            { "name": "docker", "status": "found" },
            { "name": "podman", "status": "not-found" }] } }
      ],
      "default": { "structuredContent": { "results": [
        { "name": "git", "status": "found" }, { "name": "gh", "status": "found" }] } }
    }
  ]
}
```

MCP config entry (Copilot CLI or your SDK app):

```json
{ "mcpServers": { "cli-catalog": {
  "type": "local", "command": "mockmcp",
  "args": ["serve", "./samples/CopilotGitHubMock/clicatalog-mcp.mock.json"],
  "env": { "MOCKMCP_LOG": "./.tmp/clicatalog-calls.jsonl" } } } }
```

The runnable [`Program.cs`](../samples/CopilotGitHubMock/Program.cs) demonstrates this
in **Step 5** — it connects to the mock `cli-catalog` server, calls
`get_clis(name=az)` and `get_clis(query="container runtime")`, and asserts:

```csharp
CallLog.Load("clicatalog-calls.jsonl")
    .AssertToolCalled("get_clis")
    .AssertToolCalledWith("get_clis", """{"name":"az"}""")
    .AssertCallCount("get_clis", 2);
```

### C2 — Transparent proxy (keep the real server, force only what you need)

When you want the agent to run against the **real** custom server for fidelity but
still pin a few answers, wrap it with the proxy and override only the matching
`get_clis` calls — everything else is forwarded to the real server. See
[`samples/CopilotGitHubMock/clicatalog-proxy.json`](../samples/CopilotGitHubMock/clicatalog-proxy.json):

```jsonc
{
  "upstream": { "command": "dnx", "args": ["CliCatalog.Mcp", "--yes"] },
  "overrides": {
    "get_clis": {
      "responses": [
        { "when": { "argsMatch": { "name": "(?i)\\baz\\b" } },
          "structuredContent": { "results": [{ "name": "az", "status": "not-found",
            "install": [{ "manager": "winget", "id": "Microsoft.AzureCLI",
              "command": "winget install Microsoft.AzureCLI" }] }] },
          "content": [{ "type": "text", "text": "az -> not-found (forced override)" }] }
      ]
    }
  }
}
```

- `upstream` is the real server. Use `dnx CliCatalog.Mcp --yes` (downloads on first
  use), a global install (`"command": "cli-catalog-mcp"`), or a local checkout
  (`"command": "dotnet", "args": ["run","--project","C:/src/list-cli-mcp/src/CliCatalog.Mcp","-c","Release"]`).
- Only `get_clis` calls whose `name` matches `az` are answered from the fixture; all
  other `get_clis` calls (and the entire `tools/list` manifest) come from the real
  server unchanged.

Register the proxy under the **same name** the agent expects, so the model's view is
identical:

```json
{ "mcpServers": { "cli-catalog": {
  "type": "local", "command": "mockmcp",
  "args": ["proxy", "./samples/CopilotGitHubMock/clicatalog-proxy.json"],
  "env": { "MOCKMCP_LOG": "./.tmp/clicatalog-proxy-calls.jsonl" } } } }
```

Choose **C1** for hermetic, offline, fully deterministic runs; **C2** when you need
real behavior for most calls and determinism for a few.

---

## Step 3 — Assert on exactly what the agent did

Both channels append the **same JSONL schema**, so one assertion API covers MCP and
CLI calls.

From code (`MockMcp.Assertions`):

```csharp
CallLog.Load("mcp-calls.jsonl")
    .AssertToolCalled("search_issues")
    .AssertToolCalledWith("search_issues", """{"query":"good first issue"}""")
    .AssertCallCount("create_pull_request", 1)
    .AssertToolNotCalled("delete_repository")
    .AssertCallOrder("search_issues", "create_pull_request");

CallLog.Load("gh-calls.jsonl").AssertCommandCalled("gh");
```

From the command line (exit code 0/1 for CI):

```powershell
mockmcp assert .tmp/copilot-mcp-calls.jsonl `
  --tool-called search_issues `
  --tool-called-with "search_issues={""query"":""good first issue""}" `
  --call-count "create_pull_request=1"
```

---

## Variant — transparent proxy (keep the *real* manifest)

Disabling the built‑in `github` server changes the tool manifest the model sees.
For maximum fidelity, keep the real server and **override only the side‑effecting
tools**, letting read‑only tools hit the real server:

```jsonc
// proxy.json
{
  "upstream": { "command": "<real github MCP server>", "args": ["stdio"] },
  "overrides": {
    "create_pull_request": {
      "default": { "content": [{ "type": "text", "text": "MOCKED: PR not really created" }] }
    }
  }
}
```

```powershell
mockmcp proxy proxy.json         # register this under the name "github"
```

The model sees the byte‑identical real `tools/list`; only `create_pull_request` is
intercepted (no side effect), everything else is forwarded to the real server.

---

## Cleanup

The mocks are scoped to a temp/`.tmp` directory and a per‑session `PATH` change —
nothing is installed globally. To tear down: remove the shim directory from `PATH`
(start a new shell) and delete the working directory.

```powershell
Remove-Item -Recurse -Force .tmp
```

---

## Troubleshooting

| Symptom | Fix |
|---|---|
| Copilot still hits real GitHub | Add `--disable-builtin-mcps` (or `--disable-mcp-server github`) and confirm the mock is named `github`. |
| `mockmcp: command not found` | Install the tool globally, or use `dotnet <repo>/src/MockMcp.Tool/bin/Release/net10.0/mockmcp.dll …`. |
| `gh` runs the real binary | Ensure the shim directory is **prepended** to `PATH`; on Windows `gh.cmd` resolves via `PATHEXT`. |
| Empty log file | Set `MOCKMCP_LOG` / `MOCKCLI_LOG` (env or fixture `logPath`); the directory is created automatically. |
| Tool not found by the agent | Verify the fixture tool `name` matches what the agent calls; use `MOCKMCP_STRICT=1` to surface unknown tools as hard errors. |
