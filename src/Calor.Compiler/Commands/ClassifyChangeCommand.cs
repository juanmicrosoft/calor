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
        var locked = false;
        var violations = new List<ObligationComparison.Finding>();
        try
        {
            var from = Resolve(baseline);
            var to = Resolve(proposed);
            var before = Tree(from);
            var after = Tree(to);
            if (!before.TryGetValue(ObligationComparison.PolicyPath, out var entry))
                throw new InvalidDataException($"Missing base policy {ObligationComparison.PolicyPath}.");
            var policy = JsonSerializer.Deserialize<ObligationComparison.Policy>(Read(entry), Json)
                ?? throw new InvalidDataException("Empty base policy.");
            locked = policy.TrustRoots == "locked";
            if (locked)
                ObligationComparison.CheckTrustRoots(after, Read, policy, violations,
                    CanonicalPath.Resolve(Git("rev-parse", "--show-toplevel").TrimEnd('\r', '\n')));
            var findings = ObligationComparison.Compare(before, after, Read, policy);
            var approved = approval != null && Verify(approval, policy, from, to);
            var classification = findings.Count == 0 ? "implementation-only" : "obligation-changing";
            findings.AddRange(violations);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                @base = from, head = to, trustRoots = violations.Count != 0 ? "violated" : locked ? "locked" : "unlocked",
                classification, findings, approved
            }, Json));
            if (violations.Count != 0) return 1;
            return approved || (approval == null && findings.Count == 0) ? 0 : 1;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or InvalidOperationException
            or ArgumentException or UnauthorizedAccessException or CryptographicException or FormatException
            or System.ComponentModel.Win32Exception)
        {
            if (!locked)
            {
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    classification = "indeterminate", trustRoots = "unlocked", approved = false, error = ex.Message
                }, Json));
                return 2;
            }
            violations.Add(new(ObligationComparison.PolicyPath, "lock-indeterminate"));
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                classification = "indeterminate", trustRoots = "violated",
                findings = violations, approved = false, error = ex.Message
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

    private static string Read(ObligationComparison.Entry entry)
    {
        if (entry.Mode is not ("100644" or "100755"))
            throw new InvalidDataException("Expected a regular Git blob.");
        return Git("cat-file", "blob", entry.Oid);
    }

    private static string Git(params string[] args)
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
        return new UTF8Encoding(false, true).GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
    }
}
