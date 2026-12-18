using System.Reflection;
using System.Runtime.Loader;
using System.Globalization;
using Calor.Compiler.CodeGen;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Calor.Verification.Tests.VerifierRuntimeDifferential;

internal sealed class GeneratedRuntime : IDisposable
{
    private CollectibleGeneratedLoadContext? _loadContext;
    private Assembly? _assembly;
    private Type? _moduleType;
    private bool _disposed;

    private GeneratedRuntime(
        CollectibleGeneratedLoadContext loadContext,
        Assembly assembly,
        Type moduleType)
    {
        _loadContext = loadContext;
        _assembly = assembly;
        _moduleType = moduleType;
        LoadContextReference = new WeakReference(loadContext);
    }

    internal WeakReference LoadContextReference { get; }

    internal bool IsCollectible => _loadContext?.IsCollectible == true;

    public static GeneratedRuntime Compile(string assemblyName, string generatedCode, string moduleName)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var trees = new[]
        {
            CSharpSyntaxTree.ParseText(GeneratedCSharpCompiler.GlobalUsingsPreamble, parseOptions),
            CSharpSyntaxTree.ParseText(generatedCode, parseOptions)
        };
        var compilation = CSharpCompilation.Create(
            assemblyName,
            trees,
            GeneratedCSharpCompiler.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        if (!emit.Success)
        {
            var errors = string.Join(
                Environment.NewLine,
                emit.Diagnostics
                    .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                    .Select(diagnostic => diagnostic.ToString()));
            throw new InvalidOperationException(
                $"Generated differential C# did not compile:{Environment.NewLine}{errors}");
        }

        stream.Position = 0;
        var loadContext = new CollectibleGeneratedLoadContext(assemblyName);
        try
        {
            var assembly = loadContext.LoadFromStream(stream);
            var moduleType = assembly.GetType($"{moduleName}.{moduleName}Module")
                ?? throw new InvalidOperationException(
                    $"Generated module type '{moduleName}.{moduleName}Module' was not found.");
            return new GeneratedRuntime(loadContext, assembly, moduleType);
        }
        catch
        {
            loadContext.Unload();
            throw;
        }
    }

    public RuntimeVerdict Invoke(string methodName, IReadOnlyList<string> parameterTypes, out string? detail)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return InvokeArguments(methodName, parameterTypes.Select(CreateArgument).ToArray(), out detail);
    }

    public RuntimeVerdict InvokeArguments(string methodName, object?[] arguments, out string? detail)
        => InvokeArguments(methodName, arguments, out detail, out _);

    public RuntimeVerdict InvokeArguments(
        string methodName, object?[] arguments, out string? detail, out object? value)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        value = null;
        var moduleType = _moduleType
            ?? throw new ObjectDisposedException(nameof(GeneratedRuntime));
        var method = moduleType.GetMethod(
                methodName,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException($"Generated method '{methodName}' was not found.");
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        var controlledCulture = CultureInfo.GetCultureInfo(DifferentialGate.RuntimeCultureName);

        try
        {
            CultureInfo.CurrentCulture = controlledCulture;
            CultureInfo.CurrentUICulture = controlledCulture;
            try
            {
                value = method.Invoke(null, arguments);
                detail = null;
                return RuntimeVerdict.Completed;
            }
            catch (TargetInvocationException invocation) when (invocation.InnerException != null)
            {
                var inner = invocation.InnerException;
                detail = $"{inner.GetType().FullName}: {inner.Message}";
                if (inner is Calor.Runtime.ContractViolationException)
                    return RuntimeVerdict.GuardFailed;
                if (inner is InvalidOperationException
                    && inner.Message.StartsWith("Proof obligation", StringComparison.Ordinal))
                {
                    return RuntimeVerdict.GuardFailed;
                }
                return RuntimeVerdict.RuntimeError;
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    private object? CreateArgument(string typeName)
    {
        return typeName switch
        {
            "i8" or "i16" or "i32" or "i64"
                or "u8" or "u16" or "u32" or "u64" => CreateIntegerWitness(typeName),
            "bool" => true,
            "str" => "ascii",
            "Probe" => CreateProbe(),
            _ when typeName.EndsWith("[]", StringComparison.Ordinal) =>
                CreateArray(typeName[..^2]),
            _ => throw new InvalidOperationException(
                $"No deterministic runtime witness is registered for parameter type '{typeName}'.")
        };
    }

    private object CreateProbe()
    {
        var assembly = _assembly
            ?? throw new ObjectDisposedException(nameof(GeneratedRuntime));
        var type = assembly.GetType("VerifierDifferential.Probe")
            ?? throw new InvalidOperationException("Generated Probe type was not found.");
        var value = Activator.CreateInstance(type)
            ?? throw new InvalidOperationException("Generated Probe instance could not be created.");
        type.GetField("Value", BindingFlags.Public | BindingFlags.Instance)
            ?.SetValue(value, DifferentialGate.ProbeFieldWitness);
        return value;
    }

    private static Array CreateArray(string elementTypeName)
    {
        var elementType = elementTypeName switch
        {
            "i8" => typeof(sbyte),
            "i16" => typeof(short),
            "i32" => typeof(int),
            "i64" => typeof(long),
            "u8" => typeof(byte),
            "u16" => typeof(ushort),
            "u32" => typeof(uint),
            "u64" => typeof(ulong),
            _ => throw new InvalidOperationException(
                $"No deterministic array witness is registered for '{elementTypeName}[]'.")
        };
        var array = Array.CreateInstance(elementType, 1);
        array.SetValue(CreateIntegerWitness(elementTypeName), 0);
        return array;
    }

    private static object CreateIntegerWitness(string typeName) => typeName switch
    {
        "i8" => sbyte.MaxValue,
        "i16" => short.MaxValue,
        "i32" => short.MaxValue + 1,
        "i64" => 2L,
        "u8" => byte.MaxValue,
        "u16" => (ushort)(byte.MaxValue + 1),
        "u32" => 3U,
        "u64" => 3UL,
        _ => throw new InvalidOperationException(
            $"No deterministic integer witness is registered for '{typeName}'.")
    };

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        var loadContext = _loadContext;
        _moduleType = null;
        _assembly = null;
        _loadContext = null;
        loadContext?.Unload();
        GC.SuppressFinalize(this);
    }

    private sealed class CollectibleGeneratedLoadContext : AssemblyLoadContext
    {
        public CollectibleGeneratedLoadContext(string name)
            : base(name, isCollectible: true)
        {
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            return Default.Assemblies.FirstOrDefault(
                assembly => AssemblyName.ReferenceMatchesDefinition(
                    assembly.GetName(),
                    assemblyName));
        }
    }
}

internal static class GeneratedMethodInspector
{
    public static IReadOnlyDictionary<string, string> ExtractMethods(string generatedCode)
    {
        var root = CSharpSyntaxTree.ParseText(
                generatedCode,
                new CSharpParseOptions(LanguageVersion.Preview))
            .GetRoot();
        return root.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .ToDictionary(
                method => method.Identifier.ValueText,
                method => method.ToFullString(),
                StringComparer.Ordinal);
    }

    public static bool HasGuard(string methodText, ContractPosition position)
    {
        return position switch
        {
            ContractPosition.Precondition =>
                methodText.Contains("ContractKind.Requires", StringComparison.Ordinal),
            ContractPosition.Postcondition =>
                methodText.Contains("ContractKind.Ensures", StringComparison.Ordinal),
            ContractPosition.Obligation =>
                methodText.Contains("throw new InvalidOperationException", StringComparison.Ordinal)
                && methodText.Contains("Proof obligation", StringComparison.Ordinal),
            _ => throw new ArgumentOutOfRangeException(nameof(position))
        };
    }
}
