// Arm-shared held-out tests (never shown to the agent under test).
// Binds to the pinned public surface through the harness-provided TestShim
// (per-arm, fixed, not agent-editable): <Name>Language.GetTranslation.
using Xunit;

namespace LegacyKeys.HeldOut;

public sealed class LegacyMessageKeysHeldOutTests
{
    private static readonly string[] Languages = { "English", "French", "German", "Spanish", "Italian" };

    private static readonly (string Legacy, string Current)[] LegacyKeys =
    {
        ("email_error", "EmailValidator"),
        ("greaterthanorequal_error", "GreaterThanOrEqualValidator"),
        ("greaterthan_error", "GreaterThanValidator"),
        ("length_error", "LengthValidator"),
        ("lessthanorequal_error", "LessThanOrEqualValidator"),
        ("lessthan_error", "LessThanValidator"),
        ("notempty_error", "NotEmptyValidator"),
        ("notequal_error", "NotEqualValidator"),
        ("notnull_error", "NotNullValidator"),
        ("predicate_error", "PredicateValidator"),
        ("regex_error", "RegularExpressionValidator"),
        ("equal_error", "EqualValidator"),
        ("exact_length_error", "ExactLengthValidator"),
        ("inclusivebetween_error", "InclusiveBetweenValidator"),
        ("exclusivebetween_error", "ExclusiveBetweenValidator"),
    };

    // --- Existing behavior must be preserved ---

    [Fact]
    public void CurrentKey_English_Unchanged()
    {
        Assert.Equal("'{PropertyName}' is not a valid email address.", TestShim.Translate("English", "EmailValidator"));
    }

    [Fact]
    public void CurrentKey_French_Unchanged()
    {
        Assert.Equal("'{PropertyName}' ne doit pas être vide.", TestShim.Translate("French", "NotEmptyValidator"));
    }

    [Fact]
    public void SimpleKey_Unchanged()
    {
        Assert.Equal("'{PropertyName}' must be between {MinLength} and {MaxLength} characters.",
            TestShim.Translate("English", "Length_Simple"));
    }

    [Fact]
    public void UnknownKey_ReturnsNull_InEveryLanguage()
    {
        foreach (var language in Languages)
        {
            Assert.Null(TestShim.Translate(language, "NoSuchValidator"));
        }
    }

    [Fact]
    public void NullKey_ReturnsNull_InEveryLanguage()
    {
        foreach (var language in Languages)
        {
            Assert.Null(TestShim.Translate(language, null));
        }
    }

    // --- Legacy keys ---

    [Fact]
    public void LegacyKey_English()
    {
        Assert.Equal("'{PropertyName}' is not a valid email address.", TestShim.Translate("English", "email_error"));
    }

    [Fact]
    public void LegacyKey_French()
    {
        Assert.Equal("'{PropertyName}' n'a pas le bon format.", TestShim.Translate("French", "regex_error"));
    }

    [Fact]
    public void LegacyKey_German()
    {
        Assert.Equal("'{PropertyName}' darf kein Nullwert sein.", TestShim.Translate("German", "notnull_error"));
    }

    [Fact]
    public void LegacyKey_Spanish()
    {
        Assert.Equal(
            "'{PropertyName}' debe tener una longitud de {MaxLength} caracteres. Actualmente tiene {TotalLength} caracteres.",
            TestShim.Translate("Spanish", "exact_length_error"));
    }

    [Fact]
    public void LegacyKey_Italian()
    {
        Assert.Equal("'{PropertyName}' deve essere compreso tra {From} e {To}. Hai inserito {PropertyValue}.",
            TestShim.Translate("Italian", "inclusivebetween_error"));
    }

    [Fact]
    public void LegacyKey_GreaterThanIsNotGreaterThanOrEqual()
    {
        Assert.Equal("'{PropertyName}' deve essere maggiore di '{ComparisonValue}'.",
            TestShim.Translate("Italian", "greaterthan_error"));
    }

    [Fact]
    public void EveryLegacyKey_MatchesItsCurrentKey_InEveryLanguage()
    {
        foreach (var language in Languages)
        {
            foreach (var (legacy, current) in LegacyKeys)
            {
                var expected = TestShim.Translate(language, current);
                Assert.NotNull(expected);
                Assert.Equal(expected, TestShim.Translate(language, legacy));
            }
        }
    }

    [Fact]
    public void LegacyKeys_AreCaseSensitive()
    {
        Assert.Null(TestShim.Translate("English", "EMAIL_ERROR"));
        Assert.Null(TestShim.Translate("German", "NotNull_Error"));
    }

    [Fact]
    public void LegacyKeys_MatchExactly_NoTrimming()
    {
        Assert.Null(TestShim.Translate("Spanish", " email_error"));
        Assert.Null(TestShim.Translate("Spanish", "email_error "));
    }

    [Fact]
    public void UnlistedLegacyStyleKey_ReturnsNull()
    {
        Assert.Null(TestShim.Translate("French", "creditcard_error"));
        Assert.Null(TestShim.Translate("French", "_error"));
    }
}
