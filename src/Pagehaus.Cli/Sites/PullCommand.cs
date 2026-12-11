using System.IO.Compression;
using Pagehaus.Cli.Check;
using Pagehaus.Cli.Deploy;
using Pagehaus.Ssi;

namespace Pagehaus.Cli.Sites;

/// <summary>
/// pagehaus pull: downloads a site into a folder. Files that aren't here are written; files that differ here are kept
/// unless --overwrite; files only here are left alone. Hidden files (.blog, ...) aren't downloaded.
/// </summary>
public static class PullCommand
{
    private const int FilesListed = 15;

    public static async Task<int> RunAsync(string folder, string? site, bool dryRun, bool overwrite, TextWriter output)
    {
        if (File.Exists(folder)) throw new CliException($"\"{folder}\" is a file, not a folder.");
        using var api = PagehausApi.Create(Config.RequireToken());
        site ??= await DeployCommand.ChooseSiteAsync(api, await api.MeAsync());
        var root = Path.GetFullPath(folder);

        var zipPath = Path.GetTempFileName();
        try
        {
            output.WriteLine($"Downloading {site}...");
            await using (var file = File.Create(zipPath)) await api.DownloadZipAsync(site, file);

            List<string> added = [], updated = [], unchanged = [], kept = [];
            var online = new HashSet<string>(StringComparer.Ordinal);
            using (var zip = ZipFile.OpenRead(zipPath))
                foreach (var entry in zip.Entries.Where(e => !e.FullName.EndsWith('/')).OrderBy(e => e.FullName, StringComparer.Ordinal))
                {
                    var rel = SitePath.Normalize(entry.FullName);
                    if (rel is null || rel.Length == 0 || rel != entry.FullName || Serve.SiteServer.IsHidden(rel))
                        throw new CliException($"The download has a path that can't be saved safely: {entry.FullName}");
                    online.Add(rel);
                    var disk = SitePath.ToDisk(root, rel);
                    if (Directory.Exists(disk) || SitePath.HasLink(root, rel))
                    {
                        kept.Add(rel);
                        continue;
                    }
                    if (File.Exists(disk))
                    {
                        if (await SameAsync(entry, disk)) { unchanged.Add(rel); continue; }
                        if (!overwrite) { kept.Add(rel); continue; }
                        updated.Add(rel);
                    }
                    else added.Add(rel);
                    if (dryRun) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(disk)!);
                    entry.ExtractToFile(disk, overwrite: true);
                }

            var onlyHere = Directory.Exists(root) ? SiteFiles.Read(root).Files.Count(f => !online.Contains(f)) : 0;
            var would = dryRun ? " (would be written)" : "";
            output.WriteLine($"{(dryRun ? "Would pull" : "Pulled")} {site} into {root}: {added.Count} new, {updated.Count} updated, {unchanged.Count} unchanged.");
            List($"{added.Count} new{would}", added);
            List($"{updated.Count} updated{would}", updated);
            List($"{kept.Count} different here, kept yours (--overwrite replaces them)", kept);
            if (onlyHere > 0) output.WriteLine($"  {onlyHere} file{(onlyHere == 1 ? "" : "s")} here but not on the site, left alone.");
            if (dryRun) output.WriteLine("Dry run: nothing was written. Run without --dry-run to pull.");
            return 0;
        }
        finally
        {
            File.Delete(zipPath);
        }

        void List(string label, List<string> paths)
        {
            if (paths.Count == 0) return;
            output.WriteLine($"  {label}: {string.Join(", ", paths.Take(FilesListed).Select(p => "/" + p))}" +
                             (paths.Count > FilesListed ? $" and {paths.Count - FilesListed} more" : ""));
        }
    }

    private static async Task<bool> SameAsync(ZipArchiveEntry entry, string disk)
    {
        if (new FileInfo(disk).Length != entry.Length) return false;
        await using var a = entry.Open();
        await using var b = File.OpenRead(disk);
        var x = new byte[81920];
        var y = new byte[81920];
        while (true)
        {
            var n = await a.ReadAtLeastAsync(x, x.Length, throwOnEndOfStream: false);
            var m = await b.ReadAtLeastAsync(y, y.Length, throwOnEndOfStream: false);
            if (n != m || !x.AsSpan(0, n).SequenceEqual(y.AsSpan(0, m))) return false;
            if (n == 0) return true;
        }
    }
}
