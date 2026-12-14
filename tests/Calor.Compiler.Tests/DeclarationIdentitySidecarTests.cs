using System.Text.Json;
using Calor.Compiler.Binding;
using Calor.Compiler.Ast;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Ids;
using Calor.Compiler.Mcp;
using Calor.Compiler.Mcp.Tools;
using Calor.Compiler.Mcp.Sessions;
using Calor.Compiler.Migration;
using Calor.Compiler.Parsing;
using Calor.Compiler.Refactoring;
using Xunit;

namespace Calor.Compiler.Tests;

public sealed class DeclarationIdentitySidecarTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "calor-identity-" + Guid.NewGuid().ToString("N"));
    private DeclarationIdentityStore Store => new(_root);
    private string PathFor(string file) => Path.Combine(_root, file);
    private string Write(string file, string source)
    {
        var path = PathFor(file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, source);
        return path;
    }

    private const string Original = """
        module Demo
          func Add (int:x) → int
            !
            return x
        """;

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void ActiveSyncIsSkippedOnlyWhenTheSidecarIsAProvenFixedPoint()
    {
        // #1836: a build's identity sync is skipped only when reconciliation is proven to
        // return the sidecar unchanged. Every outcome equals a full sync on the same root.
        var file = Write("A.calr", Original);
        var other = Write("B.calr", Original.Replace("Demo", "Other"));
        Store.Sync([file, other]);
        DeclarationIdentityStore.SyncActiveInputs([file, other], _root);
        Assert.False(DeclarationIdentityStore.LastActiveSyncSkipped(_root));
        var reconciled = File.ReadAllText(Store.SidecarPath);

        // A body-only edit: the stamp proves the fixed point, so the sync is skipped.
        Write("A.calr", Original.Replace("return x", "let int:y = x\n    return y"));
        DeclarationIdentityStore.SyncActiveInputs([file, other], _root);
        Assert.True(DeclarationIdentityStore.LastActiveSyncSkipped(_root));
        Assert.Equal(reconciled, File.ReadAllText(Store.SidecarPath));
        Store.Sync();
        Assert.Equal(reconciled, File.ReadAllText(Store.SidecarPath));

        // A declaration edit is synced in full and matches a full sync.
        Write("A.calr", Original.Replace("func Add", "func Plus"));
        DeclarationIdentityStore.SyncActiveInputs([file, other], _root);
        Assert.False(DeclarationIdentityStore.LastActiveSyncSkipped(_root));
        var renamed = File.ReadAllText(Store.SidecarPath);
        Assert.Contains("Plus", renamed);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(renamed, "\"Add\""));
        Store.Sync();
        Assert.Equal(renamed, File.ReadAllText(Store.SidecarPath));

        // A sidecar changed outside the build is never trusted.
        DeclarationIdentityStore.SyncActiveInputs([file, other], _root);
        File.WriteAllText(Store.SidecarPath, reconciled);
        DeclarationIdentityStore.SyncActiveInputs([file, other], _root);
        Assert.False(DeclarationIdentityStore.LastActiveSyncSkipped(_root));
        var resynced = File.ReadAllText(Store.SidecarPath);
        Assert.Contains("Plus", resynced);
        Store.Sync();
        Assert.Equal(resynced, File.ReadAllText(Store.SidecarPath));
    }

    [Fact]
    public void NarrowActiveInputSyncRetainsAuthoritativeAncestorStore()
    {
        var file = Write("src/A.calr", Original);
        var before = Store.Sync([file]);
        DeclarationIdentityStore.SyncActiveInputs([file]);
        Assert.False(File.Exists(PathFor("src/.calor/ids.json")));
        Assert.Equal(before.Declarations, Store.Sync().Declarations);
        var module = CalorSourceHelper.Parse(File.ReadAllText(file), file).Ast!;
        Assert.Equal(before.Declarations.Single(d => d.Kind == IdKind.Function).Id, module.Functions.Single().Id);
    }

    [SkippableFact]
    public void ActiveInputOwnershipUsesPhysicalProjectBoundaries()
    {
        Skip.If(OperatingSystem.IsWindows(), "Requires Unix symlink creation.");
        var physicalRoot = PathFor("physical/project");
        Directory.CreateDirectory(physicalRoot);
        var store = new DeclarationIdentityStore(physicalRoot);
        store.Sync([Write("physical/project/A.calr", Original)]);
        Directory.CreateSymbolicLink(PathFor("alias"), PathFor("physical"));
        var added = Write("alias/project/B.calr", Original.Replace("Demo", "Added"));
        DeclarationIdentityStore.SyncActiveInputs([added], physicalRoot);
        Assert.Equal(["A.calr", "B.calr"], store.Sync().Files);
    }

    [Fact]
    public void AmbientOwnershipClassificationRecognizesPhysicalTempAndHomeAliases()
    {
        Assert.True(DeclarationIdentityStore.IsAmbientRoot(Path.GetTempPath()));
        Assert.True(DeclarationIdentityStore.IsAmbientRoot(CanonicalPath.Resolve(Path.GetTempPath())));
        Assert.True(DeclarationIdentityStore.IsAmbientRoot(CanonicalPath.Resolve(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))));
        Assert.False(DeclarationIdentityStore.IsAmbientRoot(_root));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void AutomaticCliIdentityNeverReadsOrCreatesAnAmbientStore(bool convert, bool existingStore, bool nested)
    {
        Store.Sync([]);
        var guardian = File.ReadAllText(Store.SidecarPath);
        using var guardianGate = new FileStream(PathFor(".calor/ids.lock"), FileMode.Open,
            FileAccess.ReadWrite, FileShare.None);
        var ambientRoot = PathFor("ambient");
        var ambientStore = new DeclarationIdentityStore(ambientRoot);
        var file = Write(nested ? "ambient/project/active.calr" : "ambient/active.calr", Original);
        var unrelated = Write("ambient/unrelated.calr", Original);
        var journalPath = PathFor("ambient/.calor/ids.transaction.json");
        string? sidecar = null;
        string? journal = null;
        if (existingStore)
        {
            ambientStore.Sync([file, unrelated]);
            sidecar = File.ReadAllText(ambientStore.SidecarPath);
            journal = JsonSerializer.Serialize(new
            {
                BeforeSidecar = sidecar, AfterSidecar = sidecar,
                Changes = new[] { new DeclarationIdentityStore.SourceChange("unrelated.calr", Original, Original + "\n") }
            });
            File.WriteAllText(journalPath, journal);
        }
        using var gate = existingStore
            ? new FileStream(PathFor("ambient/.calor/ids.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)
            : null;
        var environment = new Dictionary<string, string>
        {
            ["TMPDIR"] = ambientRoot,
            ["TMP"] = ambientRoot,
            ["TEMP"] = ambientRoot
        };
        // 0.30: convert refuses to overwrite an existing .calr that has no conversion generation
        // (it may hold hand edits), so the converted output is a new file beside the active one.
        var arguments = convert
            ? new[] { "convert", Write("input.cs", "public static class Converted { public static int Value() => 1; }"),
                "--output", Path.Combine(Path.GetDirectoryName(file)!, "converted.calr") }
            : new[] { "--input", file };
        var result = CliTestHarness.RunCli(ambientRoot, environment, arguments);
        Assert.True(result.ExitCode == 0, result.StdOut + result.StdErr);
        Assert.Equal(guardian, File.ReadAllText(Store.SidecarPath));
        if (existingStore)
        {
            Assert.Equal(sidecar, File.ReadAllText(ambientStore.SidecarPath));
            Assert.Equal(journal, File.ReadAllText(journalPath));
            Assert.Equal(Original, File.ReadAllText(unrelated));
        }
        else
        {
            Assert.False(Directory.Exists(PathFor("ambient/.calor")));
        }
        if (nested)
            Assert.True(File.Exists(PathFor("ambient/project/.calor/ids.json")));
        if (!convert)
            Assert.Equal(Original, File.ReadAllText(file));
    }

    [SkippableFact]
    public void PhysicalBoundaryComparisonDoesNotAllowSymlinkedIdentitySources()
    {
        Skip.If(OperatingSystem.IsWindows(), "Requires Unix symlink creation.");
        var source = Write("active.calr", Original);
        Store.Sync([source]);
        var sidecar = File.ReadAllText(Store.SidecarPath);
        var link = PathFor("linked.calr");
        File.CreateSymbolicLink(link, source);
        Assert.Throws<InvalidDataException>(() => Store.Sync([link]));
        Assert.Throws<InvalidDataException>(() => Store.Apply([new(link, Original, Original + "\n")]));
        Assert.Equal(Original, File.ReadAllText(source));
        Assert.Equal(sidecar, File.ReadAllText(Store.SidecarPath));
        Assert.False(File.Exists(PathFor(".calor/ids.transaction.json")));
    }

    [Fact]
    public void MigrationOutputUsesExistingProjectStoreWithoutShadowingRegisteredSiblings()
    {
        var sibling = Write("src/A.calr", Original);
        var before = Store.Sync([sibling]);
        var output = PathFor("src/B.calr");
        ConversionFileWriter.WriteAtomic(output, Original.Replace("Demo", "Added"));
        Assert.False(File.Exists(PathFor("src/.calor/ids.json")));
        var after = Store.Sync();
        Assert.Contains("src/B.calr", after.Files);
        Assert.Equal(before.Declarations.Single(d => d.Kind == IdKind.Function).Id,
            CalorSourceHelper.Parse(File.ReadAllText(sibling), sibling).Ast!.Functions.Single().Id);
    }

    [Fact]
    public void NewProjectInputsDoNotAdoptUnrelatedAncestorStore()
    {
        Store.Sync([Write("unrelated.calr", Original)]);
        var ancestor = File.ReadAllText(Store.SidecarPath);
        Write("project/project.csproj", "<Project />");
        var active = Write("project/A.calr", Original.Replace("Demo", "NewProject"));
        DeclarationIdentityStore.SyncActiveInputs([active]);
        ConversionFileWriter.WriteAtomic(PathFor("project/B.calr"), Original.Replace("Demo", "Converted"));
        Assert.Equal(ancestor, File.ReadAllText(Store.SidecarPath));
        var project = new DeclarationIdentityStore(PathFor("project"));
        Assert.Equal(["A.calr", "B.calr"], project.Sync().Files);
    }

    [Fact]
    public void NewProjectInputsDoNotRecoverUnrelatedAncestorTransactions()
    {
        var unrelated = Write("unrelated.calr", Original);
        Store.Sync([unrelated]);
        var ancestor = File.ReadAllText(Store.SidecarPath);
        var journal = JsonSerializer.Serialize(new
        {
            BeforeSidecar = ancestor, AfterSidecar = ancestor,
            Changes = new[] { new DeclarationIdentityStore.SourceChange("unrelated.calr", Original, Original + "\n") }
        });
        File.WriteAllText(PathFor(".calor/ids.transaction.json"), journal);
        Write("project/project.csproj", "<Project />");
        var active = Write("project/A.calr", Original.Replace("Demo", "NewProject"));
        DeclarationIdentityStore.SyncActiveInputs([active]);
        ConversionFileWriter.WriteAtomic(PathFor("project/B.calr"), Original.Replace("Demo", "Converted"));
        Assert.Equal(Original, File.ReadAllText(unrelated));
        Assert.Equal(ancestor, File.ReadAllText(Store.SidecarPath));
        Assert.Equal(journal, File.ReadAllText(PathFor(".calor/ids.transaction.json")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompileRecoversItsOwnedStoreIncludingPendingNewRegistration(bool previouslyRegistered)
    {
        var file = Write("active.calr", Original);
        Store.Sync(previouslyRegistered ? [file] : []);
        var sidecar = File.ReadAllText(Store.SidecarPath);
        var updated = Original.Replace("Add", "Sum");
        var next = Store.Preview([new(file, Original, updated)]);
        File.WriteAllText(file, updated);
        File.WriteAllText(PathFor(".calor/ids.transaction.json"), JsonSerializer.Serialize(new
        {
            BeforeSidecar = sidecar, AfterSidecar = JsonSerializer.Serialize(next),
            Changes = new[] { new DeclarationIdentityStore.SourceChange("active.calr", Original, updated) }
        }));
        var result = Program.Compile(File.ReadAllText(file), file);
        Assert.False(result.HasErrors, string.Join("; ", result.Diagnostics));
        Assert.Equal(updated, File.ReadAllText(file));
        Assert.Equal(next.Declarations.Single(d => d.Kind == IdKind.Function).Id, result.Ast!.Functions.Single().Id);
        Assert.Equal(next.Declarations, Store.Sync().Declarations);
        Assert.False(File.Exists(PathFor(".calor/ids.transaction.json")));
    }

    [Fact]
    public void CompileDoesNotRecoverUnrelatedAncestorTransactions()
    {
        var unrelated = Write("unrelated.calr", Original);
        Store.Sync([unrelated]);
        var ancestor = File.ReadAllText(Store.SidecarPath);
        var journal = JsonSerializer.Serialize(new
        {
            BeforeSidecar = ancestor, AfterSidecar = ancestor,
            Changes = new[] { new DeclarationIdentityStore.SourceChange("unrelated.calr", Original, Original + "\n") }
        });
        File.WriteAllText(PathFor(".calor/ids.transaction.json"), journal);
        Write("project/project.csproj", "<Project />");
        var active = Write("project/A.calr", Original.Replace("Demo", "NewProject"));
        var result = Program.Compile(File.ReadAllText(active), active);
        Assert.False(result.HasErrors, string.Join("; ", result.Diagnostics));
        Assert.Equal(Original, File.ReadAllText(unrelated));
        Assert.Equal(ancestor, File.ReadAllText(Store.SidecarPath));
        Assert.Equal(journal, File.ReadAllText(PathFor(".calor/ids.transaction.json")));
        Assert.False(File.Exists(PathFor("project/.calor/ids.json")));
    }

    [Fact]
    public void TextClassRenamePreservesSelfTypedMemberIdentity()
    {
        var source = "module Demo\n  class A\n    func Echo (A:value) → A\n      !\n      return value\n";
        var file = Write("active.calr", source);
        var before = Store.Sync([file]);
        var after = source.Replace("class A", "class B").Replace("(A:value)", "(B:value)").Replace("→ A", "→ B");
        var result = Store.Apply([new(file, source, after)]);
        Assert.Equal(before.Declarations.Single(d => d.Name == "Echo").Id,
            result.Declarations.Single(d => d.Name == "Echo").Id);
        Assert.Equal(before.Declarations.Single(d => d.Name == "A").Id,
            result.Declarations.Single(d => d.Name == "B").Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task McpFileLabelRenamePreservesNamespaceAndEveryPersistedIdentity(bool importedNamespace)
    {
        var source = importedNamespace
            ? "module Shared Shared\n  class LeftType\n    field int:Value\n"
            : "module Shared\n  class Worker partial\n    field int:Left\n";
        var other = importedNamespace
            ? "module Other\n  using Shared\n  class RightType\n    field LeftType:Value\n"
            : "module Shared\n  class Worker partial\n    field int:Right\n";
        var file = Write("target.calr", source);
        var otherFile = Write("other.calr", other);
        var before = Store.Sync([file, otherFile]);
        var labelId = before.Declarations.Single(declaration =>
            declaration.File == "target.calr" && declaration.Kind == IdKind.Module).Id;
        var sidecar = File.ReadAllText(Store.SidecarPath);
        var compiledBefore = Program.Compile(source, file);
        Assert.False(compiledBefore.HasErrors, string.Join("; ", compiledBefore.Diagnostics));
        var tool = new FileWriteTool(new ProjectSessionManager(), _root);
        foreach (var preview in new[] { true, false })
        {
            var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new
            {
                action = "rename", projectDirectory = _root, filePath = file,
                line = 1, column = 8, newName = "Renamed", preview
            }));
            Assert.False(result.IsError, result.Content.Single().Text);
            using var response = JsonDocument.Parse(result.Content.Single().Text!);
            Assert.True(response.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal(!preview, response.RootElement.GetProperty("applied").GetBoolean());
            Assert.Equal([CanonicalPath.Resolve(file)], response.RootElement.GetProperty("changedFiles")
                .EnumerateArray().Select(value => value.GetString()));
            Assert.Equal(other, File.ReadAllText(otherFile));
            if (preview)
            {
                Assert.Equal(source, File.ReadAllText(file));
                Assert.Equal(sidecar, File.ReadAllText(Store.SidecarPath));
            }
        }
        var renamed = source.Replace("module Shared", "module Renamed", StringComparison.Ordinal);
        Assert.Equal(renamed, File.ReadAllText(file));
        Assert.False(File.Exists(PathFor(".calor/ids.transaction.json")));
        var after = Store.Sync();
        Assert.Equal(before.Files, after.Files);
        Assert.Equal(before.Declarations.Select(declaration => declaration.Id).Order(),
            after.Declarations.Select(declaration => declaration.Id).Order());
        foreach (var original in before.Declarations)
        {
            var current = after.Declarations.Single(declaration => declaration.Id == original.Id);
            Assert.Equal(original with { Name = original.Id == labelId ? "Renamed" : original.Name }, current);
        }
        Assert.Equal(labelId, CalorSourceHelper.Parse(renamed, file).Ast!.Id);
        var compiledAfter = Program.Compile(renamed, file);
        Assert.False(compiledAfter.HasErrors, string.Join("; ", compiledAfter.Diagnostics));
        Assert.True(Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(compiledBefore.GeneratedCode).GetRoot()
            .IsEquivalentTo(Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(compiledAfter.GeneratedCode).GetRoot()));
    }

    [Fact]
    public async Task McpClassRenameKeepsClassAndOverloadIdentityAndEditsUses()
    {
        var source = "module Demo\n  class A\n    func Echo (A:value) → A\n      !\n      return value\n"
            + "    func Echo (int:value) → int\n      !\n      return value\n";
        const string use = "module Use\n  func Take (A:value) → int\n    !\n    return 1\n"
            + "  func Make () → int\n    !\n    return Take(new A())\n";
        var file = Write("active.calr", source);
        var useFile = Write("use.calr", use);
        var before = Store.Sync([file, useFile]);
        var classId = before.Declarations.Single(d => d.Name == "A").Id;
        var echoes = before.Declarations.Where(d => d.Name == "Echo").ToArray();
        Assert.Equal(2, echoes.Length);

        var result = await new FileWriteTool(new ProjectSessionManager(), _root).ExecuteAsync(
            JsonSerializer.SerializeToElement(new
            {
                action = "rename", projectDirectory = _root, filePath = file,
                line = 2, column = 9, newName = "B"
            }));

        Assert.False(result.IsError, result.Content.Single().Text);
        var renamed = File.ReadAllText(file);
        var renamedUse = File.ReadAllText(useFile);
        Assert.Contains("class B", renamed);
        Assert.Contains("func Echo (B:value) → B", renamed);
        Assert.Contains("func Take (B:value)", renamedUse);
        Assert.Contains("new B()", renamedUse);
        Assert.False(File.Exists(PathFor(".calor/ids.transaction.json")));
        var after = Store.Sync();
        Assert.Equal(classId, after.Declarations.Single(d => d.Name == "B").Id);
        var renamedEchoes = after.Declarations.Where(d => d.Name == "Echo").ToArray();
        Assert.Equal(echoes.Select(d => d.Id).Order(), renamedEchoes.Select(d => d.Id).Order());
        // The int overload keeps its signature; the self-typed one changed with the class.
        var unchanged = Assert.Single(echoes, d => renamedEchoes.Any(r => r.Signature == d.Signature));
        Assert.Equal(unchanged.Id, renamedEchoes.Single(d => d.Signature == unchanged.Signature).Id);
        AssertProjectCompiles(renamed, renamedUse);
    }

    [Fact]
    public async Task McpClassRenameRefusesWithSentenceWhenATypeUseIsNotIndexed()
    {
        // A generic constraint names the type without a recorded identifier span.
        const string source = "module Demo\n  class A\n  class Box<T>\n    where T : A\n";
        var file = Write("active.calr", source);
        Store.Sync([file]);
        var sidecar = File.ReadAllText(Store.SidecarPath);
        var result = await new FileWriteTool(new ProjectSessionManager(), _root).ExecuteAsync(
            JsonSerializer.SerializeToElement(new
            {
                action = "rename", projectDirectory = _root, filePath = file,
                line = 2, column = 9, newName = "B"
            }));
        Assert.True(result.IsError);
        Assert.Contains("TypeReferencesNotIndexed", result.Content.Single().Text);
        Assert.Contains("write them with calor_file_write, or use editor rename", result.Content.Single().Text);
        Assert.Equal(source, File.ReadAllText(file));
        Assert.Equal(sidecar, File.ReadAllText(Store.SidecarPath));
    }

    [Fact]
    public void CalorRenameCommandKeepsFunctionIdentityAcrossFilesInRegisteredProject()
    {
        const string library = "module Library\n  func Compute () → int\n    !\n    return 42\n";
        const string caller = "module Caller\n  func Use () → int\n    !\n    return Compute()\n";
        var file = Write("library.calr", library);
        var callerFile = Write("caller.calr", caller);
        var before = Store.Sync([file, callerFile]);
        var computeId = before.Declarations.Single(d => d.Name == "Compute").Id;

        var (exitCode, stdout, stderr) = CliTestHarness.RunCli(_root,
            "rename", _root, "--file", file, "--line", "2", "--column", "8", "--to", "Calculate");

        Assert.True(exitCode == 0, stdout + stderr);
        Assert.Contains("func Calculate ()", File.ReadAllText(file));
        Assert.Contains("return Calculate()", File.ReadAllText(callerFile));
        Assert.Equal(computeId, Store.Sync().Declarations.Single(d => d.Name == "Calculate").Id);
        Assert.False(File.Exists(PathFor(".calor/ids.transaction.json")));
    }

    [Theory]
    [InlineData("class", 2, 9, "Calculator", "class Calculator", "new Calculator()")]
    [InlineData("label", 1, 8, "Arithmetic", "module Arithmetic", "new Adder()")]
    public void CalorRenameCommandKeepsTypeAndFileLabelIdentityInRegisteredProject(
        string target, int line, int column, string newName, string renamedText, string callerText)
    {
        const string library = "module Library\n  class Adder\n    func Add (int:x) → int\n      !\n      return x\n";
        const string caller = "module Caller\n  func Use () → int\n    !\n    return new Adder().Add(1)\n";
        var file = Write("library.calr", library);
        var callerFile = Write("caller.calr", caller);
        var before = Store.Sync([file, callerFile]);
        var oldName = target == "class" ? "Adder" : "Library";

        var (exitCode, stdout, stderr) = CliTestHarness.RunCli(_root,
            "rename", _root, "--file", file, "--line", line.ToString(), "--column", column.ToString(), "--to", newName);

        Assert.True(exitCode == 0, stdout + stderr);
        Assert.Contains(renamedText, File.ReadAllText(file));
        Assert.Contains(callerText, File.ReadAllText(callerFile));
        var after = Store.Sync();
        Assert.Equal(before.Declarations.Single(d => d.File == "library.calr" && d.Name == oldName).Id,
            after.Declarations.Single(d => d.File == "library.calr" && d.Name == newName).Id);
        Assert.Equal(before.Declarations.Single(d => d.Name == "Add").Id, after.Declarations.Single(d => d.Name == "Add").Id);
        Assert.False(File.Exists(PathFor(".calor/ids.transaction.json")));
    }

    [Fact]
    public void TextFileLabelRenameKeepsTheIdAfterSync()
    {
        var file = Write("active.calr", Original);
        var before = Store.Sync([file]).Declarations;
        File.WriteAllText(file, Original.Replace("module Demo", "module Renamed"));
        var after = Store.Sync().Declarations;
        Assert.Equal(before.Single(d => d.Name == "Demo").Id, after.Single(d => d.Name == "Renamed").Id);
        Assert.Equal(before.Single(d => d.Name == "Add").Id, after.Single(d => d.Name == "Add").Id);
    }

    [Fact]
    public void TextRenameOfSplitTypePartsRefusesAsAmbiguous()
    {
        const string first = "module First\n  class Worker partial\n    field int:Left\n";
        const string second = "module Second\n  class Worker partial\n    field int:Right\n";
        var firstFile = Write("first.calr", first);
        var secondFile = Write("second.calr", second);
        Store.Sync([firstFile, secondFile]);
        var sidecar = File.ReadAllText(Store.SidecarPath);
        File.WriteAllText(firstFile, first.Replace("Worker", "Employee"));
        File.WriteAllText(secondFile, second.Replace("Worker", "Employee"));

        var error = Assert.ThrowsAny<InvalidOperationException>(() => Store.Sync());

        Assert.Contains("Ambiguous declaration identity", error.Message);
        Assert.Contains("use an explicit tooling relocation", error.Message);
        Assert.Equal(sidecar, File.ReadAllText(Store.SidecarPath));
    }

    [Fact]
    public void TextMoveBetweenClassesInOneFileKeepsTheIdAfterSync()
    {
        const string source = "module Demo\n  class A\n    func Helper () → int\n      !\n      return 1\n  class B\n    field int:Count\n";
        const string moved = "module Demo\n  class A\n    field int:Unused\n  class B\n    field int:Count\n    func Helper () → int\n      !\n      return 1\n";
        var file = Write("active.calr", source);
        var helperId = Store.Sync([file]).Declarations.Single(d => d.Name == "Helper").Id;

        File.WriteAllText(file, moved);
        var after = Store.Sync().Declarations.Single(d => d.Name == "Helper");

        Assert.Equal(helperId, after.Id);
        Assert.Equal(".B`0", after.Container);
    }

    [Fact]
    public void TextMoveToClassInAnotherFileMintsANewIdWithoutAMessage()
    {
        const string source = "module Demo\n  class A\n    func Helper () → int\n      !\n      return 1\n    field int:Unused\n";
        const string destination = "module Other\n  class B\n    field int:Count\n";
        var file = Write("active.calr", source);
        var destinationFile = Write("other.calr", destination);
        var helperId = Store.Sync([file, destinationFile]).Declarations.Single(d => d.Name == "Helper").Id;

        File.WriteAllText(file, "module Demo\n  class A\n    field int:Unused\n");
        File.WriteAllText(destinationFile, destination + "    func Helper () → int\n      !\n      return 1\n");
        var after = Store.Sync();

        var helper = after.Declarations.Single(d => d.Name == "Helper");
        Assert.Equal("other.calr", helper.File);
        Assert.NotEqual(helperId, helper.Id);
        Assert.DoesNotContain(after.Declarations, d => d.Id == helperId);
    }

    private static void AssertProjectCompiles(params string[] sources)
    {
        var modules = sources.Select(source => CalorSourceHelper.Parse(source, "test.calr").Ast!).ToList();
        var map = Calor.Compiler.CompilationDriver.BuildCrossModuleFunctionMap(modules);
        var validation = Calor.Compiler.CodeGen.GeneratedCSharpCompiler.Validate(
            modules.Select((module, index) => new Calor.Compiler.CodeGen.GeneratedCSharpSource(
                new Calor.Compiler.CodeGen.CSharpEmitter { CrossModuleFunctionModules = map }.Emit(module),
                $"module-{index}.g.cs")),
            new Calor.Compiler.CodeGen.GeneratedCSharpCompilationContext { IncludeImplicitSystemUsing = true });
        Assert.True(validation.CompilationSuccess, string.Join("\n", validation.FormattedCompilationErrors));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClassRenamePreservesSelfTypedOverloadsWithOrWithoutExplicitRelocation(bool explicitRelocation)
    {
        const string source = """
            module Demo
              class A
                func Echo (A:value) → A
                  !
                  return value
                func Echo (int:value) → int
                  !
                  return value
            """;
        var file = Write("active.calr", source);
        var before = Store.Sync([file]);
        var renamed = source.Replace("class A", "class B").Replace("(A:value)", "(B:value)").Replace("→ A", "→ B");
        var relocation = new DeclarationRelocation(before.Declarations.Single(d => d.Name == "A").Id,
            DeclarationIdentityStore.Describe("active.calr", renamed).Single(d => d.Name == "B").Key);
        Store.Apply([new(file, source, renamed)], explicitRelocation ? [relocation] : []);
        var after = Store.Sync();
        foreach (var method in before.Declarations.Where(d => d.Kind == IdKind.Method))
            Assert.Equal(method.Id, after.Declarations.Single(d => d.Kind == IdKind.Method
                && d.Signature == method.Signature.Replace("\"A\"", "\"B\"")).Id);
    }

    [Fact]
    public void AmbiguousSelfTypedOverloadEditsAfterClassRenameWriteNothing()
    {
        const string source = """
            module Demo
              class A
                func Echo (A:value) → A
                  !
                  return value
                func Echo (A:value, int:count) → A
                  !
                  return value
            """;
        var file = Write("active.calr", source);
        Store.Sync([file]);
        var sidecar = File.ReadAllText(Store.SidecarPath);
        var renamed = source.Replace("class A", "class B").Replace("(A:value", "(B:value").Replace("→ A", "→ B");
        Assert.Contains("Ambiguous", Assert.Throws<InvalidOperationException>(() =>
            Store.Apply([new(file, source, renamed)])).Message);
        Assert.Equal(source, File.ReadAllText(file));
        Assert.Equal(sidecar, File.ReadAllText(Store.SidecarPath));
        Assert.False(File.Exists(PathFor(".calor/ids.transaction.json")));
    }

    [Theory]
    [InlineData("property")]
    [InlineData("indexer")]
    [InlineData("init")]
    [InlineData("event")]
    public void AccessorLocalProofsHaveDistinctStableScopes(string memberKind)
    {
        var member = memberKind switch
        {
            "property" => "property int:P",
            "init" => "property int:P",
            "indexer" => "this[int:index] → int",
            _ => "event EventHandler:Changed"
        };
        var firstAccessor = memberKind == "event" ? "add" : "get";
        var secondAccessor = memberKind == "event" ? "remove" : memberKind == "init" ? "init" : "set";
        var source = "module Demo\n  class A\n    " + member + "\n"
            + "      " + firstAccessor + "\n        proof{\"Helper\"} 1 > 0\n        return 1\n"
            + "      " + secondAccessor + "\n        proof{\"Helper\"} 1 > 0\n        return 2\n";
        var file = Write("active.calr", source);
        var before = Store.Sync([file]).Declarations.Where(d => d.Name == "Helper").ToArray();
        Assert.Equal(2, before.Length);
        Assert.NotEqual(before[0].Container, before[1].Container);
        Assert.NotEqual(before[0].Id, before[1].Id);
        File.WriteAllText(file, source.Replace("return 1", "return 3").Replace("return 2", "return 4"));
        Assert.Equal(before, Store.Sync().Declarations.Where(d => d.Name == "Helper"));
        var renamed = File.ReadAllText(file).Replace("class A", "class B");
        Store.Apply([new(file, File.ReadAllText(file), renamed)]);
        Assert.Equal(before.Select(d => d.Id).Order(), Store.Sync().Declarations.Where(d => d.Name == "Helper").Select(d => d.Id).Order());
    }

    [Fact]
    public void SyncRegistersExplicitInputsWithoutChangingAnySourceBytes()
    {
        var file = Write("active.calr", Original);
        var historical = Write("historical.calr", "frozen syntax, not parseable");
        var bytes = File.ReadAllBytes(file);
        var first = Store.Sync([file]);
        var sidecarBytes = File.ReadAllBytes(Store.SidecarPath);
        var second = Store.Sync();
        Assert.Equal(bytes, File.ReadAllBytes(file));
        Assert.Equal("frozen syntax, not parseable", File.ReadAllText(historical));
        Assert.Equal(["active.calr"], first.Files);
        Assert.Equal(2, first.Declarations.Count);
        Assert.All(first.Declarations, d => Assert.True(IdValidator.IsCompactId(d.Id)));
        Assert.Equal(first.Declarations, second.Declarations);
        Assert.Equal(sidecarBytes, File.ReadAllBytes(Store.SidecarPath));
    }

    [Fact]
    public void TextRenameAndFileMovePreserveIdentityAfterSync()
    {
        var file = Write("before.calr", Original);
        var first = Store.Sync([file]);
        var renamed = Original.Replace("Add", "Sum");
        var destination = Write("after.calr", renamed);
        File.Delete(file);
        var second = Store.Sync([destination]);
        Assert.Equal(first.Declarations.Single(d => d.Kind == IdKind.Function).Id,
            second.Declarations.Single(d => d.Kind == IdKind.Function).Id);
        Assert.Equal("Sum", second.Declarations.Single(d => d.Kind == IdKind.Function).Name);
        Assert.Equal(["after.calr"], second.Files);
    }

    [Fact]
    public void NativeRecordRenameAndMoveRetainRecordPropertyAndConstructorIdentity()
    {
        const string source = """
            module Records
              record P (int:X, int:Y)
                func Sum () → int
                  !
                  return X + Y
            """;
        var file = Write("before.calr", source);
        var before = Store.Sync([file]);
        var recordId = before.Declarations.Single(declaration => declaration.Kind == IdKind.Record).Id;
        var propertyIds = before.Declarations.Where(declaration => declaration.Kind == IdKind.Property)
            .Select(declaration => declaration.Id).Order().ToArray();
        Assert.Equal(2, propertyIds.Length);
        var ctorId = before.Declarations.Single(declaration => declaration.Kind == IdKind.Constructor).Id;
        var destination = Write("after.calr", source.Replace("record P", "record Q"));
        File.Delete(file);
        var after = Store.Sync([destination]);
        Assert.Equal(recordId, after.Declarations.Single(declaration => declaration.Kind == IdKind.Record).Id);
        Assert.Equal(propertyIds, after.Declarations.Where(declaration => declaration.Kind == IdKind.Property)
            .Select(declaration => declaration.Id).Order().ToArray());
        Assert.Equal(ctorId, after.Declarations.Single(declaration => declaration.Kind == IdKind.Constructor).Id);
        var ast = CalorSourceHelper.Parse(File.ReadAllText(destination), destination).Ast!;
        Assert.Equal(recordId, Assert.Single(ast.Classes).Id);
        Assert.True(ast.Classes[0].IsRecord);
    }

    [Fact]
    public void AmbiguousTextRenamesWriteNothing()
    {
        var before = Original + "\n  func Other (int:x) → int\n    !\n    return x";
        var file = Write("active.calr", before);
        Store.Sync([file]);
        var bytes = File.ReadAllBytes(Store.SidecarPath);
        File.WriteAllText(file, before.Replace("Add", "Sum").Replace("Other", "Again"));
        Assert.Contains("Ambiguous", Assert.Throws<InvalidOperationException>(() => Store.Sync()).Message);
        Assert.Equal(bytes, File.ReadAllBytes(Store.SidecarPath));
        Assert.False(File.Exists(PathFor(".calor/ids.transaction.json")));
    }

    [Fact]
    public void ExplicitRelocationsDisambiguateTwoRenamesAtomically()
    {
        var before = Original + "\n  func Other (int:x) → int\n    !\n    return x";
        var file = Write("active.calr", before);
        var state = Store.Sync([file]);
        var after = before.Replace("Add", "Sum").Replace("Other", "Again");
        var destinations = DeclarationIdentityStore.Describe("active.calr", after);
        var relocations = new[]
        {
            new DeclarationRelocation(state.Declarations.Single(d => d.Name == "Add").Id, destinations.Single(d => d.Name == "Sum").Key),
            new DeclarationRelocation(state.Declarations.Single(d => d.Name == "Other").Id, destinations.Single(d => d.Name == "Again").Key)
        };
        var result = Store.Apply([new(file, before, after)], relocations);
        Assert.Equal(after, File.ReadAllText(file));
        Assert.Equal(relocations[0].Id, result.Declarations.Single(d => d.Name == "Sum").Id);
        Assert.Equal(relocations[1].Id, result.Declarations.Single(d => d.Name == "Again").Id);
        Assert.False(File.Exists(PathFor(".calor/ids.transaction.json")));
    }

    [Fact]
    public void StalePreparedSidecarCannotOverwriteConcurrentIdentityChanges()
    {
        var file = Write("active.calr", Original);
        Store.Sync([file]);
        var expected = File.ReadAllText(Store.SidecarPath);
        var added = Write("added.calr", Original.Replace("Demo", "Added"));
        Store.Sync([added]);
        var current = File.ReadAllText(Store.SidecarPath);
        Assert.Contains("Sidecar changed concurrently", Assert.Throws<IOException>(() =>
            Store.Apply([new(file, Original, Original.Replace("Add", "Sum"))], expectedSidecar: expected)).Message);
        Assert.Equal(Original, File.ReadAllText(file));
        Assert.Equal(current, File.ReadAllText(Store.SidecarPath));
    }

    [Fact]
    public void RemovedSourceIdentityFieldCannotLeaveAnInvalidJournal()
    {
        var source = Original.Replace("func Add", "func " + CompactIdGenerator.Generate(IdKind.Module) + ":Add");
        var file = Write("active.calr", source);
        Assert.Throws<DeclarationIdentityParseException>(() => Store.Sync([file]));
        Assert.False(File.Exists(Store.SidecarPath));
        Assert.False(File.Exists(PathFor(".calor/ids.transaction.json")));
        Assert.Equal(source, File.ReadAllText(file));
    }

    [Fact]
    public void AtomicSourceWriteEnrollsAnExistingNewActiveFile()
    {
        Store.Sync([Write("original.calr", Original)]);
        var source = Original.Replace("Demo", "Added");
        var file = Write("added.calr", source);
        var updated = source.Replace("Add", "Sum");
        var state = Store.Apply([new(file, source, updated)]);
        Assert.Contains("added.calr", state.Files);
        Assert.Equal(updated, File.ReadAllText(file));
        Assert.Contains(state.Declarations, declaration => declaration.File == "added.calr" && declaration.Name == "Sum");
    }

    [Fact]
    public void SameFilePartialTypeFragmentsShareIdentityWithoutSelectingALegacyFragmentId()
    {
        const string source = """
            module Demo
              class Parts partial
                func First () → int
                  !
                  return 1
              class Parts partial
                func Second () → int
                  !
                  return 2
            """;
        var file = Write("active.calr", source);
        var before = Store.Sync([file]);
        var expected = Assert.Single(before.Declarations.Where(d => d.Kind == IdKind.Class)).Id;
        var ast = CalorSourceHelper.Parse(source, file).Ast!;
        Assert.All(ast.Classes, node => Assert.Equal(expected, node.Id));
        Assert.Single(new IdScanner().Scan(ast, file).Where(d => d.Kind == IdKind.Class));
        File.WriteAllText(file, source.Replace("Parts", "Renamed"));
        var after = Store.Sync();
        Assert.Equal(before.Declarations.Select(d => d.Id).Order(), after.Declarations.Select(d => d.Id).Order());
        Assert.Equal(expected, after.Declarations.Single(d => d.Kind == IdKind.Class).Id);
    }

    [Fact]
    public void IndexEnrollsItsActiveInputsAndProjectsNonBinderDeclarations()
    {
        const string source = """
            module Demo
              class Container
                field int:count public
                event EventHandler:Changed
              func Main () → int
                !
                proof{"positive"} 1 > 0
                return 1
            """;
        var file = Write("active.calr", source);
        Write("historical.calr", "frozen invalid syntax");
        var options = new Calor.Compiler.Indexing.ProjectIndexBuilder.Options(_root, "identity", [file]);
        var index = Calor.Compiler.Indexing.ProjectIndexBuilder.Build(options);
        var state = Store.Preview([]);
        Assert.Equal(["active.calr"], state.Files);
        foreach (var declaration in state.Declarations)
            Assert.Contains(index.Declarations, entry => entry.SymbolId == SymbolId.Create("declaration", declaration.Id).Value);
        var field = state.Declarations.Single(d => d.Kind == IdKind.Field);
        var parsed = CalorSourceHelper.Parse(source, file);
        var bound = new Binder(new DiagnosticBag(), file).Bind(parsed.Ast!);
        Assert.Contains(bound.SymbolsById.Keys, id => id == SymbolId.Create("declaration", field.Id));
    }

    [Theory]
    [InlineData("write", "changes")]
    [InlineData("rename", "content")]
    [InlineData("rename", "destinationFile")]
    [InlineData("move", "newName")]
    public async Task McpActionsRejectIncompatibleParametersWithoutWriting(string action, string parameter)
    {
        var tool = new FileWriteTool(new ProjectSessionManager(), _root);
        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(
            new Dictionary<string, object> { ["action"] = action, [parameter] = "invalid" }));
        Assert.True(result.IsError);
        Assert.Contains("does not apply", result.Content.Single().Text);
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public async Task McpSchemaExtendsFileWriteWithoutAddingATopLevelTool()
    {
        var response = await new McpMessageHandler().HandleRequestAsync(new JsonRpcRequest
        {
            Id = JsonSerializer.SerializeToElement(1),
            Method = "tools/list"
        });
        Assert.NotNull(response);
        Assert.Null(response.Error);
        var result = JsonSerializer.SerializeToElement(response.Result, McpJsonOptions.Default);
        var tools = result.GetProperty("tools").EnumerateArray().ToArray();
        Assert.Equal(19, tools.Length);
        Assert.DoesNotContain(tools, tool => tool.GetProperty("name").GetString() == "calor_refactor");
        var schema = Assert.Single(tools, tool => tool.GetProperty("name").GetString() == "calor_file_write")
            .GetProperty("inputSchema");
        var properties = schema.GetProperty("properties");
        foreach (var legacy in new[] { "path", "content", "sessionId", "checks", "heal" })
            Assert.True(properties.TryGetProperty(legacy, out _));
        Assert.Equal(new[] { "write", "rename", "move" },
            properties.GetProperty("action").GetProperty("enum").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal("write", properties.GetProperty("action").GetProperty("default").GetString());
        Assert.Equal(3, schema.GetProperty("allOf").GetArrayLength());
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
    }

    [Fact]
    public void OverloadsUseTypesAndRefModifiersRatherThanParameterNames()
    {
        var before = Original + "\n  func Add (string:value) → string\n    !\n    return value";
        var file = Write("active.calr", before);
        var initial = Store.Sync([file]);
        File.WriteAllText(file, before.Replace("Add", "Sum").Replace("int:x", "int:input").Replace("return x", "return input"));
        var result = Store.Sync();
        Assert.Equal(initial.Declarations.Where(d => d.Kind == IdKind.Function).Select(d => d.Id).Order(),
            result.Declarations.Where(d => d.Kind == IdKind.Function).Select(d => d.Id).Order());
        var refVersion = DeclarationIdentityStore.Describe("ref.calr", Original.Replace("int:x", "ref int:x"));
        Assert.NotEqual(initial.Declarations.Single(d => d.Name == "Add" && d.Signature.Contains("i32")).Signature,
            refVersion.Single(d => d.Name == "Add").Signature);
    }

    [Fact]
    public void MoveBetweenClassesAndFilesKeepsBoundSymbolIdentity()
    {
        const string before = """
            module Demo
              class A
                func Work (int:x) → int
                  !
                  return x
              class B
            """;
        const string after = """
            module Demo
              class A
              class B
                func Work (int:x) → int
                  !
                  return x
            """;
        var file = Write("before.calr", before);
        var initial = Store.Sync([file]);
        var oldModule = CalorSourceHelper.Parse(before, file).Ast!;
        var oldBound = new Binder(new DiagnosticBag(), file).Bind(oldModule);
        var oldSymbol = oldBound.SymbolsById.Values.Single(s => s.Name.EndsWith(".Work", StringComparison.Ordinal)).Id;
        var method = initial.Declarations.Single(d => d.Name == "Work");
        var destination = PathFor("after.calr");
        var key = DeclarationIdentityStore.Describe("after.calr", after).Single(d => d.Name == "Work").Key;
        var result = Store.Apply([new(file, before, null), new(destination, null, after)], [new(method.Id, key)]);
        var newModule = CalorSourceHelper.Parse(after, destination).Ast!;
        var newBound = new Binder(new DiagnosticBag(), destination).Bind(newModule);
        Assert.Equal(method.Id, result.Declarations.Single(d => d.Name == "Work").Id);
        Assert.Equal(oldSymbol, newBound.SymbolsById.Values.Single(s => s.Name.EndsWith(".Work", StringComparison.Ordinal)).Id);
    }

    [Fact]
    public void NavigationAndDiagnosticResolverUseSidecarIdentityForUnsavedRename()
    {
        var file = Write("active.calr", Original);
        var state = Store.Sync([file]);
        var expected = state.Declarations.Single(d => d.Kind == IdKind.Function).Id;
        var renamed = Original.Replace("Add", "Sum");
        var parsed = CalorSourceHelper.Parse(renamed, file);
        Assert.True(parsed.IsSuccess);
        Assert.Equal(expected, parsed.Ast!.Functions.Single().Id);
        var resolver = new DeclarationIdResolver();
        resolver.AddFile(file, renamed, parsed.Ast);
        Assert.Equal(expected, resolver.Resolve(file, 0, 0, 3, 5));
        Assert.Equal(Original, File.ReadAllText(file));
    }

    [Fact]
    public void SourceEmitterNeverLeaksToolingIds()
    {
        var file = Write("active.calr", Original);
        var state = Store.Sync([file]);
        var parsed = CalorSourceHelper.Parse(Original, file);
        var emitted = new CalorEmitter().Emit(parsed.Ast!);
        foreach (var declaration in state.Declarations)
            Assert.DoesNotContain(declaration.Id, emitted);
        Assert.DoesNotContain(parsed.Ast!.Functions.Single().LocalId, emitted);
    }

    [Fact]
    public void NamedModulesUseExactModuleKindAndRetainNestedIdentityAcrossRename()
    {
        const string source = """
            module Demo
              module Tools
                func Work () → int
                  !
                  return 1
                module Nested
                  func Inner () → int
                    !
                    return 2
            """;
        var file = Write("active.calr", source);
        var before = Store.Sync([file]);
        Assert.All(before.Declarations.Where(d => d.Name is "Demo" or "Tools" or "Nested"),
            declaration => Assert.Equal(IdKind.Module, declaration.Kind));
        var updated = source.Replace("Tools", "Helpers");
        var after = Store.Apply([new(file, source, updated)]);
        Assert.Equal(before.Declarations.Select(d => d.Id).Order(), after.Declarations.Select(d => d.Id).Order());
        var ast = CalorSourceHelper.Parse(updated, file).Ast!;
        Assert.True(ast.Classes.Single(node => node.Name == "Helpers").IsModule);
        Assert.Equal(after.Declarations.Select(d => d.Id).Order(),
            new IdScanner().Scan(ast, file).Select(d => d.Id).Order());
        var bound = new Binder(new DiagnosticBag(), file).Bind(ast);
        Assert.Contains(bound.SymbolsById.Keys,
            id => id == SymbolId.Create("declaration", after.Declarations.Single(d => d.Name == "Helpers").Id));
        var emitted = new CalorEmitter().Emit(ast);
        Assert.Contains("module Helpers", emitted);
        foreach (var declaration in after.Declarations)
            Assert.DoesNotContain(declaration.Id, emitted);
    }

    [Fact]
    public void LegacyStaticAstRemainsAClassIdentityWithoutRequiringRetiredSourceSyntax()
    {
        var legacy = new ClassDefinitionNode(TextSpan.Empty, IdGenerator.Generate(IdKind.Class), "Legacy",
            isAbstract: false, isSealed: false, isPartial: false, isStatic: true, baseClass: null,
            implementedInterfaces: [], typeParameters: [], fields: [], properties: [], constructors: [],
            methods: [], attributes: new AttributeCollection(), csharpAttributes: []);
        var module = CalorSourceHelper.Parse(Original).Ast!.With(update => update.Items = [legacy]);
        Assert.True(legacy.IsStatic);
        Assert.False(legacy.IsModule);
        var identity = Assert.Single(new IdScanner().Scan(module, "legacy-ast.calr").Where(d => d.Name == "Legacy"));
        Assert.Equal(IdKind.Class, identity.Kind);
        Assert.Equal(legacy.LocalId, identity.Id);
    }

    [Fact]
    public void ConvertedStaticClassesUseModuleIdentityWithoutReclassifyingLegacyStaticClasses()
    {
        var result = new CSharpToCalorConverter().Convert(
            "public static class Tools { public static int Work() => 1; }");
        Assert.True(result.Success);
        Assert.True(result.Ast!.Classes.Single().IsModule);
        var file = Write("converted.calr", result.CalorSource!);
        var state = Store.Sync([file]);
        Assert.Equal(IdKind.Module, state.Declarations.Single(d => d.Name == "Tools").Kind);
    }

    [Fact]
    public void ContractReconstructionPreservesBothSourceAndToolingIdentity()
    {
        var source = Original.Replace("return x", "=> 1 == 1\n    return x");
        var file = Write("active.calr", source);
        var state = Store.Sync([file]);
        var ast = CalorSourceHelper.Parse(source, file).Ast!;
        var simplified = new Calor.Compiler.Verification.ContractSimplificationPass(new DiagnosticBag()).Simplify(ast);
        Assert.NotSame(ast.Functions.Single(), simplified.Functions.Single());
        Assert.Equal(ast.Functions.Single().LocalId, simplified.Functions.Single().LocalId);
        Assert.Equal(ast.Functions.Single().Id, simplified.Functions.Single().Id);
        var emitted = new CalorEmitter().Emit(simplified);
        foreach (var declaration in state.Declarations)
            Assert.DoesNotContain(declaration.Id, emitted);
    }

    [Fact]
    public void ApplyRefusesStaleSourcesWithoutChangingSidecar()
    {
        var file = Write("active.calr", Original);
        Store.Sync([file]);
        var bytes = File.ReadAllBytes(Store.SidecarPath);
        File.AppendAllText(file, "\n");
        Assert.Throws<IOException>(() => Store.Apply([new(file, Original, Original.Replace("Add", "Sum"))]));
        Assert.Equal(bytes, File.ReadAllBytes(Store.SidecarPath));
        Assert.Equal(Original + "\n", File.ReadAllText(file));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedTransactionsRecoverForwardWithoutChangingIdentity(bool sourceAlreadyWritten)
    {
        var file = Write("active.calr", Original);
        var initial = Store.Sync([file]);
        var beforeSidecar = File.ReadAllText(Store.SidecarPath);
        var after = Original.Replace("Add", "Sum");
        var next = initial with { Declarations = initial.Declarations.Select(d => d.Name == "Add" ? d with { Name = "Sum" } : d).ToArray() };
        var journal = new
        {
            BeforeSidecar = beforeSidecar,
            AfterSidecar = JsonSerializer.Serialize(next),
            Changes = new[] { new DeclarationIdentityStore.SourceChange("active.calr", Original, after) }
        };
        File.WriteAllText(PathFor(".calor/ids.transaction.json"), JsonSerializer.Serialize(journal));
        if (sourceAlreadyWritten) File.WriteAllText(file, after);
        Store.Recover();
        Assert.Equal(after, File.ReadAllText(file));
        Assert.Equal(initial.Declarations.Single(d => d.Name == "Add").Id,
            Store.Sync().Declarations.Single(d => d.Name == "Sum").Id);
        Assert.False(File.Exists(PathFor(".calor/ids.transaction.json")));
    }

    [Fact]
    public void RecoveryRefusesToClobberExternalWrites()
    {
        var file = Write("active.calr", Original);
        Store.Sync([file]);
        var sidecar = File.ReadAllText(Store.SidecarPath);
        var after = Original.Replace("Add", "Sum");
        File.WriteAllText(PathFor(".calor/ids.transaction.json"), JsonSerializer.Serialize(new
        {
            BeforeSidecar = sidecar, AfterSidecar = sidecar,
            Changes = new[] { new DeclarationIdentityStore.SourceChange("active.calr", Original, after) }
        }));
        File.WriteAllText(file, "external edit");
        Assert.Throws<IOException>(() => Store.Recover());
        Assert.Equal("external edit", File.ReadAllText(file));
        Assert.Equal(sidecar, File.ReadAllText(Store.SidecarPath));
        Assert.True(File.Exists(PathFor(".calor/ids.transaction.json")));
    }

    [Fact]
    public void IndependentBranchAdditionsResolveFromConflictMarkers()
    {
        var file = Write("active.calr", Original);
        Store.Sync([file]);
        var common = File.ReadAllText(Store.SidecarPath);
        var left = Write("left.calr", Original.Replace("Demo", "Left"));
        var leftState = Store.Sync([left]);
        var leftText = File.ReadAllText(Store.SidecarPath);
        File.WriteAllText(Store.SidecarPath, common);
        var right = Write("right.calr", Original.Replace("Demo", "Right"));
        var rightState = Store.Sync([right]);
        var rightText = File.ReadAllText(Store.SidecarPath);
        File.WriteAllText(Store.SidecarPath, "<<<<<<< ours\n" + leftText + "\n=======\n" + rightText + "\n>>>>>>> theirs\n");
        var merged = Store.Sync();
        Assert.Equal(6, merged.Declarations.Count);
        Assert.Equal(leftState.Declarations.Single(d => d.File == "left.calr" && d.Kind == IdKind.Function).Id,
            merged.Declarations.Single(d => d.File == "left.calr" && d.Kind == IdKind.Function).Id);
        Assert.Equal(rightState.Declarations.Single(d => d.File == "right.calr" && d.Kind == IdKind.Function).Id,
            merged.Declarations.Single(d => d.File == "right.calr" && d.Kind == IdKind.Function).Id);
    }

    [Fact]
    public void SyncRejectsMalformedInputsAndPathEscapes()
    {
        var file = Write("active.calr", Original);
        Store.Sync([file]);
        var bytes = File.ReadAllBytes(Store.SidecarPath);
        File.WriteAllText(file, "not Calor");
        Assert.Throws<DeclarationIdentityParseException>(() => Store.Sync());
        Assert.Equal(bytes, File.ReadAllBytes(Store.SidecarPath));
        Assert.Throws<InvalidOperationException>(() => Store.Sync([Path.Combine(_root, "..", "outside.calr")]));
    }

    [Fact]
    public void ProjectIndexUsesStableSidecarIdsAfterTextRename()
    {
        var file = Write("active.calr", Original);
        Store.Sync([file]);
        var first = ProjectSymbolIndex.Build([file], out var firstSkipped);
        var initial = first.Documents.Single().BoundModule.SymbolsById.Values.Single(s => s.Name == "Add").Id;
        File.WriteAllText(file, Original.Replace("Add", "Sum"));
        var second = ProjectSymbolIndex.Build([file], out var secondSkipped);
        Assert.Empty(firstSkipped);
        Assert.Empty(secondSkipped);
        Assert.Equal(initial, second.Documents.Single().BoundModule.SymbolsById.Values.Single(s => s.Name == "Sum").Id);
    }

    [Fact]
    public void DefaultActiveInputSyncPicksUpNewFilesWithoutManualRegistration()
    {
        var first = Write("first.calr", Original);
        DeclarationIdentityStore.SyncActiveInputs([first], _root);
        var originalState = Store.Sync();
        var second = Write("sub/second.calr", Original.Replace("Demo", "Other"));
        DeclarationIdentityStore.SyncActiveInputs([first, second], _root);
        var state = Store.Sync();
        Assert.Equal(2, state.Files.Count);
        Assert.Equal(originalState.Declarations.Single(d => d.Kind == IdKind.Function).Id,
            state.Declarations.Single(d => d.File == "first.calr" && d.Kind == IdKind.Function).Id);
    }

    [Fact]
    public void SnapshotCheckUsesOriginalProjectIdentity()
    {
        var file = Write("active.calr", Original);
        var initial = Store.Sync([file]);
        var copy = Write("snapshot/active.calr", Original);
        DeclarationIdentityStore.CopyToSnapshot(new Dictionary<string, string> { [file] = copy });
        var parsed = CalorSourceHelper.Parse(Original, copy);
        Assert.Equal(initial.Declarations.Single(d => d.Name == "Add").Id, parsed.Ast!.Functions.Single().Id);
    }

    [Fact]
    public async Task McpFileWriteCommitsSourceAndSidecarTogether()
    {
        var file = Write("active.calr", Original);
        var initial = Store.Sync([file]);
        var after = Original.Replace("Add", "Sum");
        var tool = new FileWriteTool(new ProjectSessionManager(), _root);
        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { path = file, content = after }));
        Assert.False(result.IsError, result.Content.Single().Text);
        Assert.Equal(after, File.ReadAllText(file));
        Assert.Equal(initial.Declarations.Single(d => d.Name == "Add").Id,
            Store.Sync().Declarations.Single(d => d.Name == "Sum").Id);
        Assert.False(File.Exists(PathFor(".calor/ids.transaction.json")));
    }

    [Fact]
    public void MigrationWriterPreservesIdentityWithoutManualRegistration()
    {
        var file = PathFor("active.calr");
        ConversionFileWriter.WriteAtomic(file, Original);
        var before = Store.Sync().Declarations.Single(d => d.Name == "Add").Id;
        ConversionFileWriter.WriteAtomic(file, Original.Replace("Add", "Sum"));
        Assert.Equal(before, Store.Sync().Declarations.Single(d => d.Name == "Sum").Id);
    }

    [Fact]
    public void CanonicalLookingSemanticNameNeverSelectsSidecarIdentity()
    {
        var functionId = CompactIdGenerator.Generate(IdKind.Function);
        var source = Original.Replace("func Add", "func " + functionId);
        var file = Write("active.calr", source);
        var state = Store.Sync([file]);
        Assert.NotEqual(functionId, state.Declarations.Single(d => d.Name == functionId).Id);
        Assert.Equal(source, File.ReadAllText(file));
    }

    [Fact]
    public void ConcurrentToolingWriterIsRejectedRatherThanOverwritingState()
    {
        var file = Write("active.calr", Original);
        Store.Sync([file]);
        var bytes = File.ReadAllBytes(Store.SidecarPath);
        using var locked = new FileStream(PathFor(".calor/ids.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<IOException>(() => Store.Sync());
        Assert.Equal(bytes, File.ReadAllBytes(Store.SidecarPath));
    }

    [Fact]
    public void CliBuildCreatesIdentityFromItsActualInputs()
    {
        var file = Write("active.calr", Original);
        Write("historical.calr", "frozen input deliberately invalid");
        var result = CliTestHarness.RunCli(_root, "--input", file);
        Assert.True(result.ExitCode == 0, result.StdErr);
        Assert.True(File.Exists(Store.SidecarPath));
        Assert.Equal(["active.calr"], Store.Sync().Files);
        Assert.Equal("frozen input deliberately invalid", File.ReadAllText(PathFor("historical.calr")));
    }

    [Fact]
    public async Task McpRenameUsesPositionsAndKeepsNavigationIdentity()
    {
        var source = Original + "\n  func Use () → int\n    !\n    return Add(1)";
        var file = Write("active.calr", source);
        var initial = Store.Sync([file]);
        var sessions = new ProjectSessionManager();
        var tool = new FileWriteTool(sessions, _root);
        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new
        {
            action = "rename", projectDirectory = _root, filePath = file,
            line = 2, column = 8, newName = "Sum"
        }));
        Assert.False(result.IsError, result.Content.Single().Text);
        var updated = File.ReadAllText(file);
        Assert.Contains("func Sum", updated);
        Assert.Contains("Sum(1)", updated);
        var parsed = CalorSourceHelper.Parse(updated, file);
        Assert.Equal(initial.Declarations.Single(d => d.Name == "Add").Id, parsed.Ast!.Functions.Single(f => f.Name == "Sum").Id);
    }

    [Fact]
    public async Task McpMoveAcrossClassesAndFilesRetainsExactIdentity()
    {
        const string before = """
            module Demo
              class A
                func Work (int:x) → int
                  !
                  return x
              class B
            """;
        const string after = """
            module Demo
              class A
              class B
                func Work (int:x) → int
                  !
                  return x
            """;
        var file = Write("before.calr", before);
        var initial = Store.Sync([file]);
        var destination = PathFor("after.calr");
        var sessions = new ProjectSessionManager();
        var tool = new FileWriteTool(sessions, _root);
        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new
        {
            action = "move", projectDirectory = _root, filePath = file, line = 3, column = 10,
            destinationFile = destination, destinationLine = 4, destinationColumn = 10,
            changes = new[]
            {
                new { path = file, originalSource = (string?)before, modifiedSource = (string?)null },
                new { path = destination, originalSource = (string?)null, modifiedSource = (string?)after }
            }
        }));
        Assert.False(result.IsError, result.Content.Single().Text);
        Assert.False(File.Exists(file));
        Assert.Equal(after, File.ReadAllText(destination));
        Assert.Equal(initial.Declarations.Single(d => d.Name == "Work").Id,
            Store.Sync().Declarations.Single(d => d.Name == "Work").Id);
    }

    [Fact]
    public async Task McpRefactorPreviewDoesNotWriteSourceOrSidecar()
    {
        var file = Write("active.calr", Original);
        Store.Sync([file]);
        var bytes = File.ReadAllBytes(Store.SidecarPath);
        var sessions = new ProjectSessionManager();
        var tool = new FileWriteTool(sessions, _root);
        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new
        {
            action = "rename", projectDirectory = _root, filePath = file,
            line = 2, column = 8, newName = "Sum", preview = true
        }));
        Assert.False(result.IsError, result.Content.Single().Text);
        Assert.Equal(Original, File.ReadAllText(file));
        Assert.Equal(bytes, File.ReadAllBytes(Store.SidecarPath));
        Assert.False(File.Exists(PathFor(".calor/ids.transaction.json")));
    }

    [Fact]
    public void SignatureEditPreservesIdentityAndAmbiguousOverloadEditsFail()
    {
        var file = Write("active.calr", Original);
        var before = Store.Sync([file]);
        var after = Store.Apply([new(file, Original, Original.Replace("(int:x)", "(long:x)"))]);
        Assert.Equal(before.Declarations.Single(d => d.Name == "Add").Id,
            after.Declarations.Single(d => d.Name == "Add").Id);
        Store.Apply([new(file, Original.Replace("(int:x)", "(long:x)"), Original)]);
        var overloaded = Original + "\n  func Add (string:x) → string\n    !\n    return x";
        File.WriteAllText(file, overloaded);
        Store.Sync();
        var sidecar = File.ReadAllBytes(Store.SidecarPath);
        var changed = overloaded.Replace("(int:x)", "(long:x)").Replace("(string:x)", "(bool:x)");
        Assert.Throws<InvalidOperationException>(() => Store.Preview([new(file, overloaded, changed)]));
        Assert.Equal(sidecar, File.ReadAllBytes(Store.SidecarPath));
    }

    [Fact]
    public void RenamingAClassPreservesItsOverloadedMembers()
    {
        const string source = """
            module Demo
              class A
                func One () → int
                  !
                  return 1
                func Two () → int
                  !
                  return 2
            """;
        var file = Write("active.calr", source);
        var before = Store.Sync([file]);
        var after = Store.Apply([new(file, source, source.Replace("class A", "class B"))]);
        Assert.Equal(before.Declarations.Select(d => d.Id).Order(), after.Declarations.Select(d => d.Id).Order());
    }

    [Fact]
    public async Task InvalidActiveInputKeepsParserDiagnosticsAndSidecarUntouched()
    {
        var file = Write("active.calr", Original);
        Store.Sync([file]);
        var sidecar = File.ReadAllBytes(Store.SidecarPath);
        File.WriteAllText(file, "module Demo\n  func Broken () → int\n    return (");
        var failure = Assert.Throws<DeclarationIdentityParseException>(() => Store.Sync());
        Assert.All(failure.Diagnostics.Errors, diagnostic => Assert.Equal(file, diagnostic.FilePath));
        Assert.Equal(sidecar, File.ReadAllBytes(Store.SidecarPath));
        var result = await Calor.Compiler.Commands.TestCommand.RunLoopAsync(file);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains(result.Failures, item => item.Diagnostic != null && item.Diagnostic.Code != DiagnosticCode.CliInternalError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AmbiguousDeclarationsKeepBindingDiagnosticsWithoutWritingIdentity(bool registered)
    {
        var file = Write("active.calr", Original);
        if (registered) Store.Sync([file]);
        var before = File.Exists(Store.SidecarPath) ? File.ReadAllText(Store.SidecarPath) : null;
        var duplicate = Original + "\n  func Add (int:x) → int\n    !\n    return x\n";
        File.WriteAllText(file, duplicate);
        var failure = Assert.Throws<DeclarationIdentityParseException>(() => Store.Sync([file]));
        var diagnostic = Assert.Single(failure.Diagnostics.Errors);
        Assert.Equal(DiagnosticCode.DuplicateFunctionSignature, diagnostic.Code);
        Assert.Equal(file, diagnostic.FilePath);
        Assert.Equal(before, File.Exists(Store.SidecarPath) ? File.ReadAllText(Store.SidecarPath) : null);
        Assert.Equal(duplicate, File.ReadAllText(file));
        Assert.False(File.Exists(PathFor(".calor/ids.transaction.json")));
    }

    [Fact]
    public void ConditionalDeclarationsHaveDistinctStableIdentities()
    {
        const string source = """
            module Demo
              class A
                pp DEBUG
                  func Work () → int
                    !
                    return 1
                pp else
                  func Work () → int
                    !
                    return 2
            """;
        var file = Write("active.calr", source);
        var before = Store.Sync([file]);
        var methods = before.Declarations.Where(d => d.Kind == IdKind.Method).ToArray();
        Assert.Equal(2, methods.Length);
        Assert.NotEqual(methods[0].Id, methods[1].Id);
        var updated = source.Replace("func Work", "func Run");
        var after = Store.Apply([new(file, source, updated)]);
        Assert.Equal(methods.Select(d => d.Id).Order(), after.Declarations.Where(d => d.Kind == IdKind.Method).Select(d => d.Id).Order());
        var parse = CalorSourceHelper.Parse(updated, file);
        Assert.True(parse.IsSuccess);
        Assert.Equal(2, new IdScanner().Scan(parse.Ast!, file).Count(d => d.Kind == IdKind.Method));
    }

    [Theory]
    [InlineData(IdKind.Delegate)]
    [InlineData(IdKind.Event)]
    [InlineData(IdKind.Record)]
    [InlineData(IdKind.Union)]
    [InlineData(IdKind.Field)]
    [InlineData(IdKind.Variant)]
    public void AdditionalDeclarationKindsHaveCanonicalDistinctPrefixes(IdKind kind)
    {
        var id = IdGenerator.Generate(kind);
        Assert.True(IdValidator.IsCanonicalId(id));
        Assert.Equal(kind, IdGenerator.GetKindFromId(id));
        Assert.Equal(IdValidationResult.Valid, IdValidator.Validate(id, kind, isTestPath: false));
    }

    [Fact]
    public void DelegateEventFieldLambdaAndProofIdentitiesSurviveEdits()
    {
        const string source = """
            module Demo
              delegate Transform (int:value) → int
                ! unknown
              class A
                event EventHandler:Changed
                field int:value public
              func Main () → int
                !
                let System.Func<int>:Local = () =>
                  if true
                    proof{"positive"} 1 > 0
                  return 1
                return 0
            """;
        var initialParse = CalorSourceHelper.Parse(source);
        Assert.True(initialParse.IsSuccess, string.Join("; ", initialParse.Errors));
        var file = Write("active.calr", source);
        var before = Store.Sync([file]);
        Assert.Contains(before.Declarations, d => d.Kind == IdKind.Delegate);
        Assert.Contains(before.Declarations, d => d.Kind == IdKind.Event);
        Assert.Contains(before.Declarations, d => d.Kind == IdKind.Field);
        Assert.Contains(before.Declarations, d => d.Kind == IdKind.ProofObligation);
        Assert.Contains(before.Declarations, d => d.Kind == IdKind.ProofObligation && d.Container.Contains("Main"));
        var updated = source.Replace("Transform", "Convert").Replace("Changed", "Updated")
            .Replace("Local", "Inner").Replace("positive", "valid");
        var after = Store.Apply([new(file, source, updated)]);
        Assert.Equal(before.Declarations.Select(d => d.Id).Order(), after.Declarations.Select(d => d.Id).Order());
        var parsed = CalorSourceHelper.Parse(updated, file);
        Assert.True(parsed.IsSuccess, string.Join("; ", parsed.Errors));
        var entries = new IdScanner().Scan(parsed.Ast!, file);
        Assert.Equal(after.Declarations.Select(d => d.Id).Order(), entries.Select(d => d.Id).Order());
        var emitted = new CalorEmitter().Emit(parsed.Ast!);
        Assert.DoesNotContain(after.Declarations.Single(d => d.Kind == IdKind.Event).Id, emitted);
        Assert.DoesNotContain(after.Declarations.Single(d => d.Kind == IdKind.Delegate).Id, emitted);
    }

    [Fact]
    public void ScannerCoversRecordAndUnionAstDeclarationsWithoutInventingSourceSyntax()
    {
        var module = CalorSourceHelper.Parse(Original).Ast!;
        var record = new RecordDefinitionNode(TextSpan.Empty, IdGenerator.Generate(IdKind.Record), "Point",
            [new FieldDefinitionNode(TextSpan.Empty, "X", "i32", null, new AttributeCollection())], new AttributeCollection());
        var union = new UnionTypeDefinitionNode(TextSpan.Empty, IdGenerator.Generate(IdKind.Union), "Shape",
            [new VariantDefinitionNode(TextSpan.Empty, "Circle", [], new AttributeCollection())], new AttributeCollection());
        var ast = module.With(update => update.Items = [record, union]);
        var entries = new IdScanner().Scan(ast, "ast.calr");
        Assert.Contains(entries, e => e.Kind == IdKind.Record && e.Name == "Point");
        Assert.Contains(entries, e => e.Kind == IdKind.Union && e.Name == "Shape");
    }
}
