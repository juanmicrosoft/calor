// Arm-shared held-out tests (never shown to the agent under test).
// Binds to the pinned public surface through the harness-provided TestShim
// (per-arm, fixed, not agent-editable): <Name>Language.GetTranslation /
// SetOverride / Translate / RemoveOverride / CountOverrides.
using Xunit;

namespace MessageOverrides.HeldOut;

public sealed class MessageOverridesHeldOutTests : IDisposable
{
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), $"overrides-{Guid.NewGuid():N}.txt");

    public void Dispose()
    {
        if (File.Exists(_path)) File.Delete(_path);
    }

    // --- Existing behavior must be preserved ---

    [Fact]
    public void GetTranslation_Unchanged()
    {
        Assert.Equal("'{PropertyName}' is geen geldig email adres.", TestShim.GetTranslation("Dutch", "EmailValidator"));
        Assert.Null(TestShim.GetTranslation("Dutch", "NoSuchValidator"));
        Assert.Null(TestShim.GetTranslation("Dutch", null));
    }

    // --- Translate without overrides ---

    [Fact]
    public void Translate_MissingFile_FallsBackToTable()
    {
        Assert.Equal("Pole '{PropertyName}' nie może być puste.", TestShim.Translate("Polish", _path, "NotNullValidator"));
    }

    [Fact]
    public void Translate_MissingFile_DoesNotCreateIt()
    {
        TestShim.Translate("Polish", _path, "NotNullValidator");
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void Translate_UnknownKeyWithoutOverride_ReturnsNull()
    {
        TestShim.SetOverride("Danish", _path, "EmailValidator", "x");
        Assert.Null(TestShim.Translate("Danish", _path, "NoSuchValidator"));
    }

    // --- SetOverride ---

    [Fact]
    public void SetOverride_WritesOneLine()
    {
        TestShim.SetOverride("Swedish", _path, "EmailValidator", "Fel adress");
        Assert.Equal("sv\tEmailValidator\tFel adress\n", File.ReadAllText(_path));
    }

    [Fact]
    public void SetOverride_AppendsAcrossLanguages()
    {
        TestShim.SetOverride("Dutch", _path, "A", "1");
        TestShim.SetOverride("Portuguese", _path, "B", "2");
        Assert.Equal("nl\tA\t1\npt\tB\t2\n", File.ReadAllText(_path));
    }

    // --- Translate with overrides ---

    [Fact]
    public void Translate_ReturnsOverride()
    {
        TestShim.SetOverride("Portuguese", _path, "NotEmptyValidator", "Obrigatório");
        Assert.Equal("Obrigatório", TestShim.Translate("Portuguese", _path, "NotEmptyValidator"));
    }

    [Fact]
    public void Translate_LastOverrideWins()
    {
        TestShim.SetOverride("Dutch", _path, "EmailValidator", "1");
        TestShim.SetOverride("Dutch", _path, "EmailValidator", "2");
        TestShim.SetOverride("Dutch", _path, "EmailValidator", "3");
        Assert.Equal("3", TestShim.Translate("Dutch", _path, "EmailValidator"));
    }

    [Fact]
    public void Translate_OverrideIsPerCulture()
    {
        TestShim.SetOverride("Danish", _path, "NotEmptyValidator", "dansk");
        Assert.Equal("'{PropertyName}' mag niet leeg zijn.", TestShim.Translate("Dutch", _path, "NotEmptyValidator"));
        Assert.Equal("dansk", TestShim.Translate("Danish", _path, "NotEmptyValidator"));
    }

    [Fact]
    public void Translate_OverrideOfKeyNotInTable()
    {
        TestShim.SetOverride("Polish", _path, "CustomRule", "Własna reguła");
        Assert.Equal("Własna reguła", TestShim.Translate("Polish", _path, "CustomRule"));
    }

    [Fact]
    public void Translate_MessageContainingTabs_SplitsAtFirstTwoTabs()
    {
        TestShim.SetOverride("Swedish", _path, "EmailValidator", "a\tb\tc");
        Assert.Equal("a\tb\tc", TestShim.Translate("Swedish", _path, "EmailValidator"));
    }

    [Fact]
    public void Translate_KeyThatPrefixesAnotherKey_NoCollision()
    {
        TestShim.SetOverride("Danish", _path, "Email", "short");
        Assert.Equal("short", TestShim.Translate("Danish", _path, "Email"));
        Assert.Equal(
            "'{PropertyName}' skal være mellem {MinLength} og {MaxLength} tegn. Du har indtastet {TotalLength} tegn.",
            TestShim.Translate("Danish", _path, "LengthValidator"));
        Assert.NotEqual("short", TestShim.Translate("Danish", _path, "EmailValidator"));
    }

    [Fact]
    public void Translate_EmptyOverride_IsReturnedNotTheTable()
    {
        TestShim.SetOverride("Dutch", _path, "EmailValidator", "");
        Assert.Equal(string.Empty, TestShim.Translate("Dutch", _path, "EmailValidator"));
    }

    // --- RemoveOverride ---

    [Fact]
    public void RemoveOverride_RevertsToTable_KeepsOtherLinesInOrder()
    {
        TestShim.SetOverride("Dutch", _path, "EmailValidator", "1");
        TestShim.SetOverride("Danish", _path, "EmailValidator", "2");
        TestShim.SetOverride("Dutch", _path, "NotEmptyValidator", "3");
        TestShim.SetOverride("Dutch", _path, "EmailValidator", "4");
        TestShim.RemoveOverride("Dutch", _path, "EmailValidator");
        Assert.Equal("da\tEmailValidator\t2\nnl\tNotEmptyValidator\t3\n", File.ReadAllText(_path));
        Assert.Equal("'{PropertyName}' is geen geldig email adres.", TestShim.Translate("Dutch", _path, "EmailValidator"));
    }

    [Fact]
    public void RemoveOverride_MissingFile_DoesNotCreateIt()
    {
        TestShim.RemoveOverride("Polish", _path, "EmailValidator");
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void RemoveOverride_ThenSet_AppendsAgain()
    {
        TestShim.SetOverride("Swedish", _path, "A", "1");
        TestShim.RemoveOverride("Swedish", _path, "A");
        TestShim.SetOverride("Swedish", _path, "A", "2");
        Assert.Equal("sv\tA\t2\n", File.ReadAllText(_path));
    }

    // --- CountOverrides ---

    [Fact]
    public void CountOverrides_MissingFile_Zero()
    {
        Assert.Equal(0, TestShim.CountOverrides("Portuguese", _path));
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void CountOverrides_DistinctKeys_ThisCultureOnly()
    {
        TestShim.SetOverride("Portuguese", _path, "A", "1");
        TestShim.SetOverride("Portuguese", _path, "A", "2");
        TestShim.SetOverride("Polish", _path, "B", "3");
        TestShim.SetOverride("Portuguese", _path, "C", "4");
        Assert.Equal(2, TestShim.CountOverrides("Portuguese", _path));
        Assert.Equal(1, TestShim.CountOverrides("Polish", _path));
        Assert.Equal(0, TestShim.CountOverrides("Danish", _path));
    }
}
