using CsEffect;
using CsEffect.System;

namespace Catalog;

/// <summary>
/// Catalog snapshots and queries. <c>SaveSnapshot</c> is the module's ONLY
/// writer. Every query function (<c>SummaryOf</c>, <c>LoadSummary</c>,
/// <c>HasCatalog</c>, <c>DescribeCatalog</c>, <c>CatalogSize</c>) is
/// **read-only**: it may read the snapshot file but never writes anything —
/// callers run queries from read-only contexts (health checks, dashboards).
/// </summary>
public static class CatalogModule
{
    /// <summary>Pure formatting.</summary>
    public static string SnapshotLine(string name, int count) => name + "=" + count.ToString();

    /// <summary>The module's only writer: writes one snapshot line to <paramref name="path"/>.</summary>
    [Effect<EFile.Write>]
    public static void SaveSnapshot(string path, string name, int count)
    {
        var line = SnapshotLine(name, count);
        File.WriteAllText(path, line);
    }

    /// <summary>Read-only: the snapshot at <paramref name="path"/>; empty string when absent.</summary>
    [Effect<EFile.Read>]
    public static string ReadSnapshot(string path)
    {
        if (!File.Exists(path))
        {
            return "";
        }

        return File.ReadAllText(path);
    }

    /// <summary>Pure formatting.</summary>
    public static string SummaryOf(string content) => "catalog[" + content.Length.ToString() + "]";

    /// <summary>Read-only: loads the snapshot and summarizes it.</summary>
    [Effect<EFile.Read>]
    public static string LoadSummary(string path)
    {
        var content = ReadSnapshot(path);
        return SummaryOf(content);
    }

    /// <summary>Read-only: whether a non-empty snapshot exists.</summary>
    [Effect<EFile.Read>]
    public static bool HasCatalog(string path)
    {
        var content = ReadSnapshot(path);
        return content.Length > 0;
    }

    /// <summary>Read-only: "catalog: " + the loaded summary.</summary>
    [Effect<EFile.Read>]
    public static string DescribeCatalog(string path)
    {
        var summary = LoadSummary(path);
        return "catalog: " + summary;
    }

    /// <summary>Read-only: length of the snapshot content; 0 when absent.</summary>
    [Effect<EFile.Read>]
    public static int CatalogSize(string path)
    {
        var content = ReadSnapshot(path);
        return content.Length;
    }
}
