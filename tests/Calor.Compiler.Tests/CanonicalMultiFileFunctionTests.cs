using System.Runtime.Loader;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Effects;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Calor.Compiler.Tests;

public sealed class CanonicalMultiFileFunctionTests
{
    [Theory]
    [InlineData("", "GlobalModule")]
    [InlineData(" Acme.Services", "Acme.Services.ServicesModule")]
    [InlineData(" Acme.Services block", "Acme.Services.ServicesModule")]
    public void ActualProjectFunctionsLinkAcrossFilesWithoutFileLabelContainers(
        string namespaceHeader, string owner)
    {
        var callee = $"module OrderService{namespaceHeader}\n  func SaveOrder () → int\n    !\n    return 41";
        var caller = $"module Handler{namespaceHeader}\n  func HandleRequest () → int\n    !\n    return SaveOrder() + 1";
        var generated = CompileProject(false, callee, caller);
        Assert.All(generated, code => Assert.Contains("public static partial class", code));
        var compilation = Group(generated);
        using var assembly = new MemoryStream();
        var emitted = compilation.Emit(assembly);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        assembly.Position = 0;
        var context = new AssemblyLoadContext(Guid.NewGuid().ToString("N"), isCollectible: true);
        try
        {
            var loaded = context.LoadFromStream(assembly);
            Assert.Null(loaded.GetType("OrderService"));
            Assert.Null(loaded.GetType("Handler"));
            var module = Assert.IsAssignableFrom<Type>(loaded.GetType(owner));
            Assert.Equal(42, module.GetMethod("HandleRequest")!.Invoke(null, null));
            Assert.Equal(41, module.GetMethod("SaveOrder")!.Invoke(null, null));
        }
        finally
        {
            context.Unload();
        }
    }

    [Fact]
    public void DuplicateClrFunctionSignaturesRemainErrors()
    {
        CompileProject(true,
            "module First\n  func Value () → int\n    !\n    return 1",
            "module Second\n  func Value () → int\n    !\n    return 2");
    }

    [Fact]
    public void MissingCrossModuleEffectRowsSuggestOnlyTheNativeSyntax()
    {
        // A public function without a row is Calor0124 in 0.30; an internal one may omit its
        // row (Calor0125 forbids only an own row on private bodies), and the cross-module
        // registry still reports it as Calor0417. Its suggestion must teach the native row.
        var result = Program.Compile("module Orders\n  func SaveOrder internal () → int\n    return 41");
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        var registry = CrossModuleEffectRegistry.Build([(result.Ast!, "Orders.calr")]);
        var diagnostic = Assert.Single(registry.BuildDiagnostics,
            diagnostic => diagnostic.Code == DiagnosticCode.UndeclaredPublicFunction);
        Assert.Contains("indented ! row", diagnostic.Message);
        Assert.DoesNotContain('§', diagnostic.Message);
    }

    // #1736: an untyped binding initialized from another module's function used to make the
    // next cross-module call "unresolved" (Calor0411, then Calor0410 on a pure caller).
    private const string Scoring =
        "module Scoring Scoring block\n"
        + "  func ClampScore (int:score, int:max) → int\n    !\n    if (score > max)\n      return max\n    return score\n\n"
        + "  func ClampLowerBound (int:val) → int\n    !\n    if (val < 0)\n      return 0\n    return val\n\n"
        + "  func Report (int:value) → int\n    ! cw\n    System.Console.WriteLine(value)\n    return value";

    [Fact]
    public void UntypedBindingFromCrossModuleCall_ResolvesTheNextCrossModuleCall()
    {
        var bounds = "module Bounds Bounds block\n  func BoundsCheck (int:val, int:cap) → int\n    !\n"
            + "    let lo = ClampLowerBound(val)\n    let hi = ClampScore(lo, cap)\n    return hi";
        Assert.Equal(2, CompileProject(false, Scoring, bounds).Count);
    }

    [Fact]
    public void UntypedBindingFromCrossModuleCall_StillChargesTheCalleeRow()
    {
        var caller = "module Bounds Bounds block\n  func Noisy (int:val) → int\n    !\n"
            + "    let lo = ClampLowerBound(val)\n    return Report(lo)";
        var diagnostics = CompileDiagnostics(Scoring, caller);
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.UnknownExternalCall);
        Assert.Contains(diagnostics, diagnostic => diagnostic.Severity == Calor.Compiler.Diagnostics.DiagnosticSeverity.Error
            && diagnostic.Message.Contains("Noisy", StringComparison.Ordinal)
            && diagnostic.Message.Contains("cw", StringComparison.Ordinal));
    }

    private static DiagnosticBag CompileDiagnostics(params string[] sources)
    {
        var root = Directory.CreateTempSubdirectory("calor-multifile-").FullName;
        try
        {
            var files = sources.Select((source, index) =>
            {
                var path = Path.Combine(root, index + ".calr");
                File.WriteAllText(path, source);
                return new FileInfo(path);
            }).ToList();
            var diagnostics = new DiagnosticBag();
            CompilationDriver.CompileAll(files,
                _ => new CompilationOptions { EnforceEffects = true, UnknownCallPolicy = UnknownCallPolicy.Strict },
                crossModuleEnforcement: true, crossModulePolicy: UnknownCallPolicy.Strict,
                onCompiled: (_, _) => { }, diagnosticSink: diagnostics);
            return diagnostics;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static IReadOnlyList<string> CompileProject(bool expectDuplicate, params string[] sources)
    {
        var root = Path.Combine(Path.GetTempPath(), "calor-multifile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var files = sources.Select((source, index) =>
            {
                var path = Path.Combine(root, index + ".calr");
                File.WriteAllText(path, source);
                return new FileInfo(path);
            }).ToList();
            var diagnostics = new DiagnosticBag();
            var generated = new List<string>();
            CompilationDriver.CompileAll(files,
                _ => new CompilationOptions { EnforceEffects = true, UnknownCallPolicy = UnknownCallPolicy.Strict },
                crossModuleEnforcement: true, crossModulePolicy: UnknownCallPolicy.Strict,
                onCompiled: (_, result) => generated.Add(result.GeneratedCode), diagnosticSink: diagnostics);
            if (expectDuplicate)
                Assert.Contains(diagnostics, diagnostic =>
                    diagnostic.Severity == Calor.Compiler.Diagnostics.DiagnosticSeverity.Error
                    && diagnostic.Message.Contains("CS0111", StringComparison.Ordinal));
            else
                Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics));
            Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.UnknownExternalCall);
            Assert.Equal(expectDuplicate ? 0 : sources.Length, generated.Count);
            return generated;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static CSharpCompilation Group(IReadOnlyList<string> sources) =>
        CSharpCompilation.Create("MultiFileFunctions",
            sources.Select(source => CSharpSyntaxTree.ParseText(source)),
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
}
