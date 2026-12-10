using Calor.Compiler.Diagnostics;
using Xunit;

namespace Calor.Enforcement.Tests;

/// <summary>
/// #1731 — a caller of an <c>extern</c> method is charged the row that method declares.
///
/// <para>An <c>extern</c> method has no body, so its inferred effects are empty. The parser
/// requires its row (<c>Calor0124</c>), but <c>EffectEnforcementPass</c> registered a declared row
/// as the callee's summary only for abstract and interface methods. A pure caller of an
/// <c>extern ... ! fs:w</c> therefore compiled. The row cannot be checked against native code; it
/// is the declaration's own statement, and it is all a caller can be charged.</para>
/// </summary>
public class ExternMethodEffectRowTests
{
    private static Calor.Compiler.CompilationResult Compile(string source) =>
        TestHarness.CompileWithEffects(source);

    private static void AssertCharged(
        Calor.Compiler.CompilationResult result, string function, string effect) =>
        Assert.Contains(result.Diagnostics.Errors, d =>
            d.Code == DiagnosticCode.ForbiddenEffect
            && d.Message.Contains($"Function '{function}' uses effect '{effect}'", StringComparison.Ordinal));

    /// <summary>The probe from #1731: it compiled on 0.31.0.</summary>
    [Fact]
    public void APureCallerOfAStaticExternThatDeclaresAnEffectIsRejected()
    {
        var result = Compile("""
            module ExternProbe ExternProbe block
              class Native
                func WriteAndExit public static extern (string:path) → int
                  ! fs:w
                func Run public static (string:path) → int
                  !
                  return Native.WriteAndExit(path)
            """);

        AssertCharged(result, "Run", "fs:w");
        Assert.Single(result.Diagnostics.Errors);
    }

    [Fact]
    public void ACallerThatDeclaresTheExternRowCompiles()
    {
        var result = Compile("""
            module ExternProbe ExternProbe block
              class Native
                func WriteAndExit public static extern (string:path) → int
                  ! fs:w
                func Run public static (string:path) → int
                  ! fs:w
                  return Native.WriteAndExit(path)
            """);

        Assert.Empty(result.Diagnostics.Errors);
    }

    [Fact]
    public void APureExternCalledFromAPureFunctionCompiles()
    {
        var result = Compile("""
            module ExternProbe ExternProbe block
              class Native
                func GetPid public static extern () → int
                  !
                func Run public static () → int
                  !
                  return Native.GetPid()
            """);

        Assert.Empty(result.Diagnostics.Errors);
    }

    [Fact]
    public void AnInstanceExternChargesEveryCaller()
    {
        var result = Compile("""
            module ExternProbe ExternProbe block
              class Native
                func Write public extern (string:path) → int
                  ! fs:w
                func ThroughThis public (string:path) → int
                  !
                  return this.Write(path)
                func Unqualified public (string:path) → int
                  !
                  return Write(path)
              class Other
                func ThroughReceiver public (Native:native, string:path) → int
                  !
                  return native.Write(path)
            """);

        AssertCharged(result, "ThroughThis", "fs:w");
        AssertCharged(result, "Unqualified", "fs:w");
        AssertCharged(result, "ThroughReceiver", "fs:w");
        Assert.Equal(3, result.Diagnostics.Errors.Count());
    }

    /// <summary>A private <c>extern</c> still writes its own row; nothing is inferred for it.</summary>
    [Fact]
    public void APrivateExternChargesItsCaller()
    {
        var result = Compile("""
            module ExternProbe ExternProbe block
              class Native
                func Write private static extern (string:path) → int
                  ! fs:w
                func Run public static (string:path) → int
                  !
                  return Native.Write(path)
            """);

        AssertCharged(result, "Run", "fs:w");
        Assert.Single(result.Diagnostics.Errors);
    }

    /// <summary>The charge travels through a helper whose row is inferred.</summary>
    [Fact]
    public void TheExternRowReachesAPublicCallerThroughAnInferredHelper()
    {
        var result = Compile("""
            module ExternProbe ExternProbe block
              class Native
                func Write public static extern (string:path) → int
                  ! fs:w
                func Helper private static (string:path) → int
                  return Native.Write(path)
                func Run public static (string:path) → int
                  !
                  return Native.Helper(path)
            """);

        AssertCharged(result, "Run", "fs:w");
        Assert.Single(result.Diagnostics.Errors);
    }

    /// <summary>A contract header sends the method down the pass's other declared-row path.</summary>
    [Fact]
    public void AnExternWithARefinedParameterChargesItsCaller()
    {
        var result = Compile("""
            module ExternProbe ExternProbe block
              class Native
                func Write public static extern (int:descriptor | (# >= 0)) → int
                  ! fs:w
                func Run public static (int:descriptor | (# >= 0)) → int
                  !
                  return Native.Write(descriptor)
            """);

        AssertCharged(result, "Run", "fs:w");
    }

    [Fact]
    public void AnExternThatDeclaresUnknownChargesItsCallerUnknown()
    {
        var result = Compile("""
            module ExternProbe ExternProbe block
              class Native
                func Call public static extern () → int
                  ! unknown
                func Run public static () → int
                  !
                  return Native.Call()
            """);

        AssertCharged(result, "Run", "unknown");
    }

    /// <summary>
    /// Calling a static method may run its type's static constructor. A static <c>extern</c> is
    /// charged that trigger as well as its declared row: using the row alone would drop the
    /// <c>cw</c> below, which 0.31.0 reported.
    /// </summary>
    [Fact]
    public void AStaticExternStillCarriesItsTypesStaticConstructor()
    {
        var result = Compile("""
            module ExternProbe ExternProbe block
              class Native
                ctor static ()
                  ! cw
                  System.Console.WriteLine("init")
                func GetPid public static extern () → int
                  !
              class User
                func Run public static () → int
                  !
                  return Native.GetPid()
            """);

        AssertCharged(result, "GetPid", "cw");
        AssertCharged(result, "Run", "cw");
    }

    /// <summary>Control: abstract methods were charged before this change and still are.</summary>
    [Fact]
    public void Control_APureCallerOfAnAbstractMethodThatDeclaresAnEffectIsRejected()
    {
        var result = Compile("""
            module AbstractControl AbstractControl block
              class Writer abstract
                func Write public abstract (string:path) → int
                  ! fs:w
                func Run public (string:path) → int
                  !
                  return this.Write(path)
            """);

        AssertCharged(result, "Run", "fs:w");
        Assert.Single(result.Diagnostics.Errors);
    }

    [Fact]
    public void Control_ACallerThatDeclaresTheAbstractRowCompiles()
    {
        var result = Compile("""
            module AbstractControl AbstractControl block
              class Writer abstract
                func Write public abstract (string:path) → int
                  ! fs:w
                func Run public (string:path) → int
                  ! fs:w
                  return this.Write(path)
            """);

        Assert.Empty(result.Diagnostics.Errors);
    }
}
