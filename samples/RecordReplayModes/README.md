# Sample: record / replay & strict mock mode

A single runnable program that demonstrates the two features added on top of the
base mocking toolkit:

1. **Record → replay** — run once against a *real* MCP server through the proxy,
   capture the calls and results into a **cassette**, then replay that cassette
   deterministically with no real server present.
2. **Strict mock mode + finalize** — a mock that enforces the *order* and
   *arguments* of the agent's tool calls and is verified with a finalize step,
   exactly like a strict mock's `VerifyAll` in a unit‑testing framework.

Everything is hermetic: the "real" upstream in part 1 is itself a mock server
standing in for a genuine one, so the sample needs no network, `npx`, or
credentials.

## Run it

```powershell
dotnet run --project samples/RecordReplayModes
```

## What it does

### Part 1 — record then replay

```
 real server ──▶ mockmcp proxy (record) ──▶ cassette.jsonl ──▶ mockmcp replay
```

1. Writes a fixture that acts as the **real** GitHub MCP server (its responses
   are prefixed `REAL:` so you can tell them apart).
2. Generates a proxy config that wraps that server with `"record": "cassette.jsonl"`.
3. Connects an MCP client through the **proxy** and calls `search_issues` and
   `create_pull_request`. Each forwarded call and its real result is appended to
   the cassette.
4. Connects a fresh **replay** server (`MOCKMCP_REPLAY=cassette.jsonl`) with *no
   upstream at all* and calls the same tools — the recorded `REAL:` responses come
   straight back.

The equivalent CLI workflow:

```powershell
mockmcp record real-github.proxy.json --cassette cassette.jsonl   # record
mockmcp replay cassette.jsonl                                      # replay
```

### Part 2 — strict mode + finalize

1. Writes a `"mode": "strict"` fixture with an ordered `expectations` list:
   `search_issues` **then** `create_pull_request`.
2. **Correct order** run: calls the tools in order, then calls the reserved
   `mockmcp_finalize` tool → verification **passes**. Asserts with
   `CallLog.AssertExpectationsMet()`.
3. **Wrong order** run: calls `create_pull_request` first → the mock returns a
   model‑visible *unexpected* error, and `mockmcp_finalize` reports **FAIL**. The
   sample confirms the assertion library detects the failed run.

The equivalent CLI workflow:

```powershell
mockmcp serve strict.mock.json --mode strict     # (harness calls mockmcp_finalize)
mockmcp assert calls.jsonl --expectations-met
```

## Files

- [`Program.cs`](Program.cs) — the whole demo (fixtures are embedded so the sample
  is self‑contained).

## Learn more

- Design & rationale: [`docs/recording-and-mock-modes.md`](../../docs/recording-and-mock-modes.md)
- Base toolkit: [`README.md`](../../README.md)
