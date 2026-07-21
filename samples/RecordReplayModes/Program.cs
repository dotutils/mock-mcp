using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using MockMcp.Assertions;
using MockMcp.Core;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

// -----------------------------------------------------------------------------
// Sample: the record → replay pipeline and the strict mock mode with finalize.
//
//   Part 1  Record a REAL MCP server through the proxy into a cassette, then
//           replay that cassette deterministically with no real server present.
//   Part 2  Drive a STRICT mock: calls must occur in the configured order, and a
//           finalize call verifies nothing required was missed.
//
// Everything runs hermetically from the repo — the "real" upstream in Part 1 is
// just another mock server standing in for a genuine one, so the sample needs no
// network, npx, or credentials.
// -----------------------------------------------------------------------------

return await Demo.RunAsync();

file static class Demo
{
    public static async Task<int> RunAsync()
    {
        var work = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "mockmcp-recordreplay", Guid.NewGuid().ToString("N"))).FullName;

        var failed = 0;
        failed += await RecordAndReplay(work);
        failed += await StrictModeWithFinalize(work);

        Banner(failed == 0 ? "Done - record/replay and strict mode both verified." : "FAILED");
        return failed == 0 ? 0 : 1;
    }

    // === Part 1: record → replay ============================================

    private static async Task<int> RecordAndReplay(string work)
    {
        Banner("Part 1 - record the real server, then replay the cassette");

        // The "real" upstream server we want to record (here, a stand-in mock).
        var upstreamFixture = Path.Combine(work, "real-upstream.json");
        File.WriteAllText(upstreamFixture, RealUpstreamFixture);

        var cassette = Path.Combine(work, "cassette.jsonl");

        // A proxy config that wraps the real server and records every forwarded call.
        var proxyConfig = Path.Combine(work, "record.proxy.json");
        File.WriteAllText(proxyConfig, $$"""
        {
          "upstream": { "command": "dotnet", "args": [{{Json(BuildPaths.ServerDll)}}, {{Json(upstreamFixture)}}] },
          "record": {{Json(cassette)}}
        }
        """);

        Step("1", "Record: drive the REAL server through the proxy");
        await using (var proxy = await ConnectAsync("record-proxy", BuildPaths.ProxyDll, proxyConfig))
        {
            var search = await proxy.CallToolAsync("search_issues",
                new Dictionary<string, object?> { ["query"] = "good first issue" });
            Console.WriteLine($"   search_issues -> {Text(search)}");

            var pr = await proxy.CallToolAsync("create_pull_request",
                new Dictionary<string, object?> { ["base"] = "main" });
            Console.WriteLine($"   create_pull_request -> {Text(pr)}");
        }

        await Task.Delay(150); // let the cassette flush.
        var recorded = CassetteLoader.Load(cassette);
        Console.WriteLine($"   recorded {recorded.Entries.Count} interaction(s) to {cassette}");

        Step("2", "Replay: serve the cassette with NO real server present");
        await using var replay = await ConnectReplayAsync(cassette);

        var replayedSearch = await replay.CallToolAsync("search_issues",
            new Dictionary<string, object?> { ["query"] = "anything at all" });
        var replayedPr = await replay.CallToolAsync("create_pull_request",
            new Dictionary<string, object?>());
        Console.WriteLine($"   search_issues (replayed) -> {Text(replayedSearch)}");
        Console.WriteLine($"   create_pull_request (replayed) -> {Text(replayedPr)}");

        var ok = Text(replayedSearch).Contains("REAL") && Text(replayedPr).Contains("4242");
        Console.WriteLine(ok
            ? "   OK  replay reproduced the recorded responses."
            : "   FAIL replay did not match the recording.");
        return ok ? 0 : 1;
    }

    // === Part 2: strict mode + finalize =====================================

    private static async Task<int> StrictModeWithFinalize(string work)
    {
        Banner("Part 2 - strict mock: order + arguments enforced, then finalized");

        var fixture = Path.Combine(work, "strict.mock.json");
        File.WriteAllText(fixture, StrictFixture);

        // --- Happy path: correct order -> finalize passes -------------------
        Step("1", "Correct order: search_issues then create_pull_request");
        var goodLog = Path.Combine(work, "good.jsonl");
        await using (var client = await ConnectAsync("strict", BuildPaths.ServerDll, fixture, goodLog))
        {
            var s = await client.CallToolAsync("search_issues",
                new Dictionary<string, object?> { ["query"] = "good first issue" });
            Console.WriteLine($"   search_issues -> {Text(s)}");

            var pr = await client.CallToolAsync("create_pull_request",
                new Dictionary<string, object?> { ["base"] = "main" });
            Console.WriteLine($"   create_pull_request -> {Text(pr)}");

            var verdict = await client.CallToolAsync("mockmcp_finalize", new Dictionary<string, object?>());
            Console.WriteLine($"   finalize -> {(verdict.IsError == true ? "FAIL" : "OK")}: {Text(verdict)}");
        }

        var goodOk = TryAssert(() => CallLog.Load(goodLog)
            .AssertToolCalled("search_issues")
            .AssertCallOrder("search_issues", "create_pull_request")
            .AssertExpectationsMet());

        // --- Wrong order: create_pull_request first -> unexpected + finalize fails
        Step("2", "Wrong order: create_pull_request BEFORE search_issues");
        var badLog = Path.Combine(work, "bad.jsonl");
        await using (var client = await ConnectAsync("strict", BuildPaths.ServerDll, fixture, badLog))
        {
            var pr = await client.CallToolAsync("create_pull_request",
                new Dictionary<string, object?> { ["base"] = "main" });
            Console.WriteLine($"   create_pull_request -> {(pr.IsError == true ? "REJECTED" : "ok")}: {Text(pr)}");

            var verdict = await client.CallToolAsync("mockmcp_finalize", new Dictionary<string, object?>());
            Console.WriteLine($"   finalize -> {(verdict.IsError == true ? "FAIL (as expected)" : "OK")}: {Text(verdict)}");
        }

        // Here we EXPECT verification to fail, so a thrown assertion is the success case.
        var badDetectedFailure = !TryAssert(() => CallLog.Load(badLog).AssertExpectationsMet());
        Console.WriteLine(badDetectedFailure
            ? "   OK  the out-of-order run was correctly flagged as failed."
            : "   FAIL the out-of-order run was not detected.");

        return (goodOk && badDetectedFailure) ? 0 : 1;
    }

    // === helpers ============================================================

    private static async Task<McpClient> ConnectAsync(
        string name, string dll, string arg, string? log = null)
    {
        var env = new Dictionary<string, string?>();
        if (log is not null)
        {
            env["MOCKMCP_LOG"] = log;
        }

        return await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = name,
            Command = "dotnet",
            Arguments = new[] { dll, arg },
            EnvironmentVariables = env.Count > 0 ? env : null,
            ShutdownTimeout = TimeSpan.FromSeconds(2),
        }));
    }

    private static async Task<McpClient> ConnectReplayAsync(string cassette) =>
        await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "replay",
            Command = "dotnet",
            Arguments = new[] { BuildPaths.ServerDll },
            EnvironmentVariables = new Dictionary<string, string?> { ["MOCKMCP_REPLAY"] = cassette },
            ShutdownTimeout = TimeSpan.FromSeconds(2),
        }));

    private static bool TryAssert(Action assertion)
    {
        try
        {
            assertion();
            return true;
        }
        catch (MockAssertionException)
        {
            return false;
        }
    }

    private static string Text(CallToolResult result) =>
        string.Join(" ", result.Content.OfType<TextContentBlock>().Select(b => b.Text.Replace('\n', ' ')));

    private static string Json(string value) => JsonSerializer.Serialize(value);

    private static void Banner(string text)
    {
        Console.WriteLine();
        Console.WriteLine(new string('=', text.Length + 4));
        Console.WriteLine($"  {text}");
        Console.WriteLine(new string('=', text.Length + 4));
    }

    private static void Step(string n, string text)
    {
        Console.WriteLine();
        Console.WriteLine($"[{n}] {text}");
    }

    private const string RealUpstreamFixture = """
    {
      "server": { "name": "real-github", "version": "1.0.0" },
      "tools": [
        {
          "name": "search_issues",
          "inputSchema": { "type": "object", "properties": { "query": { "type": "string" } } },
          "responses": [
            { "when": { "argsMatch": { "query": "(?i)good first issue" } },
              "content": [{ "type": "text", "text": "REAL: Found #101, #102, #145" }] }
          ],
          "default": { "content": [{ "type": "text", "text": "REAL: no results" }] }
        },
        {
          "name": "create_pull_request",
          "default": {
            "structuredContent": { "number": 4242, "state": "open" },
            "content": [{ "type": "text", "text": "REAL: Created PR #4242" }]
          }
        }
      ]
    }
    """;

    private const string StrictFixture = """
    {
      "server": { "name": "mock-github-strict", "version": "1.0.0" },
      "mode": "strict",
      "expectations": [
        {
          "tool": "search_issues",
          "when": { "argsMatch": { "query": "(?i)good first issue" } },
          "response": { "content": [{ "type": "text", "text": "Found #101, #102, #145" }] }
        },
        {
          "tool": "create_pull_request",
          "when": { "args": { "base": "main" } },
          "response": {
            "structuredContent": { "number": 4242 },
            "content": [{ "type": "text", "text": "Created PR #4242" }]
          }
        }
      ]
    }
    """;
}

/// <summary>Locates sibling build outputs (mock server + proxy) from the repo layout.</summary>
file static class BuildPaths
{
#if DEBUG
    private const string Configuration = "Debug";
#else
    private const string Configuration = "Release";
#endif

    private const string Tfm = "net10.0";

    public static string ServerDll => Path.Combine(
        SolutionDir, "src", "MockMcp.Server", "bin", Configuration, Tfm, "MockMcp.Server.dll");

    public static string ProxyDll => Path.Combine(
        SolutionDir, "src", "MockMcp.Proxy", "bin", Configuration, Tfm, "MockMcp.Proxy.dll");

    private static string SolutionDir { get; } = LocateSolutionDir();

    private static string LocateSolutionDir([CallerFilePath] string thisFile = "")
    {
        var dir = Path.GetDirectoryName(thisFile);
        while (dir is not null &&
               !File.Exists(Path.Combine(dir, "MockMcp.slnx")) &&
               !File.Exists(Path.Combine(dir, "MockMcp.sln")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return dir ?? throw new InvalidOperationException("Could not locate the MockMcp solution root.");
    }
}
