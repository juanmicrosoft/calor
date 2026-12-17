using System.CommandLine;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Calor.Compiler.Reporting;

namespace Calor.Compiler.Commands;

internal static class ClassifyChangeCommand
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    private sealed record Approval(string Base, string Head, string Signature);

    public static Command Create()
    {
        var baseline = new Argument<string>("base") { Description = "Trusted base commit or ref" };
        var proposed = new Argument<string>("head") { Description = "Proposed commit or ref" };
        var approval = new Option<FileInfo?>("--approval") { Description = "Independent signed approval outside the repository" };
        var command = new Command("classify-change", "Compare committed Calor obligations offline against the base policy")
        {
            baseline, proposed, approval
        };
        command.SetAction(result => Run(result.GetValue(baseline)!, result.GetValue(proposed)!, result.GetValue(approval)));
        return command;
    }

    private static int Run(string baseline, string proposed, FileInfo? approval)
    {
        string? from = null, to = null;
        ObligationComparison.Policy? policy = null;
        ObligationComparison.Result? result = null;
        try
        {
            from = Resolve(baseline);
            to = Resolve(proposed);
            var before = Tree(from);
            if (!before.TryGetValue(ObligationComparison.PolicyPath, out var entry))
                throw new InvalidDataException($"Missing base policy {ObligationComparison.PolicyPath}.");
            policy = JsonSerializer.Deserialize<ObligationComparison.Policy>(Decode(Read(entry)), Json)
                ?? throw new InvalidDataException("Empty base policy.");
            result = ObligationComparison.Compare(before, Tree(to), Read, policy);
            var approved = approval != null && Verify(approval, policy, from, to);
            var findings = result.Findings;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                @base = from, head = to, result.TrustRoots, result.LockedPaths, result.LockedSources,
                result.TrustFindings, result.TrustRootReasonCodes,
                classification = findings.Count == 0 ? "implementation-only" : "obligation-changing",
                findings, approved
            }, Json));
            return result.TrustRoots != "violated" && (approved || (approval == null && findings.Count == 0)) ? 0 : 1;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or InvalidOperationException
            or ArgumentException or UnauthorizedAccessException or CryptographicException or FormatException
            or System.ComponentModel.Win32Exception or System.Xml.XmlException or NotSupportedException)
        {
            var unlocked = policy?.TrustRoots == "unlocked" && policy.LockedPaths == null && policy.ManifestPins == null;
            var reason = policy == null ? "policy-unavailable" : "comparison-unavailable";
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                @base = from, head = to, classification = "indeterminate", approved = false, error = ex.Message,
                trustRoots = result?.TrustRoots ?? (unlocked ? "unlocked" : "violated"),
                lockedPaths = result?.LockedPaths ?? policy?.LockedPaths ?? [],
                lockedSources = result?.LockedSources ?? [], trustFindings = result?.TrustFindings ?? [],
                trustRootReasonCodes = result?.TrustRootReasonCodes ?? (unlocked ? Array.Empty<string>() : [reason]),
                findings = result?.Findings
            }, Json));
            return 2;
        }
    }

    private static bool Verify(FileInfo file, ObligationComparison.Policy policy, string from, string to)
    {
        var root = CanonicalPath.Resolve(Git("rev-parse", "--show-toplevel").TrimEnd('\r', '\n'));
        var path = CanonicalPath.Resolve(file.FullName);
        if (path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Approval must be supplied independently outside the repository.");
        var record = JsonSerializer.Deserialize<Approval>(File.ReadAllText(path), Json)
            ?? throw new InvalidDataException("Empty approval.");
        if (record.Base != from || record.Head != to || string.IsNullOrWhiteSpace(policy.ApprovalPublicKey))
            return false;
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(policy.ApprovalPublicKey), out _);
        return key.VerifyData(Encoding.UTF8.GetBytes($"calor-obligations-v1\n{from}\n{to}\n"),
            Convert.FromBase64String(record.Signature), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    }

    private static string Resolve(string revision) =>
        Git("rev-parse", "--verify", "--end-of-options", revision + "^{commit}").Trim();

    private static Dictionary<string, ObligationComparison.Entry> Tree(string commit)
    {
        var tree = new Dictionary<string, ObligationComparison.Entry>(StringComparer.Ordinal);
        foreach (var row in Git("ls-tree", "--full-tree", "-r", "-z", commit).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = row.Split('\t', 2);
            var metadata = parts[0].Split(' ');
            if (parts.Length != 2 || metadata.Length != 3 || parts[1].Contains('\\'))
                throw new InvalidDataException("Unsupported Git tree entry.");
            tree.Add(parts[1], new(metadata[0], metadata[2]));
        }
        return tree;
    }

    private static byte[] Read(ObligationComparison.Entry entry)
    {
        if (entry.Mode is not ("100644" or "100755"))
            throw new InvalidDataException("Expected a regular Git blob.");
        return GitBytes("cat-file", "blob", entry.Oid);
    }

    private static string Decode(byte[] bytes) => new UTF8Encoding(false, true).GetString(bytes);

    private static string Git(params string[] args) => Decode(GitBytes(args));

    private static byte[] GitBytes(params string[] args)
    {
        var info = new ProcessStartInfo("git")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        info.Environment["GIT_NO_LAZY_FETCH"] = "1";
        info.Environment["GIT_ALLOW_PROTOCOL"] = "";
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Cannot start Git.");
        var error = process.StandardError.ReadToEndAsync();
        using var buffer = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(buffer);
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidDataException(error.GetAwaiter().GetResult().Trim());
        return buffer.ToArray();
    }
}
