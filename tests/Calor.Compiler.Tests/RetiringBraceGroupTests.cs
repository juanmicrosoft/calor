using Calor.Compiler.Diagnostics;
using Calor.Compiler.Formatting;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// 0.32 window row for #1794 option 2 (#1793): the class A brace sections and the class C
/// inert groups still compile, each with one Calor0127 warning. The replacement is the form
/// without the group, which generates the same C#. Class B (<c>proof{...}</c>,
/// <c>assume{...}</c>) is unchanged.
/// </summary>
public class RetiringBraceGroupTests
{
    // Each pair keeps the line count, so the #line directives in generated C# agree.
    public static TheoryData<string, string, string> Pairs => new()
    {
        {
            "in section",
            "module M\n  func F public () → int\n    in{int:x}\n    !\n    return x\n",
            "module M\n  func F public (int:x) → int\n\n    !\n    return x\n"
        },
        {
            "out section",
            "module M\n  func F public ()\n    out{int}\n    !\n    return 1\n",
            "module M\n  func F public () → int\n\n    !\n    return 1\n"
        },
        {
            "braced where",
            "module M\n  class C<T> public\n    where{T:IDisposable}\n    field T?:_v private\n",
            "module M\n  class C<T> public\n    where T : IDisposable\n    field T?:_v private\n"
        },
        {
            "empty if group",
            "module M\n  func F public (int:x) → int\n    !\n    if{} x > 0\n      return 1\n    return 2\n",
            "module M\n  func F public (int:x) → int\n    !\n    if x > 0\n      return 1\n    return 2\n"
        },
        {
            "empty match group",
            "module M\n  func F public (int:x) → int\n    !\n    return match{} x\n      case 0 → 1\n      case _ → 2\n",
            "module M\n  func F public (int:x) → int\n    !\n    return match x\n      case 0 → 1\n      case _ → 2\n"
        },
        {
            "function end group",
            "module M\n  func F public () → int\n    !\n    return 1\n  {f}\n  func G public () → int\n    !\n    return 2\n",
            "module M\n  func F public () → int\n    !\n    return 1\n\n  func G public () → int\n    !\n    return 2\n"
        },
        {
            "class end group",
            "module M\n  class C public\n    field int:_x private\n  {c}\n  func F public () → int\n    !\n    return 1\n",
            "module M\n  class C public\n    field int:_x private\n\n  func F public () → int\n    !\n    return 1\n"
        },
        {
            "if end group",
            "module M\n  func F public (int:x) → int\n    !\n    if x > 0\n      return 1\n    {i}\n    return 2\n",
            "module M\n  func F public (int:x) → int\n    !\n    if x > 0\n      return 1\n\n    return 2\n"
        },
    };

    [Theory]
    [MemberData(nameof(Pairs))]
    public void OldForm_WarnsOnce_AndGeneratesTheSameCSharpAsTheReplacement(string form, string oldForm, string newForm)
    {
        var oldResult = Program.Compile(oldForm, "m.calr");
        var newResult = Program.Compile(newForm, "m.calr");

        Assert.False(oldResult.HasErrors, form + "\n" + string.Join("\n", oldResult.Diagnostics));
        Assert.False(newResult.HasErrors, form + "\n" + string.Join("\n", newResult.Diagnostics));
        var warning = Assert.Single(oldResult.Diagnostics, d => d.Code == DiagnosticCode.RetiringBraceGroup);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.DoesNotContain(newResult.Diagnostics, d => d.Code == DiagnosticCode.RetiringBraceGroup);
        Assert.Equal(newResult.GeneratedCode, oldResult.GeneratedCode);
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public void CalorFormatter_LeavesEachFormUnchanged(string form, string oldForm, string newForm)
    {
        var formatter = new CalorFormatter();
        foreach (var source in new[] { oldForm, newForm })
        {
            var result = formatter.FormatSource(source, "m.calr");
            Assert.True(result.Success, form + "\n" + string.Join("\n", result.Errors));
            Assert.Equal(source, result.Formatted);
        }
    }

    [Fact]
    public void ClassB_AndGroupsAlreadyRejected_ReportNoCalor0127()
    {
        var classB = Program.Compile(
            "module M\n  assume{env} \"pool initialized\"\n  func F public (int:x) → int\n    !\n    proof{\"same\"} x == x\n    return x\n",
            "m.calr");
        Assert.False(classB.HasErrors, string.Join("\n", classB.Diagnostics));
        Assert.DoesNotContain(classB.Diagnostics, d => d.Code == DiagnosticCode.RetiringBraceGroup);

        var contentGroup = Program.Compile(
            "module M\n  func F public (int:x) → int\n    !\n    if{i1} x > 0\n      return 1\n    return 2\n",
            "m.calr");
        Assert.True(contentGroup.HasErrors);
        Assert.DoesNotContain(contentGroup.Diagnostics, d => d.Code == DiagnosticCode.RetiringBraceGroup);
    }
}
