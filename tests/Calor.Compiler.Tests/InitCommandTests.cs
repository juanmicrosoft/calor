using Calor.Compiler.Init;
using Calor.Compiler.Mcp;
using Xunit;
using Xunit.Abstractions;

namespace Calor.Compiler.Tests;

public class InitCommandTests : IDisposable
{
    private readonly string _testDirectory;
    private readonly string _claudeJsonPath;
    private readonly ITestOutputHelper _output;

    public InitCommandTests(ITestOutputHelper output)
    {
        _output = output;
        _testDirectory = Path.Combine(Path.GetTempPath(), $"calor-init-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testDirectory);
        _claudeJsonPath = Path.Combine(_testDirectory, ".claude.json");
    }

    private ClaudeInitializer CreateInitializer() =>
        new() { ClaudeJsonPathOverride = _claudeJsonPath };

    [Theory]
    [InlineData("claude", "CLAUDE.md")]
    [InlineData("codex", "AGENTS.md")]
    [InlineData("gemini", "GEMINI.md")]
    [InlineData("github", ".github/copilot-instructions.md")]
    public async Task PrimerDelivery_RoundTripsExactDefaultAndPreservesUserText(string agent, string file)
    {
        async Task Initialize(IAiInitializer initializer, bool force)
        {
            if (initializer is ClaudeInitializer claude)
                claude.ClaudeJsonPathOverride = _claudeJsonPath;
            var result = await initializer.InitializeAsync(_testDirectory, force);
            Assert.True(result.Success, string.Join("\n", result.Messages));
        }

        await Initialize(AiInitializerFactory.Create(agent), false);
        var path = Path.Combine(_testDirectory, file);
        var pointer = EmbeddedResourceHelper.ReadTemplate(Path.GetFileName(file) + ".template")
            .Replace("{{VERSION}}", EmbeddedResourceHelper.GetVersion());
        Assert.Equal(pointer, await File.ReadAllTextAsync(path));
        await File.WriteAllTextAsync(path, "User header\n" + pointer + "\nUser footer\n");

        await Initialize(AiInitializerFactory.Create(agent, inlinePrimer: true), true);
        var contents = await File.ReadAllTextAsync(path);
        var section = contents["User header\n".Length..^"\nUser footer\n".Length];
        var primer = McpMessageHandler.GetPrimerContentPublic();
        Assert.Equal(2, section.Split(primer, StringSplitOptions.None).Length);
        Assert.StartsWith("<!-- BEGIN CalorC SECTION", section);
        Assert.EndsWith("<!-- END CalorC SECTION -->\n", section);
        Assert.DoesNotContain("Read `calor://primer`", section);
        var inlineCount = ProxyTokenizer.Count(section);
        var pointerCount = ProxyTokenizer.Count(pointer);
        var primerCount = ProxyTokenizer.Count(primer);
        _output.WriteLine($"{agent}: pointer {pointerCount}; inline {inlineCount}; primer {primerCount}");
        Assert.True(inlineCount <= pointerCount + primerCount + 50);

        await Initialize(AiInitializerFactory.Create(agent, inlinePrimer: false), true);
        Assert.Equal("User header\n" + pointer + "\nUser footer\n", await File.ReadAllTextAsync(path));
    }

    /// <summary>
    /// #1823 decisions 1 and 2 (<c>docs/plans/0.32-delivery-and-budget-record.md</c>): the primer form
    /// <c>calor init --ai &lt;agent&gt;</c> writes without <c>--primer</c>, the other form stays selectable,
    /// and no starter file is written by default. Claude and Codex default to the pointer form since #1820
    /// recorded both reading <c>calor://primer</c> (the record's 2026-12-12 line).
    /// </summary>
    [Theory]
    [InlineData("claude", "CLAUDE.md", false)]
    [InlineData("codex", "AGENTS.md", false)]
    [InlineData("gemini", "GEMINI.md", true)]
    [InlineData("github", ".github/copilot-instructions.md", true)]
    public void Init_WritesRecordedDefaultPrimerFormAndKeepsTheOtherSelectable(string agent, string file, bool inlineByDefault)
    {
        var project = CreateStarterProject("App");
        var home = Directory.CreateDirectory(Path.Combine(_testDirectory, "home")).FullName;
        var environment = new Dictionary<string, string> { ["HOME"] = home, ["USERPROFILE"] = home };
        var primer = McpMessageHandler.GetPrimerContentPublic();
        bool Inlined(params string[] extra)
        {
            var (code, stdout, stderr) = CliTestHarness.RunCli(
                _testDirectory, environment, ["init", "--ai", agent, "--project", project, .. extra]);
            Assert.True(code == 0, stdout + stderr);
            return File.ReadAllText(Path.Combine(_testDirectory, file)).Contains(primer, StringComparison.Ordinal);
        }

        Assert.Equal(inlineByDefault, Inlined());
        Assert.Empty(Directory.GetFiles(_testDirectory, "*.calr", SearchOption.AllDirectories));
        Assert.Equal(!inlineByDefault, Inlined("--force", "--primer", inlineByDefault ? "pointer" : "inline"));
        Assert.Equal(inlineByDefault, Inlined("--force", "--primer", inlineByDefault ? "inline" : "pointer"));
    }

    [Fact]
    public void Init_StarterUsesSelectedProjectAndOnlyReplacesOnForce()
    {
        var project = CreateStarterProject("Library");
        var starter = Path.Combine(Path.GetDirectoryName(project)!, "Branching.calr");
        RunSuccessfulInit("--project", project, "--ai", "github");
        Assert.False(File.Exists(starter));
        RunSuccessfulInit("--project", project, "--ai", "github", "--primer", "inline", "--starter");
        var instructions = Path.Combine(_testDirectory, ".github", "copilot-instructions.md");
        Assert.Contains(McpMessageHandler.GetPrimerContentPublic(), File.ReadAllText(instructions));
        var source = File.ReadAllText(starter);
        Assert.StartsWith("module Branching\n", source);
        var compiled = Program.Compile(source, starter, new CompilationOptions());
        Assert.False(compiled.HasErrors, string.Join("\n", compiled.Diagnostics));

        File.WriteAllText(starter, "user-owned\n");
        Assert.Contains("Left unchanged", RunSuccessfulInit("--project", project, "--starter"));
        Assert.Equal("user-owned\n", File.ReadAllText(starter));
        RunSuccessfulInit("--project", project, "--starter", "--force", "--ai", "github", "--primer", "pointer");
        Assert.Equal(source, File.ReadAllText(starter));
        Assert.DoesNotContain(McpMessageHandler.GetPrimerContentPublic(), File.ReadAllText(instructions));
    }

    [Fact]
    public void Init_StarterUsesOnlyFirstConfiguredSolutionProject()
    {
        CreateStarterProject("Second");
        CreateStarterProject("First");
        File.WriteAllText(Path.Combine(_testDirectory, "Example.slnx"), """
            <Solution>
              <Project Path="Missing/Missing.csproj" />
              <Project Path="Second/Second.csproj" />
              <Project Path="First/First.csproj" />
            </Solution>
            """);
        RunSuccessfulInit("--solution", "Example.slnx");
        RunSuccessfulInit("--solution", "Example.slnx", "--starter");
        Assert.Equal(Path.Combine(_testDirectory, "Second", "Branching.calr"),
            Assert.Single(Directory.GetFiles(_testDirectory, "*.calr", SearchOption.AllDirectories)));
    }

    private string CreateStarterProject(string name)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_testDirectory, name));
        var project = Path.Combine(directory.FullName, name + ".csproj");
        File.WriteAllText(project, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        return project;
    }

    private string RunSuccessfulInit(params string[] args)
    {
        var (code, stdout, stderr) = CliTestHarness.RunCli(_testDirectory, ["init", .. args]);
        Assert.True(code == 0, stdout + stderr);
        return stdout;
    }

    [Theory]
    [InlineData("codex", new[] { "AGENTS.md", ".codex/config.toml", ".codex/hooks.json" })]
    [InlineData("gemini", new[] { "GEMINI.md", ".gemini/settings.json" })]
    [InlineData("github", new[] { ".github/copilot-instructions.md", ".vscode/mcp.json" })]
    public async Task Initializer_CreatesDocumentedArtifactsWithoutInstallingSkills(
        string agent, string[] expectedPaths)
    {
        var result = await AiInitializerFactory.Create(agent).InitializeAsync(_testDirectory, force: false);
        Assert.True(result.Success, string.Join("\n", result.Messages));
        var expected = expectedPaths.Select(path => Path.Combine(_testDirectory, path)).ToArray();
        Assert.Equal(expected.Order(StringComparer.Ordinal),
            result.CreatedFiles.Concat(result.UpdatedFiles).Order(StringComparer.Ordinal));
        Assert.All(expected, path => Assert.True(File.Exists(path), path));
        Assert.Empty(Directory.EnumerateFiles(_testDirectory, "SKILL.md", SearchOption.AllDirectories));
    }

    public void Dispose()
    {
        if (Directory.Exists(_testDirectory))
        {
            Directory.Delete(_testDirectory, recursive: true);
        }
    }

    [Fact]
    public void EmbeddedResourceHelper_ReadTemplate_ReturnsClaudeMdTemplate()
    {
        var content = EmbeddedResourceHelper.ReadTemplate("CLAUDE.md.template");

        Assert.NotEmpty(content);
        Assert.Contains("Calor-First Project", content);
        Assert.Contains("{{VERSION}}", content);
        Assert.Contains("<!-- BEGIN CalorC SECTION - DO NOT EDIT -->", content);
        Assert.Contains("<!-- END CalorC SECTION -->", content);
    }

    [Fact]
    public void EmbeddedResourceHelper_GetVersion_ReturnsVersionString()
    {
        var version = EmbeddedResourceHelper.GetVersion();

        Assert.NotEmpty(version);
        Assert.Matches(@"^\d+\.\d+\.\d+", version);
    }

    [Fact]
    public void AiInitializerFactory_SupportedAgents_ContainsExpectedTypes()
    {
        Assert.Contains("claude", AiInitializerFactory.SupportedAgents);
        Assert.Contains("codex", AiInitializerFactory.SupportedAgents);
        Assert.Contains("gemini", AiInitializerFactory.SupportedAgents);
        Assert.Contains("github", AiInitializerFactory.SupportedAgents);
    }

    [Fact]
    public void AiInitializerFactory_Create_ReturnsClaudeInitializer()
    {
        var initializer = AiInitializerFactory.Create("claude");

        Assert.IsType<ClaudeInitializer>(initializer);
        Assert.Equal("Claude Code", initializer.AgentName);
    }

    [Fact]
    public void AiInitializerFactory_Create_IsCaseInsensitive()
    {
        var lower = AiInitializerFactory.Create("claude");
        var upper = AiInitializerFactory.Create("CLAUDE");
        var mixed = AiInitializerFactory.Create("Claude");

        Assert.IsType<ClaudeInitializer>(lower);
        Assert.IsType<ClaudeInitializer>(upper);
        Assert.IsType<ClaudeInitializer>(mixed);
    }

    [Fact]
    public void AiInitializerFactory_Create_ThrowsForUnknownType()
    {
        var ex = Assert.Throws<ArgumentException>(() => AiInitializerFactory.Create("unknown"));

        Assert.Contains("Unknown AI agent type", ex.Message);
        Assert.Contains("unknown", ex.Message);
    }

    [Fact]
    public void AiInitializerFactory_IsSupported_ReturnsTrueForValidTypes()
    {
        Assert.True(AiInitializerFactory.IsSupported("claude"));
        Assert.True(AiInitializerFactory.IsSupported("CLAUDE"));
        Assert.True(AiInitializerFactory.IsSupported("codex"));
    }

    [Fact]
    public void AiInitializerFactory_IsSupported_ReturnsFalseForInvalidTypes()
    {
        Assert.False(AiInitializerFactory.IsSupported("unknown"));
        Assert.False(AiInitializerFactory.IsSupported(""));
    }

    [Fact]
    public async Task ClaudeInitializer_Initialize_CreatesClaudeMdWithMarkers()
    {
        var initializer = CreateInitializer();

        var result = await initializer.InitializeAsync(_testDirectory, force: false);

        var claudeMdPath = Path.Combine(_testDirectory, "CLAUDE.md");
        Assert.True(File.Exists(claudeMdPath));
        Assert.Contains(claudeMdPath, result.CreatedFiles);

        var content = await File.ReadAllTextAsync(claudeMdPath);
        Assert.Contains("Calor-First Project", content);
        Assert.DoesNotContain("{{VERSION}}", content); // Version should be replaced
        Assert.Matches(@"calor v\d+\.\d+\.\d+", content);
        Assert.Contains("<!-- BEGIN CalorC SECTION - DO NOT EDIT -->", content);
        Assert.Contains("<!-- END CalorC SECTION -->", content);
    }

    [Fact]
    public async Task ClaudeInitializer_Initialize_ReplacesExistingCalorSection()
    {
        var initializer = CreateInitializer();
        var claudeMdPath = Path.Combine(_testDirectory, "CLAUDE.md");

        // Create CLAUDE.md with user content and an existing Calor section
        var existingContent = @"# My Project

Some user documentation here.

<!-- BEGIN CalorC SECTION - DO NOT EDIT -->
## Old Calor Section
This is old content that should be replaced.
<!-- END CalorC SECTION -->

## More User Content
This should be preserved.
";
        await File.WriteAllTextAsync(claudeMdPath, existingContent);

        // Run init
        var result = await initializer.InitializeAsync(_testDirectory, force: false);

        Assert.True(result.Success);
        Assert.Contains(claudeMdPath, result.UpdatedFiles);

        var content = await File.ReadAllTextAsync(claudeMdPath);

        // User content should be preserved
        Assert.Contains("# My Project", content);
        Assert.Contains("Some user documentation here.", content);
        Assert.Contains("## More User Content", content);
        Assert.Contains("This should be preserved.", content);

        // Old Calor content should be replaced
        Assert.DoesNotContain("Old Calor Section", content);
        Assert.DoesNotContain("This is old content that should be replaced.", content);

        // New Calor content should be present
        Assert.Contains("## Calor-First Project", content);
        Assert.Matches(@"calor v\d+\.\d+\.\d+", content);
    }

    [Fact]
    public async Task ClaudeInitializer_Initialize_AppendsCalorSectionWhenNoMarkers()
    {
        var initializer = CreateInitializer();
        var claudeMdPath = Path.Combine(_testDirectory, "CLAUDE.md");

        // Create CLAUDE.md without Calor section markers
        var existingContent = @"# My Project

This is my custom documentation.

## Build Instructions
Run `dotnet build` to compile.
";
        await File.WriteAllTextAsync(claudeMdPath, existingContent);

        // Run init
        var result = await initializer.InitializeAsync(_testDirectory, force: false);

        Assert.True(result.Success);
        Assert.Contains(claudeMdPath, result.UpdatedFiles);

        var content = await File.ReadAllTextAsync(claudeMdPath);

        // Original content should be preserved
        Assert.Contains("# My Project", content);
        Assert.Contains("This is my custom documentation.", content);
        Assert.Contains("## Build Instructions", content);

        // Calor section should be appended
        Assert.Contains("<!-- BEGIN CalorC SECTION - DO NOT EDIT -->", content);
        Assert.Contains("<!-- END CalorC SECTION -->", content);
        Assert.Contains("## Calor-First Project", content);

        // Calor section should come after original content
        var userContentIndex = content.IndexOf("## Build Instructions");
        var calorSectionIndex = content.IndexOf("<!-- BEGIN CalorC SECTION");
        Assert.True(calorSectionIndex > userContentIndex);
    }

    [Fact]
    public async Task ClaudeInitializer_Initialize_PreservesUserContentBeforeAndAfterSection()
    {
        var initializer = CreateInitializer();
        var claudeMdPath = Path.Combine(_testDirectory, "CLAUDE.md");

        // First init creates the file with markers
        await initializer.InitializeAsync(_testDirectory, force: false);

        // Add user content before and after the Calor section
        var content = await File.ReadAllTextAsync(claudeMdPath);
        var newContent = "# My Custom Header\n\nUser content before Calor.\n\n" + content + "\n## Footer\nUser content after Calor.\n";
        await File.WriteAllTextAsync(claudeMdPath, newContent);

        // Run init again
        var result = await initializer.InitializeAsync(_testDirectory, force: false);

        Assert.True(result.Success);

        var finalContent = await File.ReadAllTextAsync(claudeMdPath);

        // User content should be preserved
        Assert.Contains("# My Custom Header", finalContent);
        Assert.Contains("User content before Calor.", finalContent);
        Assert.Contains("## Footer", finalContent);
        Assert.Contains("User content after Calor.", finalContent);

        // Calor section should still be present and valid
        Assert.Contains("<!-- BEGIN CalorC SECTION - DO NOT EDIT -->", finalContent);
        Assert.Contains("<!-- END CalorC SECTION -->", finalContent);
        Assert.Contains("## Calor-First Project", finalContent);
    }

    [Fact]
    public async Task ClaudeInitializer_Initialize_RunsMultipleTimesIdempotently()
    {
        var initializer = CreateInitializer();
        var claudeMdPath = Path.Combine(_testDirectory, "CLAUDE.md");

        // First init
        await initializer.InitializeAsync(_testDirectory, force: false);
        var contentAfterFirst = await File.ReadAllTextAsync(claudeMdPath);

        // Second init
        await initializer.InitializeAsync(_testDirectory, force: false);
        var contentAfterSecond = await File.ReadAllTextAsync(claudeMdPath);

        // Third init
        await initializer.InitializeAsync(_testDirectory, force: false);
        var contentAfterThird = await File.ReadAllTextAsync(claudeMdPath);

        // Content should remain the same across all runs
        Assert.Equal(contentAfterFirst, contentAfterSecond);
        Assert.Equal(contentAfterSecond, contentAfterThird);
    }

    [Fact]
    public async Task GeminiInitializer_Initialize_ReturnsSuccess()
    {
        var initializer = new GeminiInitializer();

        var result = await initializer.InitializeAsync(_testDirectory, force: false);

        Assert.True(result.Success);
        Assert.Contains(result.Messages, m => m.Contains("Google Gemini"));
        Assert.True(File.Exists(Path.Combine(_testDirectory, "GEMINI.md")));
        Assert.True(File.Exists(Path.Combine(_testDirectory, ".gemini", "settings.json")));
    }

    [Fact]
    public async Task GitHubCopilotInitializer_Initialize_CreatesExpectedFiles()
    {
        var initializer = new GitHubCopilotInitializer();

        var result = await initializer.InitializeAsync(_testDirectory, force: false);

        Assert.True(result.Success);
        Assert.Contains("GitHub Copilot", result.Messages[0]);

        // Verify copilot-instructions.md is created
        Assert.True(File.Exists(Path.Combine(_testDirectory, ".github", "copilot-instructions.md")));

        // Verify MCP server message is present
        Assert.Contains("MCP server", string.Join("\n", result.Messages));
    }

    [Fact]
    public async Task GitHubCopilotInitializer_Initialize_CopilotInstructionsContainsCalorSection()
    {
        var initializer = new GitHubCopilotInitializer();

        await initializer.InitializeAsync(_testDirectory, force: false);

        var instructionsPath = Path.Combine(_testDirectory, ".github", "copilot-instructions.md");
        var content = await File.ReadAllTextAsync(instructionsPath);

        // Verify Calor-first section markers
        Assert.Contains("BEGIN CalorC SECTION", content);
        Assert.Contains("END CalorC SECTION", content);

        // Verify Calor-first rules are in the generated file
        Assert.Contains("Calor-First Project", content);
        Assert.Contains("Rules for AI Agents", content);
        Assert.Contains("Write new code in Calor (`.calr`)", content);
        Assert.Contains("Convert C# to Calor before modifying", content);
        Assert.Contains("calor_convert", content);
    }

    [Fact]
    public async Task GitHubCopilotInitializer_Initialize_WithExistingInstructions_AppendsSection()
    {
        var initializer = new GitHubCopilotInitializer();

        // Create existing copilot-instructions.md with custom content
        var githubDir = Path.Combine(_testDirectory, ".github");
        Directory.CreateDirectory(githubDir);
        var instructionsPath = Path.Combine(githubDir, "copilot-instructions.md");
        var existingContent = "# My Project Instructions\n\nThis is my project.\n";
        await File.WriteAllTextAsync(instructionsPath, existingContent);

        var result = await initializer.InitializeAsync(_testDirectory, force: false);

        Assert.True(result.Success);

        var content = await File.ReadAllTextAsync(instructionsPath);

        // Verify original content is preserved
        Assert.Contains("# My Project Instructions", content);
        Assert.Contains("This is my project.", content);

        // Verify Calor section is appended
        Assert.Contains("BEGIN CalorC SECTION", content);
        Assert.Contains("Calor-First Project", content);
    }

    [Fact]
    public void ClaudeMdTemplate_ContainsAiCodingGuidelines()
    {
        var template = EmbeddedResourceHelper.ReadTemplate("CLAUDE.md.template");

        // Verify the Calor-first mandatory rules section exists
        Assert.Contains("Calor-First Project", template);
        Assert.Contains("MANDATORY Rules for AI Agents", template);
        Assert.Contains("Rule 1: Never create new `.cs` files", template);
        Assert.Contains("Write new code in Calor (`.calr`)", template);
        Assert.Contains("Rule 2: Convert C# to Calor before modifying", template);
        Assert.Contains("Rule 3: Never edit generated files", template);
        Assert.Contains("Rule 4: Compile with `calor_compile`", template);
    }

    [Theory]
    [InlineData("CLAUDE.md.template")]
    [InlineData("AGENTS.md.template")]
    [InlineData("GEMINI.md.template")]
    [InlineData("copilot-instructions.md.template")]
    public void AgentTemplates_PermitCSharpTestFilesUnderTests(string name)
    {
        var template = EmbeddedResourceHelper.ReadTemplate(name);

        Assert.Contains("You may create and edit `.calr` or C# test files under `tests/`.", template);
    }

    [Fact]
    public void Primer_SaysWhereTestsGoAndWhatRunsThem()
    {
        Assert.Contains("Tests are xUnit `.calr` or C# files in `tests/`; `calor check <dir>` runs them.",
            McpMessageHandler.GetPrimerContentPublic());
    }

    [Fact]
    public async Task ClaudeInitializer_Initialize_ClaudeMdContainsAiGuidelines()
    {
        var initializer = CreateInitializer();

        await initializer.InitializeAsync(_testDirectory, force: false);

        var claudeMdPath = Path.Combine(_testDirectory, "CLAUDE.md");
        var content = await File.ReadAllTextAsync(claudeMdPath);

        // Verify Calor-first mandatory rules are in the generated file
        Assert.Contains("Calor-First Project", content);
        Assert.Contains("MANDATORY Rules for AI Agents", content);
        Assert.Contains("Rule 1: Never create new `.cs` files", content);
        Assert.Contains("Rule 2: Convert C# to Calor before modifying", content);
        Assert.Contains("Rule 4: Compile with `calor_compile`", content);
    }
}
