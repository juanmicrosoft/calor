using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Calor.Compiler;
using Calor.Compiler.Effects;
using Calor.Compiler.Mcp;
using Xunit;

namespace Calor.Compiler.Tests.Mcp;

/// <summary>
/// Semantic guard for the <c>calor://primer</c> MCP resource (v0.7 plan, item D1/D2):
/// every complete <c>module Name</c> program taught in the primer must actually compile under
/// the same options the <c>calor_compile</c> MCP tool uses by default. This is the test
/// that would have caught the closer-form / §RESULT "lies" no string assertion could.
/// </summary>
public class PrimerCompilesTests
{
    [Fact]
    public async Task Primer_ResourceHelpActionAndStandaloneCliReturnIdenticalText()
    {
        var handler = new McpMessageHandler(verbose: false);
        var resource = await handler.HandleRequestAsync(new JsonRpcRequest
        {
            Id = JsonSerializer.SerializeToElement(1),
            Method = "resources/read",
            Params = JsonSerializer.SerializeToElement(new { uri = "calor://primer" })
        });
        var text = Assert.Single(Assert.IsType<McpResourceReadResult>(resource?.Result).Contents).Text;
        Assert.False(string.IsNullOrWhiteSpace(text));

        var tool = await handler.HandleRequestAsync(new JsonRpcRequest
        {
            Id = JsonSerializer.SerializeToElement(2),
            Method = "tools/call",
            Params = JsonSerializer.SerializeToElement(new { name = "calor_help", arguments = new { action = "primer" } })
        });
        var result = Assert.IsType<McpToolResult>(tool?.Result);
        Assert.False(result.IsError);
        Assert.Equal(text, Assert.Single(result.Content).Text);

        var empty = Directory.CreateTempSubdirectory("calor-primer-");
        try
        {
            var (exit, stdout, stderr) = CliTestHarness.RunCli(empty.FullName, "primer");
            Assert.True(exit == 0, stderr);
            Assert.Equal(text, stdout);
        }
        finally
        {
            empty.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Extracts each complete module from the primer. A module begins at a column-0
    /// <c>module Name</c> line and includes every following blank or indented line; it ends at
    /// the next column-0 non-blank line (a section header or the next module). The
    /// "Common mistakes" snippets are intentionally indented under a column-0 header
    /// (not a module header), so they are never collected.
    /// </summary>
    public static IEnumerable<object[]> PrimerModules()
    {
        var all = McpResourceValidator.GetPrimer().Replace("\r\n", "\n").Split('\n');

        // Scope to the "## Complete programs" section: the compact reference
        // block above it lists syntax stubs that are teaching
        // templates, not compilable modules. Only the complete-programs section is the
        // "every one compiles" contract.
        var progStart = System.Array.FindIndex(all, l => l.StartsWith("## Complete programs", System.StringComparison.Ordinal));
        Assert.True(progStart >= 0, "Primer no longer has a \"## Complete programs\" section.");
        var progEnd = System.Array.FindIndex(all, progStart + 1, l => l.StartsWith("## ", System.StringComparison.Ordinal));
        if (progEnd < 0) progEnd = all.Length;
        var lines = all[progStart..progEnd];

        var i = 0;
        while (i < lines.Length)
        {
            if (!lines[i].StartsWith("module ", System.StringComparison.Ordinal))
            {
                i++;
                continue;
            }

            var start = i;
            i++;
            while (i < lines.Length && (lines[i].Length == 0 || char.IsWhiteSpace(lines[i][0])))
            {
                i++;
            }

            var end = i;
            while (end > start + 1 && lines[end - 1].Trim().Length == 0)
            {
                end--;
            }

            var module = string.Join("\n", lines[start..end]) + "\n";
            var name = lines[start].Trim();
            yield return new object[] { name, module };
        }
    }

    [Theory]
    [MemberData(nameof(PrimerModules))]
    public void PrimerModule_Compiles(string name, string source)
    {
        // Mirror the calor_compile MCP tool's default options (CompileTool.cs):
        // EnforceEffects defaults to true; effectMode "default" => Strict policy, non-strict.
        var options = new CompilationOptions
        {
            ContractMode = ContractMode.Debug,
            UnknownCallPolicy = UnknownCallPolicy.Strict,
            StrictEffects = false,
            VerifyContracts = false,
        };

        var result = Program.Compile(source, "primer-example.calr", options);

        var errors = result.Diagnostics.Where(d => d.IsError).ToList();
        Assert.True(
            errors.Count == 0,
            $"Primer module '{name}' must compile but produced {errors.Count} error(s):\n" +
            string.Join("\n", errors.Select(e => $"  [{e.Code}] L{e.Span.Line}:{e.Span.Column} {e.Message}")) +
            $"\n--- source ---\n{source}");
    }

    [Fact]
    public void Primer_ExposesEveryTaughtModule()
    {
        // Guards against a silently-empty extractor: the primer's "Complete programs"
        // section teaches one compilable module per core construct.
        var names = PrimerModules().Select(o => (string)o[0]).ToList();
        Assert.Equal(9, names.Count);
        foreach (var construct in new[] { "Contracts", "Branching", "Files", "Strings", "Collections", "Effects", "Loops", "Bindings", "Classes" })
        {
            Assert.Contains(names, n => n.Contains(construct, System.StringComparison.Ordinal));
        }
    }
}
