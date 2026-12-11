using System.IO.Compression;
using Pagehaus.Cli.Check;
using Pagehaus.Ssi;

namespace Pagehaus.Cli.Deploy;

/// <summary>
/// pagehaus deploy: checks the folder, zips it (without hidden files) and sends it to a Pagehaus site, where it's
/// unpacked over what's there: new and changed files are written. Files you deleted locally stay on the site, unless
/// --delete: then Pagehaus deletes the files the folder doesn't have (not hidden ones, nor the pages the blog made),
/// after saving a version.
/// </summary>
public static class DeployCommand
{
    private const int FilesListed = 15;

    /// <param name="delete">Also delete the files on the site that the folder doesn't have.</param>
    /// <param name="yes">Delete them without asking.</param>
    /// <param name="ask">Asks a yes/no question; null where nobody can answer (CI), so --delete needs --yes.</param>
    public static async Task<int> RunAsync(string folder, string? site, bool dryRun, bool force, TextWriter output,
        bool delete = false, bool yes = false, Func<string, bool>? ask = null)
    {
        if (!Directory.Exists(folder)) throw new CliException($"There's no folder \"{folder}\".");
        using var api = PagehausApi.Create(Config.RequireToken());
        // Check the token first. Pagehaus refuses a revoked or expired token without reading the upload, so sending the
        // zip would end in a broken connection ("Couldn't reach pagehaus.app") instead of saying what's wrong.
        var me = await api.MeAsync();
        site ??= await ChooseSiteAsync(api, me);

        var checker = new SiteChecker(new SsiProcessor());
        var problems = (await checker.CheckAsync(folder)).Where(f => f.Severity == Severity.Problem).ToList();
        if (problems.Count > 0 && !force)
        {
            foreach (var p in problems)
                output.WriteLine($"problem: {string.Join(", ", p.Files.Take(3))}{(p.Files.Count > 3 ? $" and {p.Files.Count - 3} more" : "")}: {p.Message}");
            throw new CliException($"Not deployed: pagehaus check found {problems.Count} problem{(problems.Count == 1 ? "" : "s")}. " +
                                   "Fix them, or deploy anyway with --force.");
        }

        var root = Path.GetFullPath(folder);
        var files = SiteFiles.Read(root).Files.Order(StringComparer.Ordinal).ToList();
        if (files.Count == 0) throw new CliException($"{root} has no files to deploy.");
        var zipPath = Path.GetTempFileName();
        try
        {
            await using (var zipFile = File.Create(zipPath))
            using (var zip = new ZipArchive(zipFile, ZipArchiveMode.Create))
                foreach (var rel in files)
                    zip.CreateEntryFromFile(SitePath.ToDisk(root, rel), rel, CompressionLevel.Optimal);

            var size = new FileInfo(zipPath).Length;
            output.WriteLine($"{(dryRun ? "Checking what would change on" : "Deploying to")} {site}: " +
                             $"{files.Count} file{(files.Count == 1 ? "" : "s")}, {Bytes(size)} zipped...");
            if (delete && !dryRun && !yes)
            {
                // A dry run first, to show what would be deleted and ask.
                ZipResult preview;
                await using (var first = File.OpenRead(zipPath)) preview = await api.UploadZipAsync(site, first, dryRun: true, delete: true);
                var doomed = DeletedOrThrow(preview);
                if (doomed.Count > 0)
                {
                    ListPaths(output, $"{doomed.Count} on the site but not here (would be deleted)", doomed, all: true);
                    var question = $"Delete {(doomed.Count == 1 ? "this file" : $"these {doomed.Count} files")} from {site}? " +
                                   "A version is saved first, so it can be undone.";
                    if (ask is null)
                        throw new CliException($"Not deployed: --delete would delete {doomed.Count} file{(doomed.Count == 1 ? "" : "s")}. " +
                                               "Add --yes to deploy and delete them without asking.");
                    if (!ask(question))
                    {
                        output.WriteLine("Not deployed: nothing was changed.");
                        return 1;
                    }
                }
            }
            await using var upload = File.OpenRead(zipPath);
            var result = await api.UploadZipAsync(site, upload, dryRun, delete);
            Report(result, output);
            if (delete && !dryRun && result.Deleted is null)
                throw new CliException($"Deployed, but {Config.Url} can't delete files on deploy yet: nothing was deleted.");
            if (!dryRun && result.Extracted.Count + result.Replaced.Count + (result.Deleted?.Count ?? 0) > 0)
                output.WriteLine($"Done: {(await SiteUrlAsync(api, site)) ?? site}");
            return result.Removed.Count > 0 ? 1 : 0;
        }
        finally
        {
            File.Delete(zipPath);
        }
    }

    private static List<string> DeletedOrThrow(ZipResult r) =>
        r.Deleted ?? throw new CliException($"Not deployed: {Config.Url} can't delete files on deploy yet. Deploy without --delete.");

    /// <summary>The site a token can deploy to when it's the only one; otherwise --site is needed.</summary>
    public static async Task<string> ChooseSiteAsync(PagehausApi api, TokenInfo me)
    {
        if (me.Site is { } only) return only;
        var sites = (await api.SitesAsync()).Where(s => !s.Suspended).ToList();
        return sites.Count switch
        {
            1 => sites[0].Name,
            0 => throw new CliException("Your account has no sites yet: make one at " + Config.Url + "/sites."),
            _ => throw new CliException($"Which site? Add --site with one of: {string.Join(", ", sites.Select(s => s.Name))}."),
        };
    }

    private static async Task<string?> SiteUrlAsync(PagehausApi api, string site)
    {
        try
        {
            return (await api.SitesAsync()).FirstOrDefault(s => s.Name == site)?.Url;
        }
        catch (CliException)
        {
            return null; // a token for one site may not list sites: the name is enough
        }
    }

    public static void Report(ZipResult result, TextWriter output)
    {
        // Extracted is every file written; Replaced, those that were already there (whatever their contents).
        var verb = result.DryRun ? "would be" : "";
        List("new", result.Extracted.Except(result.Replaced).ToList());
        List("replaced", result.Replaced);
        if (result.Deleted is { Count: > 0 } deleted)
            ListPaths(output, $"{deleted.Count} {(result.DryRun ? "would be deleted" : "deleted")}", deleted);
        foreach (var r in result.Removed) output.WriteLine($"  not uploaded: {r.Path}: {r.Reason}");
        if (result.Extracted.Count + result.Replaced.Count + (result.Deleted?.Count ?? 0) == 0 && result.Removed.Count == 0)
            output.WriteLine("  Nothing to upload: the site already has these files.");
        if (result.DryRun) output.WriteLine("Dry run: nothing was changed. Run without --dry-run to deploy.");

        void List(string what, List<string> paths)
        {
            if (paths.Count == 0) return;
            ListPaths(output, $"{paths.Count} {what}{(verb.Length > 0 ? $" ({verb} written)" : "")}", paths);
        }
    }

    private static void ListPaths(TextWriter output, string label, List<string> paths, bool all = false) =>
        output.WriteLine($"  {label}: " + string.Join(", ", all ? paths : paths.Take(FilesListed)) +
                         (!all && paths.Count > FilesListed ? $" and {paths.Count - FilesListed} more" : ""));

    public static string Bytes(long n) => n switch
    {
        < 1024 => $"{n} bytes",
        < 1024 * 1024 => $"{n / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{n / (1024.0 * 1024):0.#} MB",
        _ => $"{n / (1024.0 * 1024 * 1024):0.#} GB",
    };
}
