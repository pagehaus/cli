using Pagehaus.Cli.Deploy;

namespace Pagehaus.Cli.Sites;

/// <summary>pagehaus sites: the sites the token can reach, one per line.</summary>
public static class SitesCommand
{
    public static async Task<int> RunAsync(TextWriter output)
    {
        using var api = PagehausApi.Create(Config.RequireToken());
        var me = await api.MeAsync();
        var sites = await api.SitesAsync();

        output.WriteLine($"Logged in with \"{me.Token}\" ({LoginCommand.Describe(me)}).");
        if (sites.Count == 0)
        {
            output.WriteLine($"Your account has no sites yet: make one at {Config.Url}/sites.");
            return 0;
        }
        output.WriteLine();
        var width = sites.Max(s => s.Name.Length);
        foreach (var s in sites)
            output.WriteLine($"  {s.Name.PadRight(width)}  {s.Url}{(s.Suspended ? "  (suspended)" : "")}");
        return 0;
    }
}
