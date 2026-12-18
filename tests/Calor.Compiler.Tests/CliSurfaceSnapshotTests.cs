using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Invocation;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Calor.Compiler.Tests;

public class CliSurfaceSnapshotTests
{
    [Fact]
    public void RegisteredCommands_MatchCliSurface()
    {
        var culture = CultureInfo.CurrentCulture;
        var uiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            var root = Program.CreateRootCommand().Root;
            var snapshot = new StringBuilder();
            Capture(root, root, [], snapshot);
            var file = Path.Combine(CliTestHarness.FindRepoRoot(), "tests", "TestData", "cli-surface.txt");
            var actual = snapshot.ToString().ReplaceLineEndings("\n");
            Assert.Equal(File.ReadAllText(file).ReplaceLineEndings("\n"), actual);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
        }
    }

    private static void Capture(RootCommand root, Command command, string[] path, StringBuilder snapshot)
    {
        var name = typeof(Program).Assembly.GetName().Name!;
        snapshot.AppendLine($"## {string.Join(' ', path.Prepend(name))}");
        snapshot.AppendLine($"Aliases: {JsonSerializer.Serialize(command.Aliases.Order(StringComparer.Ordinal))}");
        foreach (var argument in command.Arguments)
        {
            var value = argument.HasDefaultValue ? JsonSerializer.Serialize(argument.GetDefaultValue()) : "none";
            snapshot.AppendLine($"Argument {argument.Name} {Arity(argument.Arity)} default={value}");
        }
        foreach (var option in command.Options)
        {
            var aliases = JsonSerializer.Serialize(option.Aliases.Order(StringComparer.Ordinal));
            var value = option.HasDefaultValue ? JsonSerializer.Serialize(option.GetDefaultValue()) : "none";
            snapshot.AppendLine($"Option {option.Name} aliases={aliases} {Arity(option.Arity)} required={option.Required} recursive={option.Recursive} default={value}");
        }

        var help = Program.ParseCommand(root, [.. path, "--help"]);
        Assert.IsType<HelpAction>(help.Action).MaxWidth = int.MaxValue;
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, help.Invoke(new InvocationConfiguration { Output = output, Error = error }));
        Assert.Empty(error.ToString());
        // RootCommand gets its executable name from the entry assembly (testhost here).
        snapshot.Append(output.ToString().ReplaceLineEndings("\n")
            .Replace($"Usage:\n  {root.Name} ", $"Usage:\n  {name} ", StringComparison.Ordinal));

        // Fill single positional slots first. Variadic arguments can consume even an
        // option-looking token; that is not a parse failure and must not run the handler.
        var slots = Enumerable.Repeat("sample", command.Arguments.Count);
        CaptureError(root.Parse([.. path, .. slots, "--unknown-snapshot-option"]), "Unknown option", snapshot);
        var missing = root.Parse(path);
        if (missing.Errors.Count == 0 && command.Options.FirstOrDefault(o => o.Arity.MinimumNumberOfValues > 0) is { } optionWithValue)
        {
            CaptureError(root.Parse([.. path, optionWithValue.Name]), $"Missing value for {optionWithValue.Name}", snapshot);
        }
        else
        {
            CaptureError(missing, "Missing argument", snapshot);
        }

        foreach (var child in command.Subcommands)
            Capture(root, child, [.. path, child.Name], snapshot);
    }

    private static string Arity(ArgumentArity arity) => $"arity={arity.MinimumNumberOfValues}..{arity.MaximumNumberOfValues}";

    private static void CaptureError(ParseResult result, string label, StringBuilder snapshot)
    {
        if (result.Errors.Count == 0)
        {
            snapshot.AppendLine($"{label}: accepted by parser (not invoked)");
            return;
        }

        Assert.IsType<ParseErrorAction>(result.Action);
        using var error = new StringWriter();
        var exit = result.Invoke(new InvocationConfiguration { Output = TextWriter.Null, Error = error });
        snapshot.AppendLine($"{label}: exit={exit} stderr={JsonSerializer.Serialize(error.ToString().ReplaceLineEndings("\n"))}");
    }
}
