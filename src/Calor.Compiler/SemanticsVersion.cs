using Calor.Compiler.Diagnostics;

namespace Calor.Compiler;

/// <summary>
/// Defines the current semantics version supported by this compiler.
/// See docs/semantics/versioning.md for versioning specification.
/// </summary>
public static class SemanticsVersion
{
    /// <summary>Major version - breaking semantic changes.</summary>
    /// <remarks>
    /// Bumped 1 → 2 as the v0.14 nullability workstream precursor (task #14).
    /// Unblocks S5 severity flip: Calor0272/0273/0274 emit at Error when
    /// <c>SemanticsVersion.Major &gt;= 2</c> (or no <c>semver</c> declaration).
    /// Binder severity does not establish CLI rejection: BindingDiagnosticPolicy
    /// excludes these three codes from compilation diagnostics.
    /// See <c>docs/plans/v0.14-nullability-enforcement-scoping.md</c> D7/F-3
    /// and <c>docs/plans/v0.14-metadata-binding-scoping.md</c> F-7.
    /// </remarks>
    public const int Major = 2;

    /// <summary>Minor version - backward-compatible semantic additions.</summary>
    public const int Minor = 0;

    /// <summary>Patch version - clarifications and bug fixes.</summary>
    public const int Patch = 0;

    /// <summary>Full version object.</summary>
    public static readonly Version Current = new(Major, Minor, Patch);

    /// <summary>Version string for display.</summary>
    public static string VersionString => $"{Major}.{Minor}.{Patch}";

    /// <summary>
    /// Checks if a declared semantics version is compatible with this compiler.
    /// </summary>
    /// <remarks>
    /// Major must match exactly. A declared major <em>newer</em> than
    /// <see cref="Major"/> means this compiler is too old for the file; a declared
    /// major <em>older</em> than <see cref="Major"/> (e.g. <c>semver "1.0.0"</c> on
    /// the 2.x compiler) means the file was written against retired semantics and
    /// must be migrated — it is refused rather than silently reinterpreted
    /// (roadmap §3.3 decision 1, fail-closed). Same major
    /// with a higher declared minor is <see cref="VersionCompatibility.PossiblyIncompatible"/>.
    /// </remarks>
    /// <param name="declared">The version declared by a module.</param>
    /// <returns>The compatibility status.</returns>
    public static VersionCompatibility CheckCompatibility(Version declared)
    {
        if (declared.Major != Major)
            return VersionCompatibility.Incompatible;

        if (declared.Minor > Minor)
            return VersionCompatibility.PossiblyIncompatible;

        return VersionCompatibility.Compatible;
    }

    /// <summary>
    /// Migration pointer appended to the Calor0701 message when a module declares a
    /// major older than <see cref="Major"/>. Kept as a constant so tests and docs can
    /// pin the exact wording.
    /// </summary>
    public const string LegacyMajorMigrationHint =
        "Manually review and migrate the module to current semantics, then declare semver \"2.0.0\"; "
        + "changing the version alone is not a migration. Legacy Info mode is not supported. "
        + "Calor0272/0273/0274 are binder/editor diagnostics, not production CLI rejection gates; "
        + "other passes may still reject the program. "
        + "See " + MigrationGuidanceUrl + " (migration guidance) and "
        + "https://github.com/juanmicrosoft/calor/issues/1082 (planned nullability enforcement).";

    /// <summary>
    /// Section 8 ("Migration Guidance") of the versioning specification: the
    /// migration pointer carried by <see cref="LegacyMajorMigrationHint"/>.
    /// </summary>
    public const string MigrationGuidanceUrl =
        "https://github.com/juanmicrosoft/calor/blob/main/docs/semantics/versioning.md#8-migration-guidance";

    /// <summary>
    /// Validates a module's <c>semver "..."</c> declaration against this compiler and
    /// reports the outcome: Calor0702 (Error) when the text is not a
    /// <c>MAJOR.MINOR.PATCH</c> version, Calor0701 (Error) when the major does not
    /// match <see cref="Major"/> — with <see cref="LegacyMajorMigrationHint"/> when the
    /// declared major is older — and Calor0700 (Warning) when the declared minor is
    /// ahead of <see cref="Minor"/>. Called by the parser so every consumer of the
    /// parse (compile, LSP, self-check, MCP) sees the same verdict.
    /// </summary>
    /// <param name="diagnostics">The bag to report into.</param>
    /// <param name="span">The directive's span.</param>
    /// <param name="versionText">The text inside the string literal. It must be exactly
    /// <c>MAJOR.MINOR.PATCH</c> — three runs of ASCII digits separated by dots, with
    /// no sign, whitespace, or extra components; the text is deliberately not trimmed
    /// (<c>semver " 2.0.0 "</c> is malformed) so the accepted form has one spelling.</param>
    /// <returns><c>true</c> when the text parsed as a version (even if it was then
    /// refused), <c>false</c> when it was malformed.</returns>
    public static bool ReportDeclaredVersion(DiagnosticBag diagnostics, Parsing.TextSpan span, string? versionText)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);

        // Gate on the exact shape BEFORE Version.TryParse: TryParse tolerates a
        // leading sign and surrounding whitespace per component ("+2.0.0",
        // "2 . 0 . 0"), which must not be accepted as a declaration.
        if (versionText == null
            || !IsExactMajorMinorPatch(versionText)
            || !Version.TryParse(versionText, out var declared))
        {
            diagnostics.ReportError(span, DiagnosticCode.SemanticsVersionInvalidDeclaration,
                $"Invalid semantics-version declaration '{versionText ?? ""}': expected semver \"MAJOR.MINOR.PATCH\", "
                + $"e.g. semver \"{VersionString}\".");
            return false;
        }

        switch (CheckCompatibility(declared))
        {
            case VersionCompatibility.Incompatible when declared.Major < Major:
                diagnostics.ReportError(span, DiagnosticCode.SemanticsVersionIncompatible,
                    $"Module declares semantics version {versionText}, but this compiler implements "
                    + $"{VersionString} and refuses files written for an older major. "
                    + LegacyMajorMigrationHint);
                break;
            case VersionCompatibility.Incompatible:
                diagnostics.ReportError(span, DiagnosticCode.SemanticsVersionIncompatible,
                    $"Module requires semantics version {versionText}, but this compiler only supports "
                    + $"{VersionString}. Upgrade the compiler or lower the declared version.");
                break;
            case VersionCompatibility.PossiblyIncompatible:
                diagnostics.ReportWarning(span, DiagnosticCode.SemanticsVersionMismatch,
                    $"Module targets semantics version {versionText}, but this compiler supports "
                    + $"{VersionString}; the module may rely on semantics this compiler does not implement.");
                break;
        }

        return true;
    }

    /// <summary>
    /// True when <paramref name="text"/> is exactly <c>digits.digits.digits</c>
    /// (ASCII digits only; no sign, whitespace, or extra components).
    /// </summary>
    public static bool IsExactMajorMinorPatch(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parts = text.Split('.');
        return parts.Length == 3
            && parts.All(part => part.Length > 0 && part.All(char.IsAsciiDigit));
    }

    /// <summary>
    /// Checks if a declared semantics version string is compatible with this compiler.
    /// </summary>
    /// <param name="versionString">Version string in format "MAJOR.MINOR.PATCH".</param>
    /// <returns>The compatibility status, or null if the version string is invalid.</returns>
    public static VersionCompatibility? CheckCompatibility(string versionString)
    {
        if (Version.TryParse(versionString, out var declared))
        {
            return CheckCompatibility(declared);
        }
        return null;
    }

    /// <summary>
    /// v0.14 nullability §S5 severity gate for Calor0272 (NullableToNonNullableBinding),
    /// Calor0273 (NullableReturnFromNonNullable), and Calor0274
    /// (NullableArgumentToNonNullableParameter): the three checks emit
    /// <see cref="DiagnosticSeverity.Error"/> once the effective SemVer.Major is at
    /// or past 2, and <see cref="DiagnosticSeverity.Info"/> for a caller-supplied
    /// major below 2. The Info branch is a helper behavior, not a supported legacy
    /// compilation mode: the parser refuses older major declarations. Binder emit
    /// sites use the current compiler major, and BindingDiagnosticPolicy excludes
    /// these diagnostics from production compilation errors.
    /// </summary>
    /// <remarks>
    /// See <c>docs/plans/v0.14-nullability-enforcement-scoping.md</c> D7 / F-3
    /// for the gate design and <c>docs/plans/v0.14-metadata-binding-scoping.md</c>
    /// F-7 for the SemVer coupling.
    /// </remarks>
    /// <param name="effectiveMajor">The major supplied by the caller; this does not
    /// change version compatibility or enable compilation of older-major modules.</param>
    /// <returns><see cref="DiagnosticSeverity.Error"/> when <paramref name="effectiveMajor"/>
    /// is at least 2, otherwise <see cref="DiagnosticSeverity.Info"/>.</returns>
    public static DiagnosticSeverity NullabilitySeverityFor(int effectiveMajor)
        => effectiveMajor >= 2
            ? DiagnosticSeverity.Error
            : DiagnosticSeverity.Info;

    /// <summary>
    /// Convenience overload of <see cref="NullabilitySeverityFor(int)"/> that reads
    /// the current compiler's <see cref="Major"/>. The binder emit sites for
    /// Calor0272/0273/0274 route through this overload.
    /// </summary>
    /// <returns>The severity for nullability diagnostics under the current
    /// compiler <see cref="Major"/>.</returns>
    public static DiagnosticSeverity NullabilitySeverityFor()
        => NullabilitySeverityFor(Major);
}

/// <summary>
/// Represents the compatibility status between a declared semantics version
/// and the compiler's supported version.
/// </summary>
public enum VersionCompatibility
{
    /// <summary>
    /// The declared version is fully compatible with this compiler.
    /// </summary>
    Compatible,

    /// <summary>
    /// The declared version may use features not supported by this compiler.
    /// Emits diagnostic Calor0700 (Warning).
    /// </summary>
    PossiblyIncompatible,

    /// <summary>
    /// The declared version is incompatible with this compiler: its major differs
    /// from <see cref="SemanticsVersion.Major"/> in either direction.
    /// Emits diagnostic Calor0701 (Error).
    /// </summary>
    Incompatible
}

/// <summary>
/// The per-module edition marker (<c>edition &lt;year&gt; [opt-in ...]</c>): which
/// named set of accepted spellings and default-on hard errors a module is written
/// for. Design: <c>docs/design/0.32-edition-marker.md</c>; user documentation:
/// <c>docs/semantics/editions.md</c>. The marker is independent of
/// <see cref="SemanticsVersion"/>, which selects evaluation rules.
/// </summary>
/// <remarks>
/// A module without a marker is read as the first edition. No edition is declared
/// yet: the first one is named by the declaration record (#1846), and declaring it
/// adds its year to <see cref="DeclaredEditionYears"/>. Until then every marker is
/// Calor0706. No opt-in name exists; the first issue that ships an opt-in check adds
/// the name table, so every opt-in name is Calor0709.
/// </remarks>
public static class Editions
{
    /// <summary>The word that starts a marker line in a module body. Not a keyword.</summary>
    public const string MarkerWord = "edition";

    private static readonly IReadOnlyList<int> DeclaredEditionYears = Array.Empty<int>();

    private static readonly AsyncLocal<IReadOnlyList<int>?> TestDeclaredEditions = new();

    /// <summary>The editions this compiler accepts in a marker, by year.</summary>
    public static IReadOnlyList<int> Declared => TestDeclaredEditions.Value ?? DeclaredEditionYears;

    /// <summary>
    /// Test hook: treats <paramref name="years"/> as the declared editions for the
    /// current asynchronous flow until the returned scope is disposed. It exists so
    /// the mechanism can be tested before an edition is declared; it does not
    /// declare one.
    /// </summary>
    internal static IDisposable DeclareForTesting(params int[] years)
    {
        var previous = TestDeclaredEditions.Value;
        TestDeclaredEditions.Value = years.ToArray();
        return new Scope(() => TestDeclaredEditions.Value = previous);
    }

    /// <summary>
    /// Validates a well-formed marker and reports Calor0706 for an edition this
    /// compiler does not know, and Calor0709 for each unknown or repeated opt-in.
    /// Called by the parser so every consumer of the parse reports one verdict.
    /// </summary>
    internal static void ReportDeclaredEdition(
        DiagnosticBag diagnostics,
        Parsing.TextSpan editionSpan,
        int edition,
        IReadOnlyList<(string Name, Parsing.TextSpan Span)> optIns)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        var declared = Declared;
        if (!declared.Contains(edition))
        {
            var known = declared.Count == 0
                ? "No edition has been declared yet; omit the line, and the module is read as the first edition."
                : $"Known editions: {string.Join(", ", declared)}.";
            diagnostics.ReportError(editionSpan, DiagnosticCode.EditionUnknown,
                $"Unknown edition '{edition}'. {known}");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, span) in optIns)
        {
            diagnostics.ReportError(span, DiagnosticCode.EditionOptInInvalid, seen.Add(name)
                ? $"Unknown edition opt-in '{name}'. This compiler defines no opt-in names."
                : $"Edition opt-in '{name}' is repeated; name each opt-in at most once.");
        }
    }

    private sealed class Scope(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;

        public void Dispose()
        {
            _dispose?.Invoke();
            _dispose = null;
        }
    }
}
