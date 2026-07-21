using System.Diagnostics;
using System.Runtime.CompilerServices;
using MockMcp.Assertions;
using MockMcp.CliShim;
using MockMcp.Core;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

// -----------------------------------------------------------------------------
// Sample: an app that behaves like a GitHub Copilot SDK host, but every GitHub
// interaction is MOCKED and hermetic:
//   * the "github" MCP server is replaced by mockmcp (fixture-driven), and
//   * the `gh` CLI is intercepted by PATH shims.
//
// This is the SDK-app equivalent of the Copilot CLI flow in run-copilot-cli.ps1.
// A real Copilot-SDK host connects to configured MCP servers over stdio and
// spawns shell tools exactly like this program does — so the same two mock
// integration points (MCP server command + PATH shims) apply unchanged.
// -----------------------------------------------------------------------------

return await Demo.RunAsync();

file static class Demo
{
    public static async Task<int> RunAsync()
    {
        Banner("MockMCP sample: hermetic GitHub Copilot-SDK host");

        // A per-run working directory holds the generated shims and the call logs.
        var work = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "mockmcp-sample", Guid.NewGuid().ToString("N"))).FullName;
        var mcpLog = Path.Combine(work, "mcp-calls.jsonl");
        var cliLog = Path.Combine(work, "gh-calls.jsonl");
        var catalogLog = Path.Combine(work, "clicatalog-calls.jsonl");

        var baseDir = AppContext.BaseDirectory;
        var ghFixture = Path.Combine(baseDir, "gh.mock.json");
        var mcpFixture = Path.Combine(baseDir, "github-mcp.mock.json");
        var catalogFixture = Path.Combine(baseDir, "clicatalog-mcp.mock.json");

        // --- Step 1: generate `gh` PATH shims -------------------------------
        Step("1", "Generate `gh` CLI shims and prepend them to PATH");
        var shimDir = Path.Combine(work, "shims");
        var runtime = RuntimeInvocation.DotnetDll(BuildPaths.MockCliDll);
        var ghCli = FixtureLoader.LoadCli(ghFixture);
        ShimGenerator.Generate(ghCli.Commands.Keys, ghFixture, runtime, shimDir);
        Console.WriteLine($"   shims: {shimDir}  (commands: {string.Join(", ", ghCli.Commands.Keys)})");

        // --- Step 2: connect to the mock GitHub MCP server ------------------
        Step("2", "Connect to the mock `github` MCP server (stdio)");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "github",
            Command = "dotnet",
            Arguments = new[] { BuildPaths.MockServerDll, mcpFixture },
            EnvironmentVariables = new Dictionary<string, string?> { ["MOCKMCP_LOG"] = mcpLog },
            ShutdownTimeout = TimeSpan.FromSeconds(2),
        });

        await using var client = await McpClient.CreateAsync(transport);
        Console.WriteLine($"   connected to server '{client.ServerInfo.Name}' v{client.ServerInfo.Version}");

        var tools = await client.ListToolsAsync();
        Console.WriteLine($"   tools/list: {string.Join(", ", tools.Select(t => t.Name))}");

        // --- Step 3: the agent calls GitHub MCP tools -----------------------
        Step("3", "Agent calls GitHub MCP tools (answered from the fixture)");

        var search = await client.CallToolAsync("search_issues",
            new Dictionary<string, object?> { ["owner"] = "octo-org", ["repo"] = "octo-repo", ["query"] = "good first issue" });
        Console.WriteLine("   search_issues(good first issue) ->");
        PrintText(search);

        var pr = await client.CallToolAsync("create_pull_request", new Dictionary<string, object?>
        {
            ["owner"] = "octo-org",
            ["repo"] = "octo-repo",
            ["title"] = "Fix typo in README",
            ["head"] = "fix/readme-typo",
            ["base"] = "main",
        });
        Console.WriteLine("   create_pull_request(...) ->");
        PrintText(pr);
        if (pr.StructuredContent is { } sc)
        {
            Console.WriteLine($"   structuredContent: {sc.GetRawText()}");
        }

        // --- Step 4: the agent runs a `gh` command (hits the shim) ----------
        Step("4", "Agent runs a `gh` shell command (intercepted by the PATH shim)");
        var (ghOut, ghErr, ghExit) = RunShellCommand("gh pr list", shimDir, cliLog);
        Console.WriteLine($"   $ gh pr list   (exit {ghExit})");
        foreach (var line in ghOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            Console.WriteLine($"     {line}");
        }
        if (!string.IsNullOrWhiteSpace(ghErr))
        {
            Console.WriteLine($"     [stderr] {ghErr.Trim()}");
        }

        // --- Step 5: the agent uses a CUSTOM MCP server ---------------------
        // Same integration point as github: launch the custom server by command
        // and connect over stdio. Here we REPLACE it with a fixture so the run is
        // deterministic; to test against the *real* custom server instead, wrap it
        // with `mockmcp proxy clicatalog-proxy.json` (see the walkthrough).
        Step("5", "Agent uses a custom MCP server ('cli-catalog' -> get_clis)");
        var catalogTransport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "cli-catalog",
            Command = "dotnet",
            Arguments = new[] { BuildPaths.MockServerDll, catalogFixture },
            EnvironmentVariables = new Dictionary<string, string?> { ["MOCKMCP_LOG"] = catalogLog },
            ShutdownTimeout = TimeSpan.FromSeconds(2),
        });

        await using (var catalog = await McpClient.CreateAsync(catalogTransport))
        {
            var catalogTools = await catalog.ListToolsAsync();
            Console.WriteLine($"   connected to '{catalog.ServerInfo.Name}'; tools: {string.Join(", ", catalogTools.Select(t => t.Name))}");

            var az = await catalog.CallToolAsync("get_clis",
                new Dictionary<string, object?> { ["name"] = "az", ["depth"] = "existence" });
            Console.WriteLine("   get_clis(name=az) ->");
            PrintText(az);

            var runtimes = await catalog.CallToolAsync("get_clis",
                new Dictionary<string, object?> { ["query"] = "container runtime" });
            Console.WriteLine("   get_clis(query=\"container runtime\") ->");
            PrintText(runtimes);
        }

        // The MCP servers write their logs as they handle calls; give them a moment.
        await Task.Delay(200);

        // --- Step 6: assert on exactly what the agent did -------------------
        Step("6", "Assert on the recorded calls (deterministic, no NL parsing)");
        try
        {
            CallLog.Load(mcpLog)
                .AssertToolCalled("search_issues")
                .AssertToolCalledWith("search_issues", """{"query":"good first issue"}""")
                .AssertToolCalled("create_pull_request")
                .AssertCallCount("create_pull_request", 1)
                .AssertToolNotCalled("delete_repository")
                .AssertCallOrder("search_issues", "create_pull_request");

            CallLog.Load(cliLog).AssertCommandCalled("gh");

            CallLog.Load(catalogLog)
                .AssertToolCalled("get_clis")
                .AssertToolCalledWith("get_clis", """{"name":"az"}""")
                .AssertCallCount("get_clis", 2);

            Console.WriteLine("   OK  all assertions passed.");
        }
        catch (MockAssertionException ex)
        {
            Console.WriteLine($"   FAIL  {ex.Message}");
            return 1;
        }

        Console.WriteLine();
        Console.WriteLine($"MCP call log (github):      {mcpLog}");
        Console.WriteLine($"MCP call log (cli-catalog): {catalogLog}");
        Console.WriteLine($"gh  call log:               {cliLog}");
        Banner("Done — GitHub and the custom MCP were both mocked and recorded.");
        return 0;
    }

    private static void PrintText(CallToolResult result)
    {
        foreach (var block in result.Content.OfType<TextContentBlock>())
        {
            foreach (var line in block.Text.Split('\n'))
            {
                Console.WriteLine($"     {line}");
            }
        }
    }

    private static (string stdout, string stderr, int exit) RunShellCommand(
        string command, string shimDir, string cliLog)
    {
        ProcessStartInfo psi;
        if (OperatingSystem.IsWindows())
        {
            psi = new ProcessStartInfo("cmd.exe");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(command);
        }
        else
        {
            psi = new ProcessStartInfo("/bin/sh");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
        }

        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        psi.EnvironmentVariables["MOCKCLI_LOG"] = cliLog;
        var sep = OperatingSystem.IsWindows() ? ";" : ":";
        psi.EnvironmentVariables["PATH"] = shimDir + sep + psi.EnvironmentVariables["PATH"];

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit(30_000);
        return (stdout, stderr, process.ExitCode);
    }

    private static void Banner(string text)
    {
        Console.WriteLine();
        Console.WriteLine(new string('=', text.Length + 4));
        Console.WriteLine($"  {text}");
        Console.WriteLine(new string('=', text.Length + 4));
        Console.WriteLine();
    }

    private static void Step(string n, string text)
    {
        Console.WriteLine();
        Console.WriteLine($"[{n}] {text}");
    }
}

/// <summary>Locates sibling build outputs (mock server + CLI runtime) from the repo layout.</summary>
file static class BuildPaths
{
#if DEBUG
    private const string Configuration = "Debug";
#else
    private const string Configuration = "Release";
#endif

    private const string Tfm = "net10.0";

    public static string MockServerDll => Path.Combine(
        SolutionDir, "src", "MockMcp.Server", "bin", Configuration, Tfm, "MockMcp.Server.dll");

    public static string MockCliDll => Path.Combine(
        SolutionDir, "src", "MockMcp.CliShim", "bin", Configuration, Tfm, "mockcli.dll");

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
