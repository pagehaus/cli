using Pagehaus.Ssi;

namespace Pagehaus.Cli.Serve;

/// <summary>
/// Addresses without the extension: /contact shows contact.html. Only where a visitor would otherwise get "not found":
/// a file, a folder with an index page and a _redirects rule all come first. Keep in step with the host's PageAddress.
/// </summary>
public static class PageAddress
{
    private static readonly string[] Extensions = [".html", ".shtml", ".htm"];

    /// <summary>
    /// The files that <paramref name="rel"/> (a normalized address without a slash at the end) may stand for, in order
    /// of preference. None for /404: that's a missing page, not a page that says so with status 200.
    /// </summary>
    public static IEnumerable<string> Candidates(string rel) =>
        rel.Length == 0 || rel == "404" || SiteServer.IsHidden(rel) ? [] : Extensions.Select(e => rel + e);

    /// <summary>
    /// Whether an address, as requested or linked to, ends in a folder. /contact/ stays "not found": the page's relative
    /// links would point into a folder that doesn't exist.
    /// </summary>
    public static bool IsFolder(string path) => path[(path.LastIndexOf('/') + 1)..] is "." or ".." || path.EndsWith('/');

    /// <summary>The page the address stands for, or null when there's none or something else is there already.</summary>
    public static string? Find(string root, string path)
    {
        if (IsFolder(path) || path.Contains('\\') || SitePath.Normalize(path) is not { } rel) return null;
        var disk = SitePath.ToDisk(root, rel);
        if (File.Exists(disk) || (Directory.Exists(disk) && SitePath.FindIndex(root, rel) is not null)) return null;
        return Candidates(rel).FirstOrDefault(p => File.Exists(SitePath.ToDisk(root, p)));
    }
}
