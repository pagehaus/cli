using Pagehaus.Cli.Deploy;

namespace Pagehaus.Cli.Sites;

/// <summary>pagehaus create and pagehaus usage.</summary>
public static class AccountCommands
{
    public static async Task<int> CreateAsync(string name, TextWriter output)
    {
        using var api = PagehausApi.Create(Config.RequireToken());
        var site = await api.CreateSiteAsync(name.Trim().ToLowerInvariant());
        output.WriteLine($"Created {site.Name}: {site.Url}");
        output.WriteLine($"Put your files on it with: pagehaus deploy --site {site.Name}");
        return 0;
    }

    public static async Task<int> UsageAsync(string? site, TextWriter output)
    {
        using var api = PagehausApi.Create(Config.RequireToken());
        site ??= await DeployCommand.ChooseSiteAsync(api, await api.MeAsync());
        var u = await api.UsageAsync(site);
        output.WriteLine($"Plan: {u.Plan}");
        output.WriteLine($"  Storage:            {Of(u.Storage.Used, u.Storage.Limit, DeployCommand.Bytes)}");
        output.WriteLine($"  Files and folders:  {Of(u.FilesAndFolders.Used, u.FilesAndFolders.Limit, n => n.ToString("N0", System.Globalization.CultureInfo.InvariantCulture))}");
        output.WriteLine($"  Traffic this month: {Of(u.Traffic.AccountThisMonth, u.Traffic.Limit, DeployCommand.Bytes)}" +
                         $" ({site}: {DeployCommand.Bytes(u.Traffic.ThisSiteThisMonth)})");
        output.WriteLine("For your whole account. More at " + Config.Url + "/account.");
        return 0;
    }

    private static string Of(long used, long limit, Func<long, string> format) =>
        $"{format(used)} of {format(limit)}" + (limit > 0 ? $" ({Math.Min(999, used * 100 / limit)}%)" : "");
}
