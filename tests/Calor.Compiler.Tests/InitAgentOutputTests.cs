using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Calor.Compiler.Commands;
using Calor.Compiler.Init;
using Calor.Compiler.Mcp;
using Calor.Compiler.SelfCheck;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// #1650 part 3: runs each agent's initializer at its default into an empty project and checks the
/// files on disk, not the embedded templates. Hook commands run through the real CLI entry point,
/// in a child process, exactly as the agent's generated configuration spells them.
/// </summary>
public sealed class InitAgentOutputTests : IDisposable
{
    // #1809 added the sentence; #1825 widens it to `.calr` tests. Both forms name tests/.
    private const string TestFileRule = "test files under `tests/`.";
    private const string InlineRule = "Rule 0: Read the primer below before writing Calor";
    private const string PointerRule = "Rule 0: Read `calor://primer` before writing Calor";
    private static readonly Regex DotNetVersion = new(@"\.NET \d", RegexOptions.Compiled);
    private static readonly Regex FourFieldHeader = new(@"§A?F\{[^}]*:[^}]*:[^}]*:[^}]*\}", RegexOptions.Compiled);
    private static readonly Regex BindEquals = new(@"§B\{[^}]*\}\s*=", RegexOptions.Compiled);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"calor-init-agent-{Guid.NewGuid():N}");

    public InitAgentOutputTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    public static TheoryData<string> Agents()
    {
        var data = new TheoryData<string>();
        foreach (var agent in AiInitializerFactory.SupportedAgents)
            data.Add(agent);
        return data;
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public async Task DefaultInit_WritesCheckedInstructionsAndWorkingHooks(string agent)
    {
        var project = Path.Combine(_root, "project");
        var (result, written) = await InitAsync(agent, project, inlinePrimer: null);
        var instructionPath = Path.Combine(project, AiInitializerFactory.InstructionFile(agent));
        Assert.Contains(instructionPath, result.CreatedFiles);
        var instructions = File.ReadAllText(instructionPath);

        // (a) Default form, compiled programs and the removed-form scan.
        Assert.Equal(AiInitializerFactory.DefaultInlinePrimer(agent), instructions.Contains(InlineRule, StringComparison.Ordinal));
        var programs = ExemplarCompileChecker.ExtractCompletePrograms(instructions);
        Assert.Equal(AiInitializerFactory.DefaultInlinePrimer(agent), programs.Count > 0);
        var compileErrors = ExemplarCompileChecker.Check(new DocFile(instructionPath, instructions));
        Assert.True(compileErrors.Count == 0, string.Join("\n", compileErrors.Select(d => d.Message)));
        Assert.DoesNotContain('§', instructions);
        Assert.Empty(FourFieldHeader.Matches(instructions));
        Assert.Empty(BindEquals.Matches(instructions));

        // (b) Every named tool and resource is registered.
        var handler = new McpMessageHandler(verbose: false);
        var tools = handler.GetRegisteredToolNamesForTest();
        var resources = handler.GetRegisteredResourceUrisForTest();
        Assert.All(Regex.Matches(instructions, @"calor_[a-z_]+").Select(m => m.Value).Distinct(), tool => Assert.Contains(tool, tools));
        Assert.All(Regex.Matches(instructions, @"calor://[a-z\-]+").Select(m => m.Value).Distinct(), uri => Assert.Contains(uri, resources));

        // No always-loaded text names a .NET version (#1639).
        Assert.DoesNotMatch(DotNetVersion, instructions);

        // (c), (d) The #1823 record makes the agent file the carrier of the rules (decision 3, option b).
        Assert.Contains(TestFileRule, instructions);
        var commands = HookCommands(written);
        var installsWriteHook = commands.Any(c => c.Contains("validate-write", StringComparison.Ordinal)
                                                  || c.Contains("codex-write --phase pre", StringComparison.Ordinal));
        Assert.Equal(AiInitializerFactory.InstallsWriteHook(agent), installsWriteHook);
        if (!installsWriteHook)
        {
            Assert.Empty(commands);
            Assert.False(ExemplarCompileChecker.ClaimsHook(instructions), $"{agent}'s instruction file claims a hook.");
        }

        var calor = CalorShim(project);
        foreach (var command in commands.Where(c => c.Contains("validate-write", StringComparison.Ordinal)
                                                    || c.Contains("codex-write --phase pre", StringComparison.Ordinal)))
        {
            Assert.True(RunHook(command, project, calor, "tests/NewTests.cs", "public class NewTests { }").Allowed,
                $"'{command}' blocked a new C# file under tests/.");
            Assert.False(RunHook(command, project, calor, "src/New.cs", "public class New { }").Allowed,
                $"'{command}' allowed a new C# file outside tests/.");
        }

        // (f) Every installed hook is a registered subcommand and allows a valid current .calr write.
        var subcommands = HookCommand.Create().Subcommands.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        var source = EmbeddedResourceHelper.ReadResource("Calor.Compiler.Resources.starter.calr.txt");
        Directory.CreateDirectory(Path.Combine(project, "src"));
        File.WriteAllText(Path.Combine(project, "src", "Starter.calr"), source);
        foreach (var command in commands)
        {
            Assert.Contains(command.Split(' ')[2], subcommands);
            var run = RunHook(command, project, calor, "src/Starter.calr", source);
            Assert.True(run.Allowed, $"'{command}' did not allow a valid .calr write: {run.Output}");
        }

        // validate-ids is kept: it still blocks a write whose declaration identity cannot be read.
        var idsHooks = commands.Where(c => c.Contains("validate-ids", StringComparison.Ordinal)).ToList();
        if (idsHooks.Count > 0)
        {
            Directory.CreateDirectory(Path.Combine(project, ".calor"));
            File.WriteAllText(Path.Combine(project, ".calor", "ids.json"), "{broken");
            foreach (var command in idsHooks)
                Assert.False(RunHook(command, project, calor, "src/Starter.calr", source).Allowed,
                    $"'{command}' allowed a write with an unreadable identity sidecar.");
        }
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public async Task NonDefaultPrimerForm_StaysSelectableAndNamesNoDotNetVersion(string agent)
    {
        var inline = !AiInitializerFactory.DefaultInlinePrimer(agent);
        var project = Path.Combine(_root, "other-form");
        await InitAsync(agent, project, inline);
        var text = File.ReadAllText(Path.Combine(project, AiInitializerFactory.InstructionFile(agent)));
        Assert.Contains(inline ? InlineRule : PointerRule, text);
        Assert.Equal(inline, text.Contains(McpMessageHandler.GetPrimerContentPublic().Trim(), StringComparison.Ordinal));
        Assert.DoesNotMatch(DotNetVersion, text);
        Assert.DoesNotMatch(DotNetVersion, McpMessageHandler.GetPrimerContentPublic());
        Assert.DoesNotMatch(DotNetVersion, new McpMessageHandler(verbose: false).GetServerInstructionsForTest());
    }

    /// <summary>
    /// Run once, not per agent: the command is the same for every agent (#1650 part 3).
    /// A test file under tests/ in an initialized project is found and run.
    /// </summary>
    [Fact]
    public async Task InitializedProject_CheckRunsATestUnderTests()
    {
        var project = Path.Combine(_root, "checked");
        await InitAsync("claude", project, inlinePrimer: null);
        File.WriteAllText(Path.Combine(project, "math.calr"), """
            module MathUtil MathUtil block
              func Add (int:a, int:b) → int
                !
                return (a + b)
            """);
        Directory.CreateDirectory(Path.Combine(project, "tests"));
        File.WriteAllText(Path.Combine(project, "tests", "MathTests.cs"), """
            using Xunit;
            public sealed class MathTests
            {
                [Fact]
                public void Sum() => Assert.Equal(5, MathUtil.MathUtilModule.Add(2, 3));
            }
            """);
        // #1825: a test written in Calor sits next to the C# one and runs too.
        File.WriteAllText(Path.Combine(project, "tests", "CalorMathTests.calr"), """
            module CalorMathTests
              using Xunit
              class CalorMathTests
                func Sum [@Fact] public () → void
                  ! unknown
                  Assert.Equal(5, MathUtil.Add(2, 3))
            """);
        var cli = CliTestHarness.RunCli(project, "check", project, "--format", "json", "--timeout", "600");
        Assert.NotEqual(TestCommand.NoTestsExitCode, cli.ExitCode);
        var output = JsonDocument.Parse(cli.StdOut).RootElement;
        var test = Assert.Single(output.GetProperty("stages").EnumerateArray(), s => s.GetProperty("name").GetString() == "test");
        Assert.True(test.GetProperty("status").GetString() == "passed", cli.StdOut);
        Assert.Equal(2, output.GetProperty("testsRun").GetInt32());
    }

    /// <summary>
    /// #1650 part 4: the file tables in <c>docs/cli/init.md</c> and the agent's getting-started page
    /// list exactly the files its initializer reports, and neither page names an unregistered tool.
    /// </summary>
    [Theory]
    [MemberData(nameof(Agents))]
    public async Task Documentation_ListsExactlyTheFilesInitWrites(string agent)
    {
        var project = Path.Combine(_root, "documented");
        var (_, written) = await InitAsync(agent, project, inlinePrimer: null);
        var claudeJson = Path.Combine(_root, ".claude.json");
        var expected = written.Select(path => path == claudeJson ? "~/.claude.json"
                : Path.GetRelativePath(project, path).Replace('\\', '/'))
            .OrderBy(p => p, StringComparer.Ordinal).ToList();

        var repo = CliTestHarness.FindRepoRoot();
        var initDoc = File.ReadAllText(Path.Combine(repo, "docs", "cli", "init.md"));
        var heading = initDoc.IndexOf($"(`--ai {agent}`)", StringComparison.Ordinal);
        Assert.True(heading >= 0, $"docs/cli/init.md has no section for --ai {agent}.");
        var next = initDoc.IndexOf("\n### ", heading, StringComparison.Ordinal);
        var section = next < 0 ? initDoc[heading..] : initDoc[heading..next];
        var page = File.ReadAllText(Path.Combine(repo, "website", "content", "getting-started", $"{agent}-integration.mdx"));

        var tools = new McpMessageHandler(verbose: false).GetRegisteredToolNamesForTest();
        foreach (var (name, text) in new[] { ("docs/cli/init.md", section), ($"{agent}-integration.mdx", page) })
        {
            Assert.Equal(expected, FileTable(text, name));
            var phantoms = Regex.Matches(text, @"calor_[a-z_]+").Select(m => m.Value).Distinct()
                .Where(tool => !tools.Contains(tool)).ToList();
            Assert.True(phantoms.Count == 0, $"{name} names unregistered tools: {string.Join(", ", phantoms)}");
        }
    }

    /// <summary>The first column of the first <c>| File | Purpose |</c> table, sorted.</summary>
    private static List<string> FileTable(string markdown, string source)
    {
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var header = Array.FindIndex(lines, line => Regex.IsMatch(line, @"^\|\s*File\s*\|\s*Purpose\s*\|"));
        Assert.True(header >= 0, $"{source} has no | File | Purpose | table.");
        return lines.Skip(header + 2).TakeWhile(line => line.StartsWith('|'))
            .Select(line => Regex.Match(line, @"^\|\s*`([^`]+)`").Groups[1].Value)
            .OrderBy(p => p, StringComparer.Ordinal).ToList();
    }

    private async Task<(InitResult Result, IReadOnlyList<string> Written)> InitAsync(string agent, string project, bool? inlinePrimer)
    {
        Directory.CreateDirectory(project);
        var initializer = AiInitializerFactory.Create(agent, inlinePrimer ?? AiInitializerFactory.DefaultInlinePrimer(agent));
        if (initializer is ClaudeInitializer claude)
            claude.ClaudeJsonPathOverride = Path.Combine(_root, ".claude.json");
        var result = await initializer.InitializeAsync(project, force: false);
        Assert.True(result.Success, string.Join("\n", result.Messages.Concat(result.Warnings)));
        return (result, result.CreatedFiles.Concat(result.UpdatedFiles).ToList());
    }

    /// <summary>Every <c>calor hook ...</c> command in a JSON or TOML file the initializer wrote.</summary>
    private static List<string> HookCommands(IEnumerable<string> files)
    {
        var commands = new List<string>();
        foreach (var file in files.Where(File.Exists))
        {
            foreach (Match match in Regex.Matches(File.ReadAllText(file), "\"(calor hook [^\"]*)\""))
                commands.Add(match.Groups[1].Value);
        }
        return commands.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// A <c>calor</c> on PATH for hooks that start the CLI again (post-write-lint runs <c>calor lint</c>).
    /// </summary>
    private string? CalorShim(string project)
    {
        if (OperatingSystem.IsWindows())
            return null;
        var bin = Path.Combine(_root, "bin");
        Directory.CreateDirectory(bin);
        var shim = Path.Combine(bin, "calor");
        File.WriteAllText(shim, $"#!/bin/sh\nexec dotnet \"{CliTestHarness.FindCalorDll()}\" \"$@\"\n");
        File.SetUnixFileMode(shim, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return bin;
    }

    /// <summary>
    /// Runs one generated hook command as the agent would: <c>$TOOL_INPUT</c> becomes the tool
    /// input JSON, and Codex's <c>codex-write</c> reads its envelope (an apply_patch command) on stdin.
    /// </summary>
    private static (bool Allowed, string Output) RunHook(string command, string project, string? pathDirectory,
        string relativePath, string content)
    {
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("calor", parts[0]);
        var absolute = Path.Combine(project, relativePath);
        var toolInput = parts[2] == "validate-edit"
            ? JsonSerializer.Serialize(new { file_path = absolute, old_string = content, new_string = content })
            : JsonSerializer.Serialize(new { file_path = absolute, content });
        string? stdin = null;
        if (parts[2] == "codex-write")
        {
            var patch = $"*** Begin Patch\n*** Add File: {relativePath}\n"
                        + string.Concat(content.Split('\n').Select(line => "+" + line + "\n")) + "*** End Patch";
            stdin = new JsonObject { ["tool_input"] = new JsonObject { ["command"] = patch } }.ToJsonString();
        }
        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = project,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add(CliTestHarness.FindCalorDll());
        psi.ArgumentList.Add("--no-telemetry");
        foreach (var part in parts.Skip(1))
            psi.ArgumentList.Add(part == "$TOOL_INPUT" ? toolInput : part);
        if (pathDirectory != null)
            psi.Environment["PATH"] = pathDirectory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        using var process = Process.Start(psi)!;
        process.StandardInput.Write(stdin ?? "");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(120_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException(command);
        }
        var output = stdout.Result + stderr.Result;
        if (parts.Contains("gemini"))
        {
            // Gemini CLI reads the decision from the JSON on stdout.
            var decision = JsonDocument.Parse(stdout.Result).RootElement.GetProperty("decision").GetString();
            return (decision == "allow", output);
        }
        return (process.ExitCode == 0, output);
    }
}
