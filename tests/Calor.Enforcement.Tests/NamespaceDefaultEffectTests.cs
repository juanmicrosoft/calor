using Calor.Compiler.Diagnostics;
using Calor.Compiler.Effects;
using Xunit;

namespace Calor.Enforcement.Tests;

/// <summary>
/// #1731, sixth group: <c>System.Reflection</c>, <c>System.Threading</c> and
/// <c>System.Threading.Tasks</c> used to default to an empty effect list, so a member of those
/// namespaces with no manifest entry of its own read as pure (a pure function could return
/// <c>Assembly.LoadFrom(path)</c>). The default is now <c>unknown</c>. The members the samples and
/// the corpus call have exact entries; reflection members that can load assemblies, raise
/// <c>AssemblyResolve</c> or dispatch to an override are named <c>unknown</c> explicitly.
/// </summary>
public class NamespaceDefaultEffectTests
{
    private static EffectResolution Resolve(
        string type, string member, EffectMemberKind kind = EffectMemberKind.Method, params string[] parameters)
    {
        var resolver = new EffectResolver();
        resolver.Initialize();
        return resolver.Resolve(EffectResolverKey.FromStrings(type, member, parameters, kind));
    }

    [Theory]
    [InlineData("System.Reflection.FieldInfo", "GetValue", EffectMemberKind.Method)]
    [InlineData("System.Reflection.PropertyInfo", "SetValue", EffectMemberKind.Method)]
    [InlineData("System.Reflection.ConstructorInfo", "Invoke", EffectMemberKind.Method)]
    [InlineData("System.Threading.SemaphoreSlim", "Wait", EffectMemberKind.Method)]
    [InlineData("System.Threading.Timer", "Change", EffectMemberKind.Method)]
    [InlineData("System.Threading.Tasks.Parallel", "For", EffectMemberKind.Method)]
    [InlineData("System.Threading.Tasks.TaskCompletionSource", "SetResult", EffectMemberKind.Method)]
    [InlineData("System.Threading.SemaphoreSlim", "CurrentCount", EffectMemberKind.Getter)]
    [InlineData("System.Threading.SemaphoreSlim", ".ctor", EffectMemberKind.Constructor)]
    public void UnlistedMember_FallsToUnknownNamespaceDefault(string type, string member, EffectMemberKind kind)
    {
        var resolution = Resolve(type, member, kind);

        Assert.True(resolution.Effects.IsUnknown, $"{type}.{member}: {resolution.Effects}");
    }

    [Theory]
    [InlineData("System.Reflection.Assembly", "LoadFrom", EffectMemberKind.Method)]
    [InlineData("System.Reflection.Assembly", "GetTypes", EffectMemberKind.Method)]
    [InlineData("System.Reflection.Assembly", "GetName", EffectMemberKind.Method)]
    [InlineData("System.Reflection.Assembly", "ExportedTypes", EffectMemberKind.Getter)]
    [InlineData("System.Reflection.MethodInfo", "GetParameters", EffectMemberKind.Method)]
    [InlineData("System.Reflection.MethodInfo", "IsDefined", EffectMemberKind.Method)]
    [InlineData("System.Reflection.MethodInfo", "Name", EffectMemberKind.Getter)]
    [InlineData("System.Reflection.ParameterInfo", "ParameterType", EffectMemberKind.Getter)]
    [InlineData("System.Threading.CancellationToken", "Register", EffectMemberKind.Method)]
    [InlineData("System.Threading.Tasks.ValueTask`1", "Result", EffectMemberKind.Getter)]
    [InlineData("System.Threading.Tasks.ValueTask`1", "AsTask", EffectMemberKind.Method)]
    public void UserReachableMember_IsNamedUnknown(string type, string member, EffectMemberKind kind)
    {
        var resolution = Resolve(type, member, kind);

        // A manifest "unknown" is a definitive answer, not a missing entry.
        Assert.Equal(EffectResolutionStatus.Resolved, resolution.Status);
        Assert.True(resolution.Effects.IsUnknown);
    }

    [Theory]
    [InlineData("System.Reflection.AssemblyName", "Name", EffectMemberKind.Getter, "")]
    [InlineData("System.Reflection.TargetInvocationException", "InnerException", EffectMemberKind.Getter, "")]
    [InlineData("System.Threading.CancellationToken", "IsCancellationRequested", EffectMemberKind.Getter, "")]
    [InlineData("System.Threading.CancellationToken", "None", EffectMemberKind.Getter, "")]
    [InlineData("System.Threading.CancellationToken", "ThrowIfCancellationRequested", EffectMemberKind.Method, "throw")]
    [InlineData("System.Threading.Interlocked", "Increment", EffectMemberKind.Method, "mut")]
    [InlineData("System.Threading.Interlocked", "CompareExchange", EffectMemberKind.Method, "mut")]
    [InlineData("System.Threading.Volatile", "Read", EffectMemberKind.Method, "")]
    [InlineData("System.Threading.Volatile", "Write", EffectMemberKind.Method, "mut")]
    [InlineData("System.Threading.Monitor", "Enter", EffectMemberKind.Method, "mut")]
    [InlineData("System.Threading.Tasks.Task", "CompletedTask", EffectMemberKind.Getter, "")]
    [InlineData("System.Threading.Tasks.Task", "Delay", EffectMemberKind.Method, "")]
    [InlineData("System.Threading.Tasks.ValueTask`1", "ConfigureAwait", EffectMemberKind.Method, "")]
    [InlineData("System.Threading.Tasks.ValueTask`1", ".ctor", EffectMemberKind.Constructor, "")]
    public void ExactEntry_HasItsOwnRow(string type, string member, EffectMemberKind kind, string row)
    {
        var resolution = Resolve(type, member, kind);

        var expected = row.Length == 0 ? EffectSet.Empty : EffectSet.From(row);
        Assert.Equal(expected, resolution.Effects);
    }

    [Fact]
    public void AssemblyLoadFrom_InPureFunction_IsForbiddenUnknown()
    {
        var result = TestHarness.Compile("""
            module LoadProbe
              func Load public (string:path) → System.Reflection.Assembly
                !
                return System.Reflection.Assembly.LoadFrom(path)
            """);

        var forbidden = Assert.Single(result.Diagnostics, d => d.Code == DiagnosticCode.ForbiddenEffect);
        Assert.Contains("'Load' uses effect 'unknown'", forbidden.Message);
    }

    // The static ThrowIf* helpers throw; through their types' pure default they used to
    // read pure, laundering the 'throw' a throw statement is charged (point 6 of #1805).
    [Theory]
    [InlineData("System.ArgumentNullException", "ThrowIfNull")]
    [InlineData("System.ArgumentException", "ThrowIfNullOrEmpty")]
    [InlineData("System.ArgumentOutOfRangeException", "ThrowIfNegative")]
    [InlineData("System.ObjectDisposedException", "ThrowIf")]
    public void ExceptionThrowHelpers_AreThrow(string type, string member)
    {
        var resolution = Resolve(type, member);

        Assert.Equal("throw", resolution.Effects.ToDisplayString());
    }

    [Fact]
    public void ThrowIfNull_InPureFunction_IsForbiddenThrow()
    {
        const string source = """
            module ThrowProbe
              func Require public (string?:value) → void
                ROW
                System.ArgumentNullException.ThrowIfNull(value)
            """;

        var pure = TestHarness.Compile(source.Replace("ROW", "!"));
        var forbidden = Assert.Single(pure.Diagnostics, d => d.Code == DiagnosticCode.ForbiddenEffect);
        Assert.Contains("'Require' uses effect 'throw'", forbidden.Message);
        TestHarness.AssertNoDiagnostic(TestHarness.Compile(source.Replace("ROW", "! throw")).Diagnostics,
            DiagnosticCode.ForbiddenEffect);
    }

    // CancellationTokenSource.Cancel runs the token's registered callbacks synchronously,
    // so it is unknown (point 6 of #1805). Reading the source stays pure.
    [Fact]
    public void CancellationSourceCancel_InPureFunction_IsForbiddenUnknown()
    {
        var result = TestHarness.Compile("""
            module CancelProbe
              func Stop public (System.Threading.CancellationTokenSource:source) → void
                !
                source.Cancel()
              func Requested public (System.Threading.CancellationTokenSource:source) → bool
                !
                return source.IsCancellationRequested
            """);

        var forbidden = Assert.Single(result.Diagnostics, d => d.Code == DiagnosticCode.ForbiddenEffect);
        Assert.Contains("'Stop' uses effect 'unknown'", forbidden.Message);
    }

    [Fact]
    public void CancellationSourceCancel_IsAllowedUnderAnUnknownRow()
    {
        var result = TestHarness.Compile("""
            module CancelProbe
              func Stop public (System.Threading.CancellationTokenSource:source) → void
                ! unknown
                source.Cancel()
            """);

        TestHarness.AssertNoDiagnostic(result.Diagnostics, DiagnosticCode.ForbiddenEffect);
    }

    [Fact]
    public void AssemblyLoadFrom_IsAllowedUnderAnUnknownRow()
    {
        var result = TestHarness.Compile("""
            module LoadProbe
              func Load public (string:path) → System.Reflection.Assembly
                ! unknown
                return System.Reflection.Assembly.LoadFrom(path)
            """);

        TestHarness.AssertNoDiagnostic(result.Diagnostics, DiagnosticCode.ForbiddenEffect);
    }

    [Fact]
    public void PureExactMembers_StayAcceptedInPureFunction()
    {
        var result = TestHarness.Compile("""
            module PureProbe
              func Name public (System.Reflection.AssemblyName:name) → string?
                !
                return name.Name
              func Cancelled public (System.Threading.CancellationToken:token) → bool
                !
                return token.IsCancellationRequested
              func Done public () → System.Threading.Tasks.Task
                !
                return System.Threading.Tasks.Task.CompletedTask
            """);

        Assert.False(result.HasErrors,
            string.Join("\n", result.Diagnostics.Errors.Select(d => $"{d.Code}: {d.Message}")));
        TestHarness.AssertNoDiagnostic(result.Diagnostics, DiagnosticCode.ForbiddenEffect);
    }

    [Fact]
    public void InterlockedIncrement_ChargesMut()
    {
        const string source = """
            module CountProbe
              func Next public (int[]:counter) → int
                ROW
                return System.Threading.Interlocked.Increment(ref counter[0])
            """;

        var pure = TestHarness.Compile(source.Replace("ROW", "!", StringComparison.Ordinal));
        var forbidden = Assert.Single(pure.Diagnostics, d => d.Code == DiagnosticCode.ForbiddenEffect);
        Assert.Contains("'Next' uses effect 'mut'", forbidden.Message);

        var declared = TestHarness.Compile(source.Replace("ROW", "! mut", StringComparison.Ordinal));
        TestHarness.AssertNoDiagnostic(declared.Diagnostics, DiagnosticCode.ForbiddenEffect);
    }
}
