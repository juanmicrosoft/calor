using System.Security.Cryptography;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Verification;

namespace Calor.Compiler.Reporting;

public sealed record ProofInput(string Path, string LogicalPath, string Sha256,
    string Stratum, string Layer, string Project);

public sealed record ProofTrustRoots(string State, IReadOnlyList<string> ReasonCodes, string? Classification = null,
    string? Base = null, string? Head = null, IReadOnlyList<string>? LockedPaths = null);
public sealed record ProofManifest(string Path, string Layer, string Sha256);
public sealed record ProofDiagnostic(string Code, string Severity, string Message, int Start);
public sealed record ProofDeclaration(string Id, string Kind, string Name, int Start, int Length,
    string? DeclaredVisibility, int Refinements, int Postconditions, int? ReturnedRefinements,
    int? ReturnedPostconditions, int? GeneratedObligations, bool ContractBearer, bool ObligationBearer);

public sealed record ProofSite(string FunctionId, string Id, string Channel, string Kind,
    int Start, int Length, string Status, string? Guard, string? Reason, bool IsVacuous,
    IReadOnlyList<string> Assumptions, Counterexample? Counterexample, string? SourceProofId);

public sealed record ProofFile(ProofInput Input, string? GeneratedSha256, int SourceBytes,
    int? PreservedBytes, int? ModuleInvariants, bool? CheckedArithmetic,
    IReadOnlyList<ProofManifest> Manifests, IReadOnlyList<ProofDiagnostic> Diagnostics,
    bool ContractsReached, bool ObligationsReached, IReadOnlyList<ProofDeclaration>? Declarations,
    IReadOnlyList<ProofSite> Sites, IReadOnlyList<string> ObservationErrors)
{
    public string? FirstError => Diagnostics.FirstOrDefault(d => d.Severity == "Error")?.Code;
    public bool Verified => ContractsReached && ObligationsReached && Diagnostics.All(d => d.Severity != "Error"
        || d.Code is DiagnosticCode.ObligationFailed or DiagnosticCode.ProofObligationFailed);
    public double? PreservedShare => SourceBytes == 0 ? null : (double?)PreservedBytes / SourceBytes;
}

public sealed record ProofCounts(int Given, int Verified, int NotVerified, int Total,
    IReadOnlyDictionary<string, int> ByChannel, IReadOnlyDictionary<string, int> ByKind,
    IReadOnlyDictionary<string, int> Status, IReadOnlyDictionary<string, int> AssumedByAssumption,
    IReadOnlyDictionary<string, int> UnsupportedByReason, IReadOnlyDictionary<string, int> RefinementSatisfiability,
    IReadOnlyDictionary<string, Dictionary<string, int>> GuardByStatus);

public sealed record ProofInventory(IReadOnlyList<ProofFile> Files, ProofTrustRoots TrustRoots,
    string CompilerVersion, string CompilerSha256, string? Z3Version, string AdapterSha256,
    IReadOnlyDictionary<string, object?> Options, IReadOnlyList<string> Errors)
{
    public int SchemaVersion => 1;
    public ProofCounts Counts => Count(Files);
    public int? ModuleInvariants => Files.Any(f => f.ModuleInvariants == null) ? null : Files.Sum(f => f.ModuleInvariants);
    public int MissingSourceCensuses => Files.Count(f => f.Declarations == null);
    public double? PreservedShare => Files.Any(f => f.PreservedBytes == null) || Files.Sum(f => (long)f.SourceBytes) == 0
        ? null : Files.Sum(f => (double?)f.PreservedBytes) / Files.Sum(f => (long)f.SourceBytes);
    public IReadOnlyDictionary<string, ProofCounts> ByLayer => Files.Where(f => f.Input.Layer.Length > 0)
        .GroupBy(f => f.Input.Layer).ToDictionary(g => g.Key, g => Count(g.ToArray()));
    public bool Complete => Errors.Count == 0 && Z3Version != null && Files.Count > 0 &&
        Files.All(f => f.ObservationErrors.Count == 0 && f.Sites.All(s => s.Status != "unavailable"));

    public static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    // Entry satisfiability describes a domain, not a behavioral obligation. Keep its
    // raw reasons and outcomes without adding SAT to either the numerator or total.
    public static ProofCounts Count(IReadOnlyList<ProofFile> files)
    {
        var sites = files.SelectMany(f => f.Sites).ToArray();
        var goals = sites.Where(s => s.Kind != "RefinementSatisfiability").ToArray();
        var sat = sites.Where(s => s.Kind == "RefinementSatisfiability");
        var statuses = new[] { "proven", "assumed", "refuted", "unknown", "timeout",
            "unsupported", "unavailable", "runtime-only" };
        var status = statuses.ToDictionary(key => key, _ => 0);
        var guards = statuses.ToDictionary(key => key,
            _ => new Dictionary<string, int> { ["emitted"] = 0, ["elided"] = 0, ["none"] = 0 });
        foreach (var goal in goals)
        {
            status[goal.Status]++;
            if (goal.Guard != null)
                guards[goal.Status][goal.Guard]++;
        }
        static Dictionary<string, int> Histogram(IEnumerable<string> keys) =>
            keys.CountBy(key => key, StringComparer.Ordinal).OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .ToDictionary();
        var verified = files.Count(f => f.Verified);
        var kinds = Histogram(goals.Select(s => s.Kind));
        foreach (var kind in Enum.GetNames<Verification.Obligations.ObligationKind>().Append("Postcondition"))
            kinds.TryAdd(kind, 0);
        return new(files.Count, verified, files.Count - verified, goals.Length,
            new Dictionary<string, int>
            {
                ["contract"] = goals.Count(s => s.Channel == "contract"),
                ["obligation"] = goals.Count(s => s.Channel == "obligation")
            }, kinds, status,
            Histogram(goals.Where(s => s.Status == "assumed").SelectMany(s =>
                s.Assumptions.Select(a => a.Split(" — ", 2)[0]).Distinct(StringComparer.Ordinal))),
            Histogram(sites.Where(s => s.Status == "unsupported" && s.Reason != null).Select(s => s.Reason!)),
            new Dictionary<string, int>
            {
                ["satisfiable"] = sat.Count(s => s.Status == "proven"),
                ["unsatisfiable"] = sat.Count(s => s.Status == "refuted"),
                ["undecided"] = sat.Count(s => s.Status is not ("proven" or "refuted"))
            }, guards);
    }
}
