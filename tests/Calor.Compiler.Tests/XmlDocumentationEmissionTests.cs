using Calor.Compiler.Migration;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// #1647: a migrated library that builds with GenerateDocumentationFile and warnings as errors
/// (Serilog) failed with CS1591 on every public member, because generated C# had no XML docs.
/// </summary>
public class XmlDocumentationEmissionTests
{
    private const string Original = """
        namespace Lib
        {
            /// <summary>Base &amp; contract.</summary>
            public abstract class Shape
            {
                /// <summary>Scales the area.</summary>
                /// <param name="factor">The <c>factor</c> to apply.</param>
                /// <returns>The scaled area.</returns>
                /// <exception cref="System.ArgumentException">When factor &lt; 0.</exception>
                public abstract double Scale(double factor);
            }

            /// <summary>A square.</summary>
            public sealed class Square : Shape
            {
                /// <summary>The side name.</summary>
                public const string SideName = "side";

                /// <summary>Raised on change.</summary>
                public event System.EventHandler? Changed;

                /// <inheritdoc/>
                public override double Scale(double factor) => factor;
            }

            /// <summary>Kinds.</summary>
            public enum Kind
            {
                /// <summary>The first kind.</summary>
                First,
            }

            /// <summary>A sink.</summary>
            public interface ISink
            {
                /// <summary>Emits a value.</summary>
                /// <param name="value">The value.</param>
                void Emit(int value);
            }
        }
        """;

    [Fact]
    public void MigratedDocumentation_IsEmittedAsXmlDocs_AndSatisfiesCS1591()
    {
        var conversion = new CSharpToCalorConverter().Convert(Original, "Shape.cs");
        Assert.True(conversion.Success, string.Join("\n", conversion.Issues));
        Assert.Contains("/// @inheritdoc", conversion.CalorSource);

        var compiled = Program.Compile(conversion.CalorSource!, "Shape.calr", new CompilationOptions { EnforceEffects = false });
        Assert.False(compiled.HasErrors, string.Join("\n", compiled.Diagnostics));
        var generated = compiled.GeneratedCode;
        Assert.Contains("/// <summary>Base &amp; contract.</summary>", generated);
        Assert.Contains("Throws System.ArgumentException: When factor &lt; 0.", generated);
        Assert.Contains("/// <param name=\"factor\">", generated);
        Assert.Contains("/// <returns>The scaled area.</returns>", generated);
        Assert.Contains("/// <inheritdoc/>", generated);
        foreach (var summary in new[] { "The side name.", "Raised on change.", "The first kind.", "Emits a value." })
            Assert.Contains($"/// <summary>{summary}</summary>", generated);

        var tree = CSharpSyntaxTree.ParseText(generated,
            new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.Diagnose));
        var documentation = CSharpCompilation.Create("Docs", [tree],
                [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .GetDiagnostics()
            .Where(diagnostic => diagnostic.Id is "CS1591" or "CS1570" or "CS1572" or "CS1573" or "CS1574")
            .ToList();
        Assert.True(documentation.Count == 0, string.Join("\n", documentation));
    }

    [Fact]
    public void ThrowsAndSeeStayText_SoNoCrefCanFailToResolve()
    {
        var xml = Compiler.CodeGen.CSharpEmitter.DocumentationXml(
            "Summary line & more\n@throws Missing.Type — when <bad>\n@see Other.Thing");
        Assert.Equal(
            ["<summary>Summary line &amp; more</summary>",
             "<remarks>Throws Missing.Type: when &lt;bad&gt; See Other.Thing.</remarks>"],
            xml);
    }
}
