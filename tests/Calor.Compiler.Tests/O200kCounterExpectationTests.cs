using System.Text;
using System.Text.Json;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// #1799 and #1746: the offline o200k counter (<c>tools/calor-o200k-count</c>, driven by
/// <c>scripts/count_tokens_o200k.py</c>) must count exactly what <see cref="ProxyTokenizer"/>
/// counts. Both are pinned to <c>tests/TestData/Tokenizers/o200k-expectations.json</c>: this test
/// checks <see cref="ProxyTokenizer"/> against it, and
/// <c>scripts/test_tokenizer_counters.py</c> checks the built tool against the same file.
/// </summary>
public sealed class O200kCounterExpectationTests
{
    [Theory]
    [InlineData("fizzbuzz.calr.txt")]
    [InlineData("FizzBuzz.cs.txt")]
    public void ProxyTokenizer_MatchesPinnedCounterExpectation(string fixture)
    {
        var directory = Path.Combine(CliTestHarness.FindRepoRoot(), "tests", "TestData", "Tokenizers");
        using var expectations = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "o200k-expectations.json")));
        var expected = expectations.RootElement.GetProperty("files").GetProperty(fixture).GetInt32();

        var text = Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(directory, fixture)));

        Assert.Equal(expected, ProxyTokenizer.Count(text));
    }
}
