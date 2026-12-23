using System.Net;
using System.Net.Sockets;
using Pagehaus.Cli.Serve;

namespace Pagehaus.Cli.Tests;

/// <summary>pagehaus serve, on a real port, against a small site.</summary>
public sealed class ServeTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("pagehaus-serve").FullName;
    private LiveReload? _live;
    private WebApplication? _app;
    private HttpClient _client = null!;

    private void Write(string rel, string content)
    {
        var path = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public async Task InitializeAsync()
    {
        Write("includes/header.html", "<header><!--#echo var=\"title\" --></header>");
        Write("index.html", "<!--#set var=\"title\" value=\"Home\" --><!--#include virtual=\"/includes/header.html\" --><body><p>Hi</p></body>");
        Write("blog/index.shtml", "<p>Blog</p>");
        Write("style.css", "body{}");
        Write(".env", "SECRET=1");
        Write("404.html", "<!--#set var=\"title\" value=\"Lost\" --><!--#include virtual=\"/includes/header.html\" -->");
        Write("empty/readme.txt", "no index here");
        Write("counter.html", "<p><!--#counter start=\"1000\" --></p>");
        Write("guestbook.html", "<!--#guestbook -->");
        Write("moved/readme.txt", "no index here either");
        Write("includes/nav.html", """<a href="/blog/"<!--#if expr="$REQUEST_URI = /^\/blog\//" --> aria-current="page"<!--#endif -->>Blog</a>""");
        Write("blog/post.html", """<!--#include virtual="/includes/nav.html" -->""");
        Write("_redirects", "/about-us /about.html\n/old/* /blog/:splat 302\n/style.css /elsewhere.css\n/moved/ /blog/\n/shop https://shop.example/\n/bad");

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        _live = new LiveReload(_root);
        _app = ServeCommand.Build(_root, port, _live);
        await _app.StartAsync();
        _client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri($"http://localhost:{port}") };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        if (_app is not null) await _app.DisposeAsync();
        _live?.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Visitor_counters_show_a_sample_number()
    {
        var html = await _client.GetStringAsync("/counter.html");
        Assert.StartsWith("<p>2,234</p>", html);
    }

    [Fact]
    public async Task Guestbooks_show_sample_messages_and_posting_explains_itself()
    {
        var html = await _client.GetStringAsync("/guestbook.html");
        Assert.Contains("action=\"/_guestbook/main\"", html);
        Assert.Contains("Sample message", html);
        Assert.DoesNotContain(">Report</a>", html); // nothing to report on your own computer

        var post = await _client.PostAsync("/_guestbook/main", new FormUrlEncodedContent(new Dictionary<string, string> { ["name"] = "A", ["message"] = "B" }));
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Contains("Guestbooks work once your site is online", await post.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Pages_get_their_includes_and_the_reload_script()
    {
        var res = await _client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("text/html", res.Content.Headers.ContentType?.MediaType);
        var html = await res.Content.ReadAsStringAsync();
        Assert.StartsWith("<header>Home</header><body><p>Hi</p><script>", html);
        Assert.EndsWith("</script></body>", html);
    }

    [Fact]
    public async Task Folders_redirect_to_their_slash_and_show_their_index()
    {
        var res = await _client.GetAsync("/blog");
        Assert.Equal(HttpStatusCode.MovedPermanently, res.StatusCode);
        Assert.Equal("/blog/", res.Headers.Location?.OriginalString);
        Assert.Contains("<p>Blog</p>", await _client.GetStringAsync("/blog/"));
    }

    [Theory]
    [InlineData("/nope.html")]
    [InlineData("/.env")]
    [InlineData("/empty/")]
    [InlineData("/../etc/passwd")]
    public async Task Missing_and_hidden_files_get_the_sites_404_page(string path)
    {
        var res = await _client.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Contains("<header>Lost</header>", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Files_have_the_same_types_and_headers_as_on_pagehaus()
    {
        var res = await _client.GetAsync("/style.css");
        Assert.Equal("text/css; charset=utf-8", res.Content.Headers.ContentType?.ToString());
        Assert.Equal("nosniff", res.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await _client.PostAsync("/style.css", new StringContent(""))).StatusCode);
    }

    [Fact]
    public async Task Forms_show_what_pagehaus_would_send()
    {
        var res = await _client.PostAsync("/_form/contact", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["name"] = "Ada <3", ["_gotcha"] = "", ["_redirect"] = "/thanks.html",
        }));
        var html = await res.Content.ReadAsStringAsync();
        Assert.Contains("The “contact” form", html);
        Assert.Contains("<th>name</th><td>Ada &lt;3</td>", html);
        Assert.DoesNotContain("_gotcha", html);
        Assert.Contains("href=\"/thanks.html\"", html);
    }

    [Fact]
    public async Task Saving_a_file_tells_open_pages_to_reload()
    {
        using var events = await _client.GetAsync(LiveReload.EventsPath, HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await events.Content.ReadAsStreamAsync());
        Assert.Equal(": listening", await reader.ReadLineAsync());
        await reader.ReadLineAsync();

        Write("style.css", "body{color:red}");
        var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("data: reload", line);
    }

    [Fact]
    public async Task Rules_in_redirects_send_missing_addresses_on_with_the_query_string()
    {
        var moved = await _client.GetAsync("/About-Us/?ref=mail");
        Assert.Equal(HttpStatusCode.MovedPermanently, moved.StatusCode);
        Assert.Equal("/about.html?ref=mail", moved.Headers.Location?.OriginalString);

        var later = await _client.GetAsync("/old/2019/post.html");
        Assert.Equal(HttpStatusCode.Found, later.StatusCode);
        Assert.Equal("/blog/2019/post.html", later.Headers.Location?.OriginalString);

        Assert.Equal("https://shop.example/", (await _client.GetAsync("/shop")).Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task A_rule_never_hides_a_file_but_covers_a_folder_without_an_index()
    {
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/style.css")).StatusCode);
        var folder = await _client.GetAsync("/moved/");
        Assert.Equal(HttpStatusCode.MovedPermanently, folder.StatusCode);
        Assert.Equal("/blog/", folder.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task The_redirects_file_itself_is_never_sent_and_hidden_files_stay_hidden()
    {
        var file = await _client.GetAsync("/_redirects");
        Assert.Equal(HttpStatusCode.NotFound, file.StatusCode);
        Assert.DoesNotContain("/about-us", await file.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/nothing-here")).StatusCode);
    }

    [Fact]
    public async Task Conditions_see_the_address_asked_for()
    {
        Assert.StartsWith("""<a href="/blog/" aria-current="page">Blog</a>""", await _client.GetStringAsync("/blog/post.html"));
    }

    [Fact]
    public async Task A_200_rule_shows_another_page_at_the_same_address()
    {
        Write("_redirects", "/app/* /index.html 200\n/ghost/* /nowhere.html 200");

        var app = await _client.GetAsync("/app/settings/profile?tab=2");
        Assert.Equal(HttpStatusCode.OK, app.StatusCode);
        Assert.Null(app.Headers.Location);
        var html = await app.Content.ReadAsStringAsync();
        Assert.Contains("<header>Home</header>", html);             // the page, with its includes
        Assert.Contains("<p>Hi</p>", html);

        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/style.css")).StatusCode);   // files are never rewritten
        var ghost = await _client.GetAsync("/ghost/x");            // a rewrite to nothing: not found, no further rules
        Assert.Equal(HttpStatusCode.NotFound, ghost.StatusCode);
        Assert.Contains("<header>Lost</header>", await ghost.Content.ReadAsStringAsync());
    }

    /// <summary>The page's text without the reload script, or the status and where it redirects.</summary>
    private async Task<string> SeeAsync(string path)
    {
        var res = await _client.GetAsync(path);
        return res.StatusCode == HttpStatusCode.OK
            ? (await res.Content.ReadAsStringAsync()).Split("<script>")[0]
            : $"{(int)res.StatusCode} {res.Headers.Location}".Trim();
    }

    [Fact]
    public async Task A_page_opens_without_its_extension()
    {
        Write("contact.html", "Contact <!--#echo var=\"DOCUMENT_URI\" -->");
        Write("contact.shtml", "second choice");
        Write("contact.htm", "third choice");
        Write("team.shtml", "Team");
        Write("team.htm", "second choice");
        Write("early.htm", "Early");
        Write("posts/v1.2 notes.html", "Notes");
        Write("readme.txt", "text");
        Write(".draft.html", "secret");
        Write(".blog/post.html", "secret");

        Assert.Equal("Contact /contact.html", await SeeAsync("/contact"));
        Assert.Equal("Contact /contact.html", await SeeAsync("/contact?ref=mail"));
        Assert.Equal("Contact /contact.html", await SeeAsync("/contact.html"));
        Assert.Equal("Team", await SeeAsync("/team"));
        Assert.Equal("Early", await SeeAsync("/early"));
        Assert.Equal("Notes", await SeeAsync("/posts/v1.2%20notes"));
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/contact"))).StatusCode);

        foreach (var missing in new[] { "/contact/", "/readme", "/404", "/contact%5C", "/.draft", "/.blog/post" })
            Assert.Equal("404", await SeeAsync(missing));
    }

    [Fact]
    public async Task Files_folders_and_rules_come_before_a_page_without_its_extension()
    {
        Write("contact.html", "Contact");
        Write("license", "the file itself");
        Write("license.html", "License page");
        Write("shop/index.html", "Shop folder");
        Write("shop.html", "Shop page");
        Write("notes/first.html", "First");       // folders without an index page
        Write("notes.html", "Notes page");
        Write("news/first.html", "First");
        Write("news.html", "News page");
        Write("team.html", "Team");
        Write("_redirects", "/team /contact.html\n/news /contact.html\n/hello /contact 200\n/slash /contact/ 200");

        Assert.Equal("the file itself", await SeeAsync("/license"));
        Assert.Equal("301 /shop/", await SeeAsync("/shop"));
        Assert.Equal("Notes page", await SeeAsync("/notes"));
        Assert.Equal("404", await SeeAsync("/notes/"));
        Assert.Equal("301 /news/", await SeeAsync("/news"));       // on to the rule
        Assert.Equal("301 /contact.html", await SeeAsync("/news/"));
        Assert.Equal("301 /contact.html", await SeeAsync("/team"));
        Assert.Equal("Contact", await SeeAsync("/hello"));         // a rewrite may leave .html out too
        Assert.Equal("404", await SeeAsync("/slash"));
    }
}
