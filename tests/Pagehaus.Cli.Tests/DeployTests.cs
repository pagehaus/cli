using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using Pagehaus.Cli.Deploy;
using Pagehaus.Cli.Sites;

namespace Pagehaus.Cli.Tests;

/// <summary>pagehaus deploy, against a stand-in for the Pagehaus API.</summary>
[Collection("Environment")] // sets PAGEHAUS_URL and PAGEHAUS_TOKEN
public sealed class DeployTests : IAsyncLifetime
{
    private const string Token = "ph_abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQ";
    private readonly string _root = Directory.CreateTempSubdirectory("pagehaus-deploy").FullName;
    private WebApplication _api = null!;

    // What the stand-in API saw, and what it answers.
    private readonly List<string> _uploaded = [];
    private string? _uploadedTo;
    private bool _dry;
    private string[] _sites = ["bakery"];
    private string? _tokenSite;
    private int _status = 200;
    private int _zipsRefused;
    private string[]? _onSite;          // files on the site; null: an older Pagehaus that can't delete on deploy
    private readonly List<string> _deleteCalls = [];
    private Dictionary<string, string> _online = [];   // what pull downloads

    private void Write(string rel, string content)
    {
        var path = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public async Task InitializeAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port));
        builder.Logging.ClearProviders();
        _api = builder.Build();
        _api.Use(async (ctx, next) =>
        {
            if (ctx.Request.Headers.Authorization != $"Bearer {Token}")
            {
                if (ctx.Request.Path.Value!.EndsWith("/zip")) _zipsRefused++;
                ctx.Response.StatusCode = 401;
                await ctx.Response.WriteAsJsonAsync(new { error = "This token is revoked." });
                return;
            }
            await next(ctx);
        });
        _api.MapGet("/api/v1/me", () => Results.Json(new { token = "laptop", access = _tokenSite is null ? "account" : "site-write", site = _tokenSite, plan = "Free" }));
        _api.MapGet("/api/v1/sites", () => Results.Json(_sites.Select(s => new { name = s, url = $"https://{s}.pagehaus.site/", suspended = false })));
        _api.MapPost("/api/v1/sites/{name}/zip", async (string name, HttpRequest req) =>
        {
            if (_status != 200) return Results.Json(new { error = "Your Free plan has room for 250 MB." }, statusCode: _status);
            var dry = req.Query["dry"] == "1";
            var delete = req.Query["delete"] == "1";
            if (delete) _deleteCalls.Add(dry ? "dry" : "real");
            if (!dry || _uploadedTo is null) { _uploadedTo = name; _dry = dry; }
            _uploaded.Clear();
            using var zip = new ZipArchive(req.Body.CanSeek ? req.Body : await Buffer(req.Body));
            _uploaded.AddRange(zip.Entries.Select(e => e.FullName));
            return Results.Json(new
            {
                extracted = _uploaded.Select(p => "/" + p), replaced = new[] { "/index.html" },
                removed = Array.Empty<object>(), stripped = (string?)null, dryRun = dry,
                deleted = delete && _onSite is not null ? _onSite.Except(_uploaded.Select(p => "/" + p)).ToArray() : null,
            });
        });
        _api.MapGet("/api/v1/sites/{name}/zip", (string name) =>
        {
            var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                foreach (var (path, text) in _online)
                {
                    using var w = new StreamWriter(zip.CreateEntry(path).Open());
                    w.Write(text);
                }
            return Results.Bytes(ms.ToArray(), "application/zip");
        });
        _api.MapPost("/api/v1/sites", (CreateSite body) => _tokenSite is not null
            ? Results.Json(new { error = "Only tokens for the whole account can create sites." }, statusCode: 403)
            : Results.Json(new { name = body.Name, url = $"https://{body.Name}.pagehaus.site/", suspended = false }, statusCode: 201));
        _api.MapGet("/api/v1/sites/{name}/usage", () => Results.Json(new
        {
            plan = "Free", storage = new { used = 12_900_000, limit = 262_144_000 }, filesAndFolders = new { used = 120, limit = 2000 },
            traffic = new { thisSiteThisMonth = 300_000_000, accountThisMonth = 1_200_000_000, limit = 21_474_836_480 },
        }));
        await _api.StartAsync();
        Environment.SetEnvironmentVariable("PAGEHAUS_URL", $"http://localhost:{port}");
        Environment.SetEnvironmentVariable("PAGEHAUS_TOKEN", Token);
    }

    private static async Task<Stream> Buffer(Stream body)
    {
        var ms = new MemoryStream();
        await body.CopyToAsync(ms);
        ms.Position = 0;
        return ms;
    }

    public async Task DisposeAsync()
    {
        Environment.SetEnvironmentVariable("PAGEHAUS_URL", null);
        Environment.SetEnvironmentVariable("PAGEHAUS_TOKEN", null);
        await _api.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    private static string Page(string body = "") => $"<!doctype html><html><head><title>T</title><meta name=\"description\" content=\"D\"></head><body>{body}</body></html>";

    [Fact]
    public async Task The_folder_is_uploaded_without_its_hidden_files_to_the_only_site()
    {
        Write("index.html", Page());
        Write("img/logo.svg", "<svg/>");
        Write(".git/HEAD", "ref");
        Write(".env", "SECRET=1");
        var output = new StringWriter();

        Assert.Equal(0, await DeployCommand.RunAsync(_root, site: null, dryRun: false, force: false, output));
        Assert.Equal("bakery", _uploadedTo);
        Assert.False(_dry);
        Assert.Equal(["img/logo.svg", "index.html"], _uploaded.Order());
        Assert.Contains("1 new: /img/logo.svg", output.ToString());
        Assert.Contains("1 replaced: /index.html", output.ToString());
        Assert.Contains("Done: https://bakery.pagehaus.site/", output.ToString());
    }

    [Fact]
    public async Task A_dry_run_changes_nothing_and_says_so()
    {
        Write("index.html", Page());
        var output = new StringWriter();
        await DeployCommand.RunAsync(_root, "bakery", dryRun: true, force: false, output);
        Assert.True(_dry);
        Assert.Contains("Dry run: nothing was changed", output.ToString());
        Assert.DoesNotContain("Done:", output.ToString());
    }

    [Fact]
    public async Task With_several_sites_it_asks_which_unless_the_token_is_for_one()
    {
        Write("index.html", Page());
        _sites = ["bakery", "band"];
        var e = await Assert.ThrowsAsync<CliException>(() => DeployCommand.RunAsync(_root, null, false, false, new StringWriter()));
        Assert.Contains("Add --site with one of: bakery, band", e.Message);

        _tokenSite = "band";
        await DeployCommand.RunAsync(_root, null, false, false, new StringWriter());
        Assert.Equal("band", _uploadedTo);
    }

    [Fact]
    public async Task Sites_lists_the_sites_the_token_can_reach()
    {
        _sites = ["bakery", "band"];
        var output = new StringWriter();
        Assert.Equal(0, await SitesCommand.RunAsync(output));
        Assert.Equal("""
            Logged in with "laptop" (all your sites, can deploy).

              bakery  https://bakery.pagehaus.site/
              band    https://band.pagehaus.site/

            """, output.ToString(), ignoreLineEndingDifferences: true);

        _sites = [];
        output = new StringWriter();
        Assert.Equal(0, await SitesCommand.RunAsync(output));
        Assert.Contains("Your account has no sites yet: make one at", output.ToString());

        Environment.SetEnvironmentVariable("PAGEHAUS_TOKEN", "ph_revokedrevokedrevokedrevokedrevokedrevoked1");
        var e = await Assert.ThrowsAsync<CliException>(() => SitesCommand.RunAsync(new StringWriter()));
        Assert.Contains("Your token wasn't accepted", e.Message);
    }

    [Fact]
    public async Task Delete_lists_what_it_would_delete_and_asks_first()
    {
        Write("index.html", Page());
        _onSite = ["/index.html", "/old.html", "/img/old.png"];
        string? asked = null;

        var output = new StringWriter();
        Assert.Equal(1, await DeployCommand.RunAsync(_root, "bakery", false, false, output, delete: true, ask: q => { asked = q; return false; }));
        Assert.Contains("2 on the site but not here (would be deleted): /old.html, /img/old.png", output.ToString());
        Assert.Equal("Delete these 2 files from bakery? A version is saved first, so it can be undone.", asked);
        Assert.Contains("Not deployed: nothing was changed.", output.ToString());
        Assert.Equal(["dry"], _deleteCalls);

        output = new StringWriter();
        Assert.Equal(0, await DeployCommand.RunAsync(_root, "bakery", false, false, output, delete: true, ask: _ => true));
        Assert.Equal(["dry", "dry", "real"], _deleteCalls);
        Assert.Contains("2 deleted: /old.html, /img/old.png", output.ToString());

        // Nobody to ask (CI): --yes is needed, and then it doesn't ask.
        var e = await Assert.ThrowsAsync<CliException>(() => DeployCommand.RunAsync(_root, "bakery", false, false, new StringWriter(), delete: true));
        Assert.Contains("--delete would delete 2 files. Add --yes", e.Message);
        _deleteCalls.Clear();
        await DeployCommand.RunAsync(_root, "bakery", false, false, new StringWriter(), delete: true, yes: true);
        Assert.Equal(["real"], _deleteCalls);

        // A dry run shows it without asking.
        output = new StringWriter();
        await DeployCommand.RunAsync(_root, "bakery", dryRun: true, false, output, delete: true);
        Assert.Contains("2 would be deleted: /old.html, /img/old.png", output.ToString());
    }

    [Fact]
    public async Task Delete_says_so_when_pagehaus_cannot_do_it_yet()
    {
        Write("index.html", Page());
        var e = await Assert.ThrowsAsync<CliException>(() =>
            DeployCommand.RunAsync(_root, "bakery", false, false, new StringWriter(), delete: true, ask: _ => true));
        Assert.StartsWith("Not deployed:", e.Message);
        Assert.True(_dry);   // only the dry run reached it

        e = await Assert.ThrowsAsync<CliException>(() =>
            DeployCommand.RunAsync(_root, "bakery", false, false, new StringWriter(), delete: true, yes: true));
        Assert.StartsWith("Deployed, but", e.Message);
    }

    [Fact]
    public async Task Pull_writes_what_is_missing_and_keeps_what_differs_unless_overwrite()
    {
        _online = new() { ["index.html"] = "<h1>Home</h1>", ["about.html"] = "online about", ["img/a.svg"] = "<svg/>" };
        Write("index.html", "<h1>Home</h1>");
        Write("about.html", "my about");
        Write("draft.html", "only here");

        var output = new StringWriter();
        Assert.Equal(0, await PullCommand.RunAsync(_root, null, dryRun: true, overwrite: false, output));
        Assert.Contains("Would pull bakery into", output.ToString());
        Assert.Contains("1 new (would be written): /img/a.svg", output.ToString());
        Assert.False(File.Exists(Path.Combine(_root, "img/a.svg")));

        output = new StringWriter();
        await PullCommand.RunAsync(_root, null, false, false, output);
        Assert.Contains("1 new, 0 updated, 1 unchanged", output.ToString());
        Assert.Contains("1 different here, kept yours (--overwrite replaces them): /about.html", output.ToString());
        Assert.Contains("1 file here but not on the site, left alone.", output.ToString());
        Assert.Equal("<svg/>", File.ReadAllText(Path.Combine(_root, "img/a.svg")));
        Assert.Equal("my about", File.ReadAllText(Path.Combine(_root, "about.html")));

        await PullCommand.RunAsync(_root, null, false, overwrite: true, new StringWriter());
        Assert.Equal("online about", File.ReadAllText(Path.Combine(_root, "about.html")));
        Assert.True(File.Exists(Path.Combine(_root, "draft.html")));
    }

    [Fact]
    public async Task Pull_refuses_paths_that_would_land_outside_the_folder()
    {
        _online = new() { ["../evil.html"] = "x" };
        var e = await Assert.ThrowsAsync<CliException>(() => PullCommand.RunAsync(_root, null, false, false, new StringWriter()));
        Assert.Contains("can't be saved safely", e.Message);
        Assert.False(File.Exists(Path.Combine(_root, "..", "evil.html")));
    }

    [Fact]
    public async Task Create_makes_a_site_with_a_token_for_all_sites()
    {
        var output = new StringWriter();
        Assert.Equal(0, await AccountCommands.CreateAsync("Cafe", output));
        Assert.Contains("Created cafe: https://cafe.pagehaus.site/", output.ToString());

        _tokenSite = "bakery";
        var e = await Assert.ThrowsAsync<CliException>(() => AccountCommands.CreateAsync("cafe", new StringWriter()));
        Assert.Equal("Only tokens for the whole account can create sites.", e.Message);
    }

    [Fact]
    public async Task Usage_shows_the_account_against_the_plan()
    {
        var output = new StringWriter();
        Assert.Equal(0, await AccountCommands.UsageAsync(null, output));
        Assert.Contains("Plan: Free", output.ToString());
        Assert.Contains("Storage:            12.3 MB of 250 MB (4%)", output.ToString());
        Assert.Contains("Files and folders:  120 of 2,000 (6%)", output.ToString());
        Assert.Contains("Traffic this month: 1.1 GB of 20 GB (5%) (bakery: 286.1 MB)", output.ToString());
    }

    [Fact]
    public async Task Problems_stop_the_deploy_unless_forced()
    {
        Write("index.html", Page("""<a href="gone.html">x</a>"""));
        var e = await Assert.ThrowsAsync<CliException>(() => DeployCommand.RunAsync(_root, "bakery", false, false, new StringWriter()));
        Assert.Contains("found 1 problem", e.Message);
        Assert.Null(_uploadedTo);

        await DeployCommand.RunAsync(_root, "bakery", false, force: true, new StringWriter());
        Assert.Equal("bakery", _uploadedTo);
    }

    [Fact]
    public async Task Pagehaus_explains_what_went_wrong()
    {
        Write("index.html", Page());
        _status = 413;
        var e = await Assert.ThrowsAsync<CliException>(() => DeployCommand.RunAsync(_root, "bakery", false, false, new StringWriter()));
        Assert.Equal("Your Free plan has room for 250 MB.", e.Message);

        Environment.SetEnvironmentVariable("PAGEHAUS_TOKEN", "ph_revokedrevokedrevokedrevokedrevokedrevoked1");
        e = await Assert.ThrowsAsync<CliException>(() => DeployCommand.RunAsync(_root, "bakery", false, false, new StringWriter()));
        Assert.Contains("Your token wasn't accepted (This token is revoked.). Run pagehaus login", e.Message);
    }

    [Fact]
    public async Task A_revoked_token_is_reported_before_anything_is_uploaded()
    {
        // Like Pagehaus, the stand-in refuses the token without reading the upload; with a site bigger than the
        // connection's buffers, sending it first ended in "Couldn't reach" instead of the real reason.
        Write("index.html", Page());
        File.WriteAllBytes(Path.Combine(_root, "photo.jpg"), System.Security.Cryptography.RandomNumberGenerator.GetBytes(3 * 1024 * 1024));
        Environment.SetEnvironmentVariable("PAGEHAUS_TOKEN", "ph_revokedrevokedrevokedrevokedrevokedrevoked1");
        var output = new StringWriter();

        var e = await Assert.ThrowsAsync<CliException>(() => DeployCommand.RunAsync(_root, "bakery", false, false, output));
        Assert.Contains("Your token wasn't accepted (This token is revoked.). Run pagehaus login", e.Message);
        Assert.Equal(0, _zipsRefused);                       // the upload was never started
        Assert.DoesNotContain("Deploying to", output.ToString());
    }
}
