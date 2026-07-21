# Recording, replay, and mock modes

> Design, rationale, and usage for the record/replay pipeline and the
> strict / lenient / passthrough mock modes added to `mockmcp`.
>
> **Status:** implemented and tested (2026‑07‑18). See the tests under
> `test/MockMcp.Core.Tests`, `test/MockMcp.Integration.Tests`,
> `test/MockMcp.Proxy.Tests`, and `test/MockMcp.CliShim.Tests`.

---

## 1. Why these features

The base toolkit lets you *hand‑author* a fixture and replay it. Two gaps remained:

1. **Authoring fixtures by hand is tedious and drifts from reality.** You want to
   run once against the *real* MCP server / CLI, capture what actually happened,
   and replay that forever after — a classic **record/replay (VCR cassette)**
   workflow.
2. **A mock should be able to *verify interactions*, not just answer calls.** Unit
   testing mock frameworks distinguish *loose* mocks (answer anything) from
   *strict* mocks (fail on the unexpected) and provide a *verification* step at
   the end. Evals of agents want the same: "did the agent call these tools, with
   these arguments, in this order, and nothing else?"

These map onto two additions:

- **Recording mode** → the proxy (MCP) and shims (CLI) forward to the real target
  and capture request + result into a **cassette**; **replay mode** serves that
  cassette deterministically.
- **Mock modes** → `strict`, `lenient`, and `passthrough`, plus a **finalize**
  step that verifies no required call was missed.

---

## 2. Alignment with common unit‑testing mock practice

The design deliberately mirrors established mocking libraries so the behavior is
predictable to anyone who has used them.

| Unit‑testing concept | Library examples | `mockmcp` equivalent |
|---|---|---|
| **Loose / lenient mock** (unmatched calls return a default) | Moq `MockBehavior.Loose`, NSubstitute | `mode: lenient` (unknown calls *fail*; matched ones answered) |
| **Strict mock** (any unconfigured call fails) | Moq `MockBehavior.Strict`, EasyMock | `mode: strict` / `lenient` — unexpected calls fail |
| **Ordered / sequence expectations** | EasyMock strict, Rhino `Ordered`, Moq `MockSequence`, `InSequence` | `mode: strict` (expectations consumed in declared order) |
| **`Times` (Once/AtLeast/Never/Exactly)** | Moq `Times`, Mockito `times(n)` | expectation `min` / `max` |
| **`Verify` / `VerifyAll` / `VerifyNoOtherCalls`** | Moq, Mockito, NSubstitute `Received` | the **finalize** call (`mockmcp_finalize`) + `AssertExpectationsMet` |
| **Partial mock / spy / `CallBase`** (unmatched → real) | Moq `CallBase`, Mockito spy | `mode: passthrough` (proxy forwards; server falls back to tool default) |
| **Record/replay cassette** | VCR, Betamax, `nock` back, Polly | `mockmcp record` → cassette → `mockmcp replay` |

**Takeaway:** strict = *ordered strict mock + VerifyAll*; lenient =
*loose‑on‑known / strict‑on‑unknown with Times + Verify*; passthrough = *spy*;
recording = *VCR*.

---

## 3. Recording and replay

### 3.1 The cassette

A **cassette** is a JSON Lines file (`.jsonl`) — one recorded interaction per
line — so recording can append safely and incrementally. `mockmcp replay` and
`mockmcp convert` also accept a whole‑file object (`{ "entries": [ … ] }`).

```jsonc
// server info (from initialize) — reproduces name/version/instructions on replay
{ "kind": "server", "server": { "name": "github", "version": "1.0.0",
  "instructions": "…" } }

// tool manifest (from tools/list) — reproduces descriptions + input schemas
{ "kind": "tools", "tools": [ { "name": "search_issues",
  "description": "Search issues in a repo.", "inputSchema": { … } } ] }

// MCP tool call
{ "kind": "mcp", "tool": "search_issues",
  "args": { "query": "good first issue" },
  "content": [{ "type": "text", "text": "Found #101, #102" }] }

// CLI invocation
{ "kind": "cli", "command": "gh", "argv": ["pr", "list"],
  "stdout": "#42 Fix typo\n", "stderr": "", "exit": 0 }
```

A recorded MCP error keeps the JSON‑RPC `error`; a recorded tool error keeps
`isError: true` and `structuredContent`.

### 3.2 Recording MCP (proxy)

The transparent proxy already forwards every non‑overridden `tools/call` to the
real upstream. In record mode it additionally **correlates** each forwarded
request with its response by JSON‑RPC `id`, and writes a cassette entry — while
still relaying the upstream bytes **verbatim** so discovery fidelity is
untouched (the model sees the identical manifest).

It also records the **`initialize`** response (server name/version/instructions)
and the first **`tools/list`** response (tool names, descriptions, input schemas),
so a later replay reproduces the *same discovery manifest* — not just the call
results.

```powershell
# Record the real GitHub MCP server for one run.
mockmcp record real-github.proxy.json --cassette cassette.jsonl
```

```jsonc
// real-github.proxy.json
{
  "upstream": { "command": "npx", "args": ["-y", "@modelcontextprotocol/server-everything"] },
  "record": "cassette.jsonl"
}
```

### 3.3 Recording CLI (shims)

Record‑mode shims run the **real** binary (found on `PATH`, skipping the shim
directory so they never re‑invoke themselves), capture `stdout`/`stderr`/exit,
stream it through unchanged, and append a cassette entry.

```powershell
# A CLI fixture that only needs the command names in record mode.
mockmcp make-shims gh.cli.json ./.tmp/shims --record cassette.jsonl
$env:PATH = "$PWD/.tmp/shims;$env:PATH"
gh pr list          # runs the real gh, output captured to cassette.jsonl
```

### 3.4 Replay

Replay converts a cassette into an ordinary fixture and serves it — no real
target present. The recorded manifest is reproduced (server name + instructions,
and each tool's description + input schema), and each tool replays its recordings
**in order** (the Nth call to a tool returns the Nth recording; the last one
clamps), matching VCR semantics.

```powershell
mockmcp replay cassette.jsonl                    # MCP replay server (stdio)
mockmcp convert cassette.jsonl replay.mock.json  # or convert to a fixture first
mockmcp convert cassette.jsonl gh.mock.json --cli
```

For **CLI** cassettes, replay is symmetric with the MCP server — shims can point
straight at the cassette, no intermediate fixture needed:

```powershell
mockmcp make-shims cassette.jsonl ./.tmp/shims-replay --replay
$env:PATH = "$PWD/.tmp/shims-replay;$env:PATH"
gh pr list          # served from the cassette (MOCKCLI_REPLAY); no real gh
```

Under the hood the shim runtime converts the cassette to a CLI fixture in memory
(`CassetteConverter.ToCliFixture`) — exactly what `mockmcp replay` does for MCP.
A CLI call replays by matching its exact argument line; unrecorded arguments fall
back to the last recording for that command.

### 3.5 One‑liner CLI workflow (`mockcli`)

Because a child process can't change its parent shell's `PATH`, the record/replay
setup (generate shims, prepend `PATH`, switch modes, tear down) is exposed as a
tiny shell function the **tool emits itself** — the same pattern `nvm` / `conda` /
`zoxide` use. The logic lives in `mockmcp cli record|replay|clean`; the function is
a thin adapter that applies the `PATH` changes.

Install the function once (add to your `$PROFILE` / shell rc):

```powershell
# PowerShell
mockmcp shell-init pwsh | Out-String | Invoke-Expression
```
```bash
# bash / zsh
eval "$(mockmcp shell-init bash)"
```

Then a whole record → replay → clean cycle is three commands in one terminal:

```powershell
mockcli record "az,workiq"     # real az/workiq run and are captured
copilot -p "run az --version and workiq --version"
mockcli replay                 # switch to canned playback (recording now off)
copilot -p "run az --version and workiq --version"
mockcli clean                  # restore PATH, remove the .mockcli working folder
```

- Artifacts live in a hidden `.mockcli/` folder under the working directory
  (override with `-Path`); the base dir is remembered via `MOCKCLI_HOME` so
  `replay`/`clean` work regardless of the current directory.
- `record` and `replay` first **deregister** any prior shim dir from `PATH`, so
  running `replay` right after `record` stops recording as expected.
- `mockcli status` shows the active mode; `mockcli clean` removes everything.
- The `mockmcp cli …` commands work without the wrapper too — they just print the
  `PATH` line for you to apply instead of changing it automatically.
```
  real target ──▶ proxy/shim (record) ──▶ cassette.jsonl ──▶ replay (no target)
```

---

## 4. Mock modes

Set the mode in the fixture (`"mode": "strict"`) or on the CLI
(`--mode strict`, or `MOCKMCP_MODE`). When a mode is active, an ordered
**`expectations`** list drives responses instead of the per‑tool `responses`
engine:

```jsonc
{
  "server": { "name": "mock-github" },
  "mode": "strict",
  "expectations": [
    { "tool": "search_issues",
      "when": { "argsMatch": { "query": "(?i)good first issue" } },
      "response": { "content": [{ "type": "text", "text": "Found #101" }] } },
    { "tool": "create_pull_request",
      "when": { "args": { "base": "main" } },
      "min": 1, "max": 1,
      "response": { "structuredContent": { "number": 4242 },
                    "content": [{ "type": "text", "text": "Created PR #4242" }] } }
  ]
}
```

An expectation matches a call by **tool name** plus optional argument conditions
(`when.args` deep partial match, `when.argsMatch` per‑field regex) and carries a
`min` (default 1) / `max` (strict default = `min`; lenient/passthrough default =
unbounded) plus the canned `response` (the full `ResponseRule` shape: `content`,
`structuredContent`, `isError`, `error`, `delayMs`, `timeout`).

### 4.1 strict

- Expectations are consumed **in declared order**. The next call must match the
  current expectation (respecting `min`/`max`, and skipping already‑satisfied or
  optional `min: 0` ones).
- A wrong tool, wrong arguments, or an extra call is **unexpected** → the tool
  returns a model‑visible error (or a JSON‑RPC error if
  `MOCKMCP_UNEXPECTED=error`), and it is logged with `outcome: "unexpected"`.

### 4.2 lenient

- Expectations may be matched **in any order**; each may be optional (`min: 0`)
  or repeatable (`max`).
- A call matching **no** expectation is **unexpected** and fails.

### 4.3 passthrough

- Like lenient, but a call matching no expectation is **passed through** — to the
  tool's own `default`/`responses` on the replacement server, or to the **real
  upstream** in the proxy. This is the spy / partial‑mock behavior.

### 4.4 The finalize call

Strict and lenient modes need a signal that "the agent is done" so the mock can
check nothing required was missed. The harness calls a reserved tool,
**`mockmcp_finalize`** (not advertised in `tools/list`, so the model's view is
unchanged), once the run ends:

```csharp
var verdict = await client.CallToolAsync("mockmcp_finalize", new Dictionary<string, object?>());
// verdict.IsError == true  when a required expectation was missed or an
//                          unexpected call happened; the text lists them.
```

Finalize records a `mockmcp/finalize` log entry with `outcome: "ok" | "unmet"`
and a structured report, so a harness can also verify from the JSONL log:

```csharp
CallLog.Load("calls.jsonl").AssertExpectationsMet();
```
```powershell
mockmcp assert calls.jsonl --expectations-met
```

---

## 5. Command & environment reference

| Command | Purpose |
|---|---|
| `mockmcp serve <fixture> [--mode strict\|lenient\|passthrough]` | Replacement server, optionally in a mock mode. |
| `mockmcp replay <cassette.jsonl>` | Serve a recorded cassette as a mock. |
| `mockmcp proxy <config> [--record <cassette>]` | Transparent proxy, optionally recording. |
| `mockmcp record <config> --cassette <path>` | Proxy the real server and record calls + results. |
| `mockmcp convert <cassette> <out.json> [--cli]` | Turn a cassette into a replayable fixture. |
| `mockmcp make-shims <cli.json> <dir> [--record <cassette>]` | Generate mock or record‑mode CLI shims. |
| `mockmcp make-shims <cassette> <dir> --replay` | Generate CLI shims that replay a cassette directly. |
| `mockmcp cli <record "a,b"\|replay\|clean\|status>` | CLI record/replay/clean session (drives the shell wrapper). |
| `mockmcp shell-init <pwsh\|bash>` | Emit the `mockcli` shell function (add to your profile). |
| `mockmcp assert <log> --expectations-met` | Verify a strict/lenient run finalized cleanly. |
| `mockcli record "a,b"` / `replay` / `clean` (shell wrapper) | One‑liner CLI record/replay/clean that manages `PATH` for you. |

| Env var | Meaning |
|---|---|
| `MOCKMCP_MODE` | Mock mode for `serve` (`strict`/`lenient`/`passthrough`). |
| `MOCKMCP_UNEXPECTED` | `error` → unexpected calls throw a JSON‑RPC error. |
| `MOCKMCP_REPLAY` | Cassette path to replay (`serve`). |
| `MOCKMCP_RECORD` | Cassette path to record (`proxy`). |
| `MOCKMCP_FINALIZE_TOOL` | Override the finalize tool name (default `mockmcp_finalize`). |
| `MOCKCLI_REPLAY` | Cassette path a CLI shim replays directly. |
| `MOCKCLI_HOME` | Base dir the `mockcli` wrapper remembers between calls. |
| `MOCKCLI_RECORD` / `MOCKCLI_SHIM_DIR` | Set by record‑mode shims for the runtime. |

---

## 6. Design notes

- **Fidelity first (proxy).** Recording parses a *copy* of each upstream line to
  extract the correlated result, but forwards the original bytes untouched, so
  discovery and reasoning stay byte‑identical.
- **Reuse the engine.** Replay converts a cassette into a normal `Fixture` whose
  tools use `sequence` — so the existing matching/selection engine replays it with
  no special‑casing. CLI cassettes convert to `argsEquals` responses.
- **Thread safety.** `ExpectationEngine` keeps its cursor, per‑expectation counts,
  and unexpected counter under one lock; per‑tool call indices use a
  `ConcurrentDictionary`, matching the SDK's concurrent handler model.
- **AOT‑friendly.** Cassette models are in the source‑generated
  `MockMcpJsonContext`, keeping the NativeAOT shim runtime reflection‑free.
