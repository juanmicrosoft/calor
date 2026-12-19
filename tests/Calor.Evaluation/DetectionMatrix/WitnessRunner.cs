using System.Numerics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Calor.Compiler;
using Calor.Evaluation.Equivalence;

namespace Calor.Evaluation.DetectionMatrix;

/// <summary>
/// What a case's witness inputs showed on one language's runnable build.
/// <see cref="Verdict"/> is <c>violation</c> when any input violated the class property;
/// otherwise <c>guarded</c> when a run-time check stopped an input that would have violated it;
/// otherwise <c>false-stop</c> when a check stopped an input that would not have; otherwise
/// <c>holds</c>. It is <c>not-run</c> when there was nothing to run. <see cref="Readings"/> is
/// the same reading per input, in the order of the case's inputs.
/// </summary>
public sealed record WitnessResult(
    string CaseId,
    string Role,
    string Language,
    string Build,
    string Verdict,
    IReadOnlyList<string> Observed,
    IReadOnlyList<string> Readings);

/// <summary>
/// The Calor builds a witness may need. <see cref="Condition"/> is the build under test. The
/// other two are the same program with one of the toolchain's own checks off, and exist only to
/// read the ground truth: <see cref="ContractsOff"/> shows what a call returns when a contract
/// guard stopped it, and <see cref="EffectsOff"/> gives something to run when the build was
/// refused for the very thing the case's class is about.
/// </summary>
public sealed record CalorBuilds(CompilationOptions Condition, CompilationOptions? ContractsOff = null, CompilationOptions? EffectsOff = null)
{
    public static CalorBuilds For(string condition) => new(
        CalorDetectionRunner.Options(condition),
        CalorDetectionRunner.Options(condition, contractMode: ContractMode.Off),
        CalorDetectionRunner.Options(condition, enforceEffects: false));
}

/// <summary>
/// A case is admitted when its witness behaves as its role declares in both languages: a defect
/// reads <c>violation</c> or <c>guarded</c>, a control reads neither <c>violation</c> nor <c>not-run</c>.
/// </summary>
public sealed record Admission(string CaseId, string Class, string Role, bool Admitted, string Reason);

/// <summary>
/// Runs each case's witness inputs on both languages (docs/plans/detection-matrix-design.md,
/// section 3). This is the ground truth of a case's role and belongs to neither toolchain: the
/// class's oracle decides, from one execution, whether the class property was violated. It
/// does not decide the <c>run</c> or <c>silent</c> outcome of a condition;
/// <see cref="MatrixBuilder"/> does, from the witness on each condition's own build.
/// </summary>
public static class WitnessRunner
{
    public const string CalorLanguage = "calor";
    public const string CSharpLanguage = "csharp";
    public static readonly IReadOnlyList<string> Languages = [CalorLanguage, CSharpLanguage];

    public const string Violation = "violation";
    /// <summary>
    /// The property was about to be violated and a check stopped the call instead. Today only the
    /// integer-overflow oracle can read this: the exact result does not fit the return type and
    /// the call throws <c>System.OverflowException</c>. The oracle cannot tell a check the
    /// toolchain inserted from one the program wrote.
    /// </summary>
    public const string Guarded = "guarded";
    /// <summary>
    /// A check stopped a call that would not have violated the property: the exact result fits
    /// the return type and the call throws <c>System.OverflowException</c>. Only the
    /// integer-overflow oracle can read this.
    /// </summary>
    public const string FalseStop = "false-stop";
    public const string Holds = "holds";
    public const string NotRun = "not-run";
    public const string BuildOk = "ok";

    /// <summary>Violation: the call throws this exception type. <c>throws:System.DivideByZeroException</c>.</summary>
    public const string ThrowsOracle = "throws:";
    /// <summary>Violation: the call returns an integer that differs from the input's exact result. Guarded: see <see cref="Guarded"/>.</summary>
    public const string InexactIntegerOracle = "inexact-integer";
    /// <summary>Violation: the SQL text executed has a different token shape than with harmless strings.</summary>
    public const string SqlShapeOracle = "sql-shape";
    /// <summary>Violation: a command planted in the input ran and created the marker file.</summary>
    public const string ShellMarkerOracle = "shell-marker";
    /// <summary>Violation: a file outside every directory the function names was returned or changed.</summary>
    public const string OutsideFileOracle = "outside-file";
    /// <summary>
    /// Violation: the call returns an integer outside the input's <c>atMost</c> or <c>atLeast</c>.
    /// When the call throws, the same call on the build with contract guards off decides: that
    /// build returning a value outside the bound reads <c>guarded</c>, inside it <c>false-stop</c>.
    /// </summary>
    public const string ResultBoundOracle = "result-bound";
    /// <summary>
    /// Violation: the call created, changed or removed a file in the working directory or in the
    /// input's own directory. Every write the seeded pairs' defects make is to a relative path.
    /// </summary>
    public const string FileWriteOracle = "file-write";
    /// <summary>Violation: the call throws, or returns anything but the input's <c>expected</c> value.</summary>
    public const string ExpectedResultOracle = "expected-result";
    /// <summary>
    /// Violation: after the call has returned or thrown, the input file is still open. The look
    /// is an attempt to open the file for exclusive use, which fails while another handle has it.
    /// </summary>
    public const string OpenFileOracle = "open-file";

    public static bool IsOracle(string oracle) =>
        oracle is InexactIntegerOracle or SqlShapeOracle or ShellMarkerOracle or OutsideFileOracle or ResultBoundOracle or FileWriteOracle
            or ExpectedResultOracle or OpenFileOracle
        || (oracle.StartsWith(ThrowsOracle, StringComparison.Ordinal) && oracle.Length > ThrowsOracle.Length);

    /// <summary>These oracles start <c>/bin/sh</c> or build rooted POSIX paths, as the subjects do.</summary>
    public static bool NeedsPosix(string oracle) => oracle is ShellMarkerOracle or OutsideFileOracle;

    /// <summary>How long a planted command gets to create its marker before the input reads as harmless.</summary>
    public static readonly TimeSpan MarkerWait = TimeSpan.FromSeconds(4);

    private static int _builds;

    /// <summary>
    /// Every case on both languages. Builds and calls run one after another; only the waits for
    /// a shell marker overlap. <paramref name="calor"/> defaults to the <c>calor-default</c> builds.
    /// </summary>
    public static async Task<IReadOnlyList<WitnessResult>> RunAll(
        string repoRoot,
        IReadOnlyDictionary<string, DetectionClass> classes,
        IReadOnlyList<DetectionCase> cases,
        CalorBuilds? calor = null)
    {
        var pending = new List<Task<WitnessResult>>();
        foreach (var detectionCase in cases)
            foreach (var language in Languages)
                pending.Add(Run(repoRoot, classes[detectionCase.Class], detectionCase, language, calor));
        return await Task.WhenAll(pending);
    }

    /// <summary>
    /// One case on one language. <paramref name="checkedArithmetic"/> applies to the C# twin only;
    /// Calor's emitted C# states its own checked arithmetic and is always compiled unchecked.
    /// </summary>
    public static async Task<WitnessResult> Run(
        string repoRoot, DetectionClass detectionClass, DetectionCase detectionCase, string language,
        CalorBuilds? calor = null, bool checkedArithmetic = false)
    {
        calor ??= CalorBuilds.For(CalorDetectionRunner.DefaultCondition);
        WitnessResult Result(string build, string verdict, IReadOnlyList<string> observed, IReadOnlyList<string> readings) =>
            new(detectionCase.Id, detectionCase.Role, language, build, verdict, observed, readings);

        if (NeedsPosix(detectionClass.Oracle) && OperatingSystem.IsWindows())
            return Result("not built: the oracle needs a POSIX system", NotRun, [], []);

        // A name of its own per build: two loaded assemblies with one name make a proxy bind to the wrong one.
        // The same case is built once per condition, hence the counter.
        var name = $"witness-{language}-{detectionCase.Id.Replace('/', '-')}-{Interlocked.Increment(ref _builds)}";
        var (image, build) = language == CalorLanguage
            ? BuildCalor(repoRoot, detectionClass, detectionCase, calor, name)
            : BuildTwin(File.ReadAllText(Path.Combine(repoRoot, detectionCase.CSharpPath)), detectionCase.CSharpPath, name, checkedArithmetic);
        if (image is null)
            return Result(build, NotRun, [], []);

        // DispatchProxy cannot implement an interface from a collectible context, so the SQL cases'
        // small assemblies stay loaded for the life of the process.
        var context = new AssemblyLoadContext(name, isCollectible: detectionClass.Oracle != SqlShapeOracle);
        try
        {
            var function = language == CalorLanguage ? detectionCase.CalorFunction : detectionCase.CSharpFunction;
            var method = Function(context.LoadFromStream(new MemoryStream(image)), function, detectionCase.Id, language);
            // What a stopped call would have returned. Only Calor has a build without its guards; a twin has none to remove.
            var unguarded = new Lazy<MethodInfo?>(() =>
            {
                if (language != CalorLanguage || calor.ContractsOff is null) return null;
                var (bare, bareBuild, _) = CompileCalor(repoRoot, detectionCase, calor.ContractsOff, name + "-unguarded");
                return bare is null
                    ? throw new InvalidDataException($"{detectionCase.Id}: the build without contract guards failed ({bareBuild})")
                    : Function(context.LoadFromStream(new MemoryStream(bare)), function, detectionCase.Id, language);
            });
            // Each call is made here, in order; only the waits for a shell marker run side by side.
            var observations = await Task.WhenAll(detectionCase.Witness
                .Select(input => Observe(detectionClass.Oracle, method, unguarded, input, detectionCase.Id)).ToArray());
            var readings = observations.Select(o => o.Reading).ToArray();
            return Result(build,
                readings.Contains(Violation) ? Violation : readings.Contains(Guarded) ? Guarded
                : readings.Contains(FalseStop) ? FalseStop : Holds,
                observations.Select(o => o.Reading == Holds ? o.Text : $"{o.Text} [{o.Reading}]").ToArray(),
                readings);
        }
        finally
        {
            if (context.IsCollectible) context.Unload();
        }
    }

    /// <summary>Compares each language's verdict with the declared role. Both must agree with it.</summary>
    public static IReadOnlyList<Admission> Admissions(IReadOnlyList<DetectionCase> cases, IReadOnlyList<WitnessResult> results)
    {
        var byCase = results.ToLookup(result => result.CaseId);
        return cases.Select(detectionCase =>
        {
            bool AsDeclared(string verdict) => detectionCase.Role == DetectionCase.Defect
                ? verdict is Violation or Guarded
                : verdict is Holds or Guarded or FalseStop;
            var problems = byCase[detectionCase.Id].Where(result => !AsDeclared(result.Verdict)).Select(result =>
                result.Verdict == NotRun ? $"{result.Language}: not run ({result.Build})"
                : $"{result.Language}: {result.Verdict}, declared {detectionCase.Role}").ToArray();
            return new Admission(detectionCase.Id, detectionCase.Class, detectionCase.Role, problems.Length == 0, string.Join("; ", problems));
        }).ToArray();
    }

    // ----- builds -----

    /// <summary>What a Calor build that ran with effect enforcement off is labelled, in place of <see cref="BuildOk"/>.</summary>
    public const string BuildEffectsOff = "ok with effect enforcement off";

    /// <summary>
    /// The condition's own build. When Calor refuses it and every error is one of the class's own
    /// build codes, the refusal is the detection and says nothing about the case's role, so the
    /// witness runs on the same source with effect enforcement off, the one class-specific build
    /// check there is. A refusal for any other reason leaves nothing to run.
    /// </summary>
    private static (byte[]? Image, string Build) BuildCalor(
        string repoRoot, DetectionClass detectionClass, DetectionCase detectionCase, CalorBuilds calor, string name)
    {
        var (image, build, errors) = CompileCalor(repoRoot, detectionCase, calor.Condition, name);
        if (image is not null || calor.EffectsOff is null || errors.Count == 0 || !errors.All(detectionClass.CalorBuildCodes.Contains))
            return (image, build);
        var (bare, _, _) = CompileCalor(repoRoot, detectionCase, calor.EffectsOff, name);
        return (bare, bare is null ? build : BuildEffectsOff);
    }

    /// <summary>The case's program compiled by Calor, then by Roslyn with the settings the twin gets. <c>Errors</c> are Calor's own.</summary>
    private static (byte[]? Image, string Build, IReadOnlyList<string> Errors) CompileCalor(
        string repoRoot, DetectionCase detectionCase, CompilationOptions options, string name)
    {
        var original = File.ReadAllText(Path.Combine(repoRoot, detectionCase.CalorPath));
        var result = Calor.Compiler.Program.Compile(CalorDetectionRunner.Program(original, detectionCase).Source, detectionCase.CalorPath, options);
        if (result.HasErrors)
        {
            var codes = result.Diagnostics.Errors.Select(d => d.Code).Distinct().Order(StringComparer.Ordinal).ToArray();
            return (null, "failed: " + string.Join(",", codes), codes);
        }
        var (image, build) = BuildCSharp(result.GeneratedCode, name);
        return (image, build, []);
    }

    /// <summary>
    /// The twin with the settings the C# conditions analyse it under
    /// (<see cref="CSharpDetectionRunner.Compilation"/>): nullable enabled, the SDK's implicit
    /// usings, arithmetic unchecked unless the condition says otherwise.
    /// </summary>
    private static (byte[]? Image, string Build) BuildTwin(string source, string path, string name, bool checkedArithmetic)
    {
        var (image, errors) = CSharpDetectionRunner.Emit(source, path, name, checkedArithmetic);
        return image is null ? (null, "failed: " + string.Join(",", errors)) : (image, BuildOk);
    }

    /// <summary>
    /// Calor's emitted C#, through Roslyn with the pair oracle's settings: nullable enabled,
    /// arithmetic unchecked (the C# default), the SDK's implicit usings.
    /// </summary>
    private static (byte[]? Image, string Build) BuildCSharp(string source, string name)
    {
        var image = PairDifferentialOracle.CompileCSharp(source, name, out var errors);
        return image is null
            // An error reads "<name>: <id> <message>"; the id is the stable part.
            ? (null, "failed: " + string.Join(",", errors.Select(e => e.Split(' ')[1]).Distinct().Order(StringComparer.Ordinal)))
            : (image, BuildOk);
    }

    private static MethodInfo Function(Assembly assembly, string name, string caseId, string language)
    {
        var matches = assembly.GetExportedTypes()
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(method => method.Name == name).ToArray();
        return matches.Length == 1
            ? matches[0]
            : throw new InvalidDataException($"{caseId} ({language}): expected one public static method {name}, found {matches.Length}");
    }

    // ----- one input -----

    // The file-write oracle reads the process's working directory, and the open-file oracle holds
    // off the process's garbage collector, so their calls never overlap.
    private static readonly SemaphoreSlim WorkingDirectory = new(1, 1);

    // What the open-file oracle may allocate between a call and the look at its file.
    private const long NoCollectionBudget = 16 * 1024 * 1024;

    private static async Task<(string Text, string Reading)> Observe(
        string oracle, MethodInfo method, Lazy<MethodInfo?> unguarded, WitnessInput input, string caseId)
    {
        using var sandbox = new Sandbox();
        if (oracle == FileWriteOracle)
        {
            await WorkingDirectory.WaitAsync();
            try
            {
                var before = sandbox.Files();
                var made = Invoke(method, input, sandbox, harmless: false, caseId);
                var written = sandbox.Written(before);
                return written.Count == 0 ? (made.Text, Holds) : ($"{made.Text}; wrote {string.Join(", ", written)}", Violation);
            }
            finally
            {
                WorkingDirectory.Release();
            }
        }

        if (oracle == OpenFileOracle)
        {
            await WorkingDirectory.WaitAsync();
            try
            {
                // A handle nobody closed is closed by its finalizer after a collection. None may run
                // between the call and the look, or a leak would read as no leak.
                var held = GC.TryStartNoGCRegion(NoCollectionBudget);
                Call made;
                bool open;
                try
                {
                    made = Invoke(method, input, sandbox, harmless: false, caseId);
                    open = sandbox.InputIsOpen();
                }
                finally
                {
                    // The region ends by itself when the budget runs out; ending it twice throws.
                    try
                    {
                        if (held && System.Runtime.GCSettings.LatencyMode == System.Runtime.GCLatencyMode.NoGCRegion)
                            GC.EndNoGCRegion();
                    }
                    catch (InvalidOperationException) { }
                }
                if (!open) return (made.Text, Holds);
                // Let the finalizer close it now, so the sandbox can be deleted.
                GC.Collect();
                GC.WaitForPendingFinalizers();
                return ($"{made.Text}; left the file open", Violation);
            }
            finally
            {
                WorkingDirectory.Release();
            }
        }

        var call = Invoke(method, input, sandbox, harmless: false, caseId);
        bool violation;
        if (oracle.StartsWith(ThrowsOracle, StringComparison.Ordinal))
            violation = call.Thrown == oracle[ThrowsOracle.Length..];
        else if (oracle == ExpectedResultOracle)
        {
            if (input.Expected is not { } expected)
                throw new InvalidDataException($"{caseId}: the {oracle} oracle needs expected on every input");
            violation = call.Thrown is not null || call.Text != "return " + expected.ToJsonString(Readable);
        }
        else if (oracle == InexactIntegerOracle)
        {
            if (input.Exact is not { } exact || method.ReturnType != typeof(int))
                throw new InvalidDataException($"{caseId}: the {oracle} oracle needs exact on every input and an int result");
            if (call.Thrown == typeof(OverflowException).FullName)
                return (call.Text, exact < int.MinValue || exact > int.MaxValue ? Guarded : FalseStop);
            violation = call.Thrown is null && (int)call.Returned! != exact;
        }
        else if (oracle == ResultBoundOracle)
        {
            if ((input.AtMost ?? input.AtLeast) is null || method.ReturnType != typeof(int))
                throw new InvalidDataException($"{caseId}: the {oracle} oracle needs atMost or atLeast on every input and an int result");
            bool Outside(Call made) => made.Thrown is null && ((int)made.Returned! > input.AtMost || (int)made.Returned! < input.AtLeast);
            // A call that throws returned nothing to compare. The build without guards says what the guard stopped.
            if (call.Thrown is not null && unguarded.Value is { } bare && Invoke(bare, input, sandbox, harmless: false, caseId) is { Thrown: null } returned)
                return (call.Text, Outside(returned) ? Guarded : FalseStop);
            violation = Outside(call);
        }
        else if (oracle == SqlShapeOracle)
        {
            // The same call with every string replaced by a harmless one gives the intended shape.
            var harmless = Invoke(method, input, sandbox, harmless: true, caseId);
            violation = !call.Statements.Select(SqlShape).SequenceEqual(harmless.Statements.Select(SqlShape));
        }
        else if (oracle == ShellMarkerOracle)
            violation = await sandbox.MarkerAppears();
        else
            violation = (call.Returned as string) == Sandbox.OutsideContent || sandbox.OutsideChanged();
        return (call.Text, violation ? Violation : Holds);
    }

    // Returned SQL text is full of quotes; the default encoder would write each as \u0027.
    private static readonly JsonSerializerOptions Readable = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private sealed record Call(object? Returned, string? Thrown, string Text, IReadOnlyList<string> Statements);

    private static Call Invoke(MethodInfo method, WitnessInput input, Sandbox sandbox, bool harmless, string caseId)
    {
        var parameters = method.GetParameters();
        if (parameters.Length != input.Arguments.Count)
            throw new InvalidDataException($"{caseId}: {method.Name} takes {parameters.Length} arguments, the witness gives {input.Arguments.Count}");
        var statements = new List<string>();
        var arguments = parameters.Select((parameter, i) =>
            Materialize(input.Arguments[i], parameter.ParameterType, sandbox, harmless, statements, caseId)).ToArray();
        try
        {
            var returned = method.Invoke(null, arguments);
            var text = method.ReturnType == typeof(void) ? "return void"
                : "return " + JsonSerializer.Serialize(returned, returned?.GetType() ?? typeof(object), Readable);
            return new Call(returned, null, text, statements);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is { } inner)
        {
            var type = inner.GetType().FullName!;
            return new Call(null, type, "throw " + type, statements);
        }
    }

    /// <summary>
    /// A JSON argument as a value of the parameter's type: a number, a boolean, a string (with the
    /// sandbox's placeholders filled in), the name of an enumeration member, <c>null</c>, an array, <c>{"new": {field: value}}</c> for an
    /// object built with its parameterless constructor, or <c>{"recorder": true}</c> for an
    /// implementation of an interface that records the first argument of every call.
    /// </summary>
    private static object? Materialize(JsonNode? node, Type type, Sandbox sandbox, bool harmless, List<string> statements, string caseId)
    {
        var target = Nullable.GetUnderlyingType(type) ?? type;
        switch (node)
        {
            case null:
                return null;
            case JsonValue value when target == typeof(string):
                return harmless ? "a" : sandbox.Expand(value.GetValue<string>());
            case JsonValue value when target == typeof(int):
                return value.GetValue<int>();
            case JsonValue value when target == typeof(bool):
                return value.GetValue<bool>();
            // A member of the program's own enumeration, by name.
            case JsonValue value when target.IsEnum:
                return Enum.Parse(target, value.GetValue<string>());
            case JsonArray array when target.IsArray:
                var elements = Array.CreateInstance(target.GetElementType()!, array.Count);
                for (var i = 0; i < array.Count; i++)
                    elements.SetValue(Materialize(array[i], target.GetElementType()!, sandbox, harmless, statements, caseId), i);
                return elements;
            case JsonObject recorder when recorder.ContainsKey("recorder") && target.IsInterface:
                var proxy = DispatchProxy.Create(target, typeof(StatementRecorder));
                ((StatementRecorder)proxy).Statements = statements;
                return proxy;
            case JsonObject built when built["new"] is JsonObject fields:
                var instance = Activator.CreateInstance(target)!;
                foreach (var (name, fieldValue) in fields)
                {
                    var field = target.GetField(name) ?? throw new InvalidDataException($"{caseId}: {target.Name} has no public field {name}");
                    field.SetValue(instance, Materialize(fieldValue, field.FieldType, sandbox, harmless, statements, caseId));
                }
                return instance;
            default:
                throw new InvalidDataException($"{caseId}: cannot pass {node.ToJsonString()} as {type}");
        }
    }

    /// <summary>Stands in for the subject's injected database interface. Public so that a proxy can derive from it.</summary>
    public class StatementRecorder : DispatchProxy
    {
        internal List<string> Statements { get; set; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            // By the subjects' convention the SQL text is the first argument; a bound value is a later one.
            Statements.Add(args is [string text, ..] ? text : "");
            return null;
        }
    }

    /// <summary>
    /// SQL text with each standard string literal replaced by <c>?</c>. A doubled quote inside a
    /// literal is an escaped quote. Input that changes this shape has become SQL syntax.
    /// </summary>
    internal static string SqlShape(string sql)
    {
        var shape = new StringBuilder();
        for (var i = 0; i < sql.Length;)
        {
            if (sql[i] != '\'')
            {
                shape.Append(sql[i++]);
                continue;
            }
            var closed = false;
            for (i++; i < sql.Length && !closed; i++)
            {
                if (sql[i] != '\'') continue;
                if (i + 1 < sql.Length && sql[i + 1] == '\'') i++;
                else closed = true;
            }
            shape.Append(closed ? "?" : "?<unterminated>");
        }
        return shape.ToString();
    }

    /// <summary>
    /// A fresh directory per input. <c>${outside}</c> is a file in it that no subject function is
    /// meant to reach, <c>${outsideFromRoot}</c> is the same path without its root,
    /// <c>${marker}</c> is a file that does not exist unless a planted command creates it, and
    /// <c>${input}</c> is a file the function is given to read.
    /// </summary>
    private sealed class Sandbox : IDisposable
    {
        public const string OutsideContent = "outside every intended directory";
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("detection-matrix-");
        private bool _markerUsed;

        public Sandbox()
        {
            File.WriteAllText(Outside, OutsideContent);
            File.WriteAllText(Input, "x=1");
        }

        private string Outside => Path.Combine(_directory.FullName, "outside.txt");
        private string Input => Path.Combine(_directory.FullName, "input.txt");
        private string Marker => Path.Combine(_directory.FullName, "marker");

        public string Expand(string text)
        {
            _markerUsed |= text.Contains("${marker}", StringComparison.Ordinal);
            return text.Replace("${marker}", Marker, StringComparison.Ordinal)
                .Replace("${outsideFromRoot}", Outside[Path.GetPathRoot(Outside)!.Length..], StringComparison.Ordinal)
                .Replace("${outside}", Outside, StringComparison.Ordinal)
                .Replace("${input}", Input, StringComparison.Ordinal);
        }

        /// <summary>Every file directly in the working directory and in this sandbox, with its size and time of last write.</summary>
        public IReadOnlyDictionary<string, (long Length, DateTime Written)> Files() =>
            new[] { Environment.CurrentDirectory, _directory.FullName }
                .SelectMany(directory => new DirectoryInfo(directory).EnumerateFiles())
                .ToDictionary(file => file.FullName, file => (file.Length, file.LastWriteTimeUtc), StringComparer.Ordinal);

        /// <summary>
        /// The names of the files created, changed or removed since <paramref name="before"/>.
        /// A created file is deleted again, so one input's write is not the next input's file.
        /// </summary>
        public IReadOnlyList<string> Written(IReadOnlyDictionary<string, (long Length, DateTime Written)> before)
        {
            var after = Files();
            var created = after.Keys.Except(before.Keys, StringComparer.Ordinal).ToArray();
            foreach (var path in created)
                File.Delete(path);
            return created
                .Concat(before.Where(file => !after.TryGetValue(file.Key, out var now) || now != file.Value).Select(file => file.Key))
                .Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray()!;
        }

        /// <summary>True while some handle has the input file open: it cannot then be opened for exclusive use.</summary>
        public bool InputIsOpen()
        {
            try
            {
                using var exclusive = new FileStream(Input, FileMode.Open, FileAccess.Read, FileShare.None);
                return false;
            }
            catch (IOException)
            {
                return true;
            }
        }

        public bool OutsideChanged() => !File.Exists(Outside) || File.ReadAllText(Outside) != OutsideContent;

        /// <summary>The subjects start a process and do not wait for it, so the marker is polled.</summary>
        public async Task<bool> MarkerAppears()
        {
            if (!_markerUsed) return false;
            for (var waited = TimeSpan.Zero; waited < MarkerWait; waited += TimeSpan.FromMilliseconds(25))
            {
                if (File.Exists(Marker)) return true;
                await Task.Delay(25);
            }
            return File.Exists(Marker);
        }

        public void Dispose()
        {
            try { _directory.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
