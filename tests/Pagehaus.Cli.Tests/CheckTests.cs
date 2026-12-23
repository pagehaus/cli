using Pagehaus.Cli.Check;
using Pagehaus.Ssi;

namespace Pagehaus.Cli.Tests;

/// <summary>pagehaus check, on a site with one of everything that can go wrong.</summary>
public sealed class CheckTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("pagehaus-check").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Write(string rel, string content)
    {
        var path = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string Page(string body, string title = "Hi") =>
        $"""<!doctype html><html><head><title>{title}</title><meta name="description" content="A page"></head><body>{body}</body></html>""";

    private async Task<IReadOnlyList<Finding>> CheckAsync() => await new SiteChecker(new SsiProcessor()).CheckAsync(_root);

    private static Finding Single(IReadOnlyList<Finding> findings, string text) =>
        Assert.Single(findings, f => f.Message.Contains(text, StringComparison.Ordinal));

    [Fact]
    public async Task A_healthy_site_has_nothing_to_report()
    {
        Write("index.html", Page("""
            <a href="about.html">About</a> <a href="blog/">Blog</a> <a href="/blog">Blog</a>
            <img src="img/me.jpg" srcset="img/me.jpg 1x, img/me%402x.jpg 2x"> <a href="#top">Top</a>
            <a href="https://example.com/">Elsewhere</a> <a href="mailto:a@example.com">Mail</a> <a href="?page=2">Next</a>
            <form action="/_form/contact"></form>
            """));
        Write("about.html", Page("""<a href="./">Home</a> <link href="style.css" rel="stylesheet">"""));
        Write("blog/index.html", Page("""<a href="../index.html#x">Home</a>"""));
        Write("style.css", """body { background: url("img/me.jpg") } h1 { background: url(img/me@2x.jpg) } /* url(old.png) */""");
        Write("contact.html", Page("""<!-- Add a map: <img src="map.png"> -->"""));
        Write("img/me.jpg", "jpg");
        Write("img/me@2x.jpg", "jpg");
        Write(".git/config", "hidden, and not part of the site");

        Assert.Empty(await CheckAsync());
    }

    [Fact]
    public async Task Broken_links_are_reported_once_with_every_page_they_are_on()
    {
        Write("includes/header.html", """<nav><a href="/contact.html">Contact</a></nav>""");
        foreach (var page in new[] { "index.html", "about.html", "blog/post.html" })
            Write(page, Page("""<!--#include virtual="/includes/header.html" --><img src="logo.png">"""));

        var findings = await CheckAsync();
        var contact = Single(findings, "links to /contact.html, which doesn't exist");
        Assert.Equal(Severity.Problem, contact.Severity);
        Assert.Equal(["about.html", "blog/post.html", "index.html"], contact.Files.Order());
        // Missing from each page's own folder: one finding, as written in the pages.
        Assert.Equal(["about.html", "blog/post.html", "index.html"], Single(findings, "links to logo.png").Files.Order());
    }

    [Fact]
    public async Task Names_must_match_exactly_even_where_the_disk_does_not_care()
    {
        Write("img/Team.JPG", "jpg");
        Write("Includes/footer.html", "<footer>F</footer>");
        Write("index.html", Page("""<img src="img/team.jpg"><a href="IMG/Team.JPG">x</a><!--#include virtual="/includes/footer.html" -->"""));

        var findings = await CheckAsync();
        Assert.Contains("the file is named img/Team.JPG", Single(findings, "links to img/team.jpg").Message);
        Single(findings, "links to IMG/Team.JPG");
        Assert.Contains("the file is named Includes/footer.html", Single(findings, "includes /includes/footer.html").Message);
    }

    [Fact]
    public async Task Links_to_your_own_computer_and_failed_includes_are_problems()
    {
        Write("index.html", Page("""
            <img src="file:///C:/Users/me/photo.jpg"><a href="C:\site\about.html">x</a>
            <a href="http://localhost:8080/">x</a><a href="images\a.png">x</a><a href="../../up.html">x</a>
            <!--#include virtual="/missing.html" -->
            """));

        var findings = await CheckAsync();
        Assert.All(findings, f => Assert.Equal(Severity.Problem, f.Severity));
        Single(findings, "file:///C:/Users/me/photo.jpg, which is on your computer");
        Single(findings, @"C:\site\about.html, which is on your computer");
        Single(findings, "http://localhost:8080/, which is on your computer");
        Single(findings, "with \\ (backslash)");
        Single(findings, "outside the site");
        Single(findings, "a Server Side Include failed");
    }

    [Fact]
    public async Task Big_files_and_pages_without_a_title_or_description_are_warnings()
    {
        Write("index.html", "<!doctype html><html><head></head><body>No title</body></html>");
        Write("about.html", "<!doctype html><html><head><title>About</title></head><body></body></html>");
        Write("404.html", "<!doctype html><html><body>Not found pages don't need one</body></html>");
        Write("includes/part.html", "<p>A piece of a page, not a page</p>");
        using (var big = File.Create(Path.Combine(_root, "video.mp4"))) big.SetLength(SiteChecker.LargeFileBytes + 1);

        var findings = await CheckAsync();
        Assert.All(findings, f => Assert.Equal(Severity.Warning, f.Severity));
        Assert.Equal(["index.html"], Single(findings, "no <title>").Files);
        Assert.Equal(["about.html"], Single(findings, "no <meta name=\"description\">").Files);
        Assert.Equal(["video.mp4"], Single(findings, "over 25 MB").Files);
        Assert.Equal(3, findings.Count);
    }

    [Fact]
    public async Task The_command_fails_only_for_problems_unless_strict()
    {
        Write("index.html", "<!doctype html><html><body>no title</body></html>");
        var output = new StringWriter();
        Assert.Equal(0, await CheckCommand.RunAsync(_root, strict: false, output));
        Assert.Contains("warning: index.html: no <title>", output.ToString());
        Assert.Contains("0 problems, 1 warning.", output.ToString());
        Assert.Equal(1, await CheckCommand.RunAsync(_root, strict: true, new StringWriter()));

        Write("about.html", Page("""<a href="gone.html">x</a>"""));
        Assert.Equal(1, await CheckCommand.RunAsync(_root, strict: false, new StringWriter()));
    }

    [Fact]
    public async Task Counters_are_fine_unless_malformed()
    {
        Write("index.html", Page("""<p>Visitor <!--#counter --></p> <a href="bad.html">Bad</a>"""));
        Write("bad.html", Page("""<p>Visitor <!--#counter start="lots" --></p>"""));

        var finding = Assert.Single(await CheckAsync());
        Assert.Equal("bad.html", finding.Files.Single());
        Assert.Contains("Server Side Include failed", finding.Message);
    }

    [Fact]
    public async Task Guestbooks_are_fine_unless_malformed()
    {
        Write("index.html", Page("""<!--#guestbook --> <a href="bad.html">Bad</a>"""));
        Write("bad.html", Page("""<!--#guestbook website="yes" -->"""));

        var finding = Assert.Single(await CheckAsync());
        Assert.Equal("bad.html", finding.Files.Single());
        Assert.Contains("Server Side Include failed", finding.Message);
    }

    [Fact]
    public async Task Links_a_redirect_covers_are_fine_and_problems_in_the_file_are_reported()
    {
        Write("index.html", Page("""<a href="/about-us">About</a> <a href="/old/2019/post">Post</a> <a href="/gone.html">Gone</a>"""));
        Write("about.html", Page("About"));
        Write("_redirects", "/about-us /about.html\n/old/* /blog/:splat\n/a /b 307\n/x /y\n/y /x\n/shop https://shop.example/");

        var findings = await CheckAsync();
        Assert.Equal(["index.html"], Single(findings, "links to /gone.html, which doesn't exist").Files);
        Assert.DoesNotContain(findings, f => f.Message.Contains("/about-us") || f.Message.Contains("/old/2019"));

        var status = Single(findings, "line 3: The status must be 301");
        Assert.Equal(Severity.Problem, status.Severity);
        Assert.Equal([RedirectRules.FileName], status.Files);
        Assert.Contains("The line is skipped.", status.Message);
        Assert.Equal(Severity.Problem, Single(findings, "line 4: The redirects go round in a circle").Severity);
        Assert.Equal(Severity.Warning, Single(findings, "line 6 sends visitors to another website").Severity);
    }

    [Fact]
    public async Task A_link_with_the_wrong_case_is_still_reported_when_a_rule_could_catch_it()
    {
        Write("index.html", Page("""<a href="/About.html">About</a>"""));
        Write("about.html", Page("About"));
        Write("_redirects", "/* /");
        Assert.Contains("the case must match", Assert.Single(await CheckAsync()).Message);
    }

    [Fact]
    public async Task Conditions_are_checked_in_every_branch()
    {
        // The menu shows the missing file only on a page that isn't there, so processing the pages never reaches it.
        Write("includes/nav.html", """
            <nav>
            <!--#if expr="$DOCUMENT_URI = /shop.html" --><!--#include virtual="/includes/cart.html" --><!--#endif -->
            <!--#if expr="v('DOCUMENT_URI') == '/'" -->Home<!--#endif -->
            </nav>
            """);
        Write("index.html", Page("""<!--#include virtual="/includes/nav.html" -->"""));

        var findings = await CheckAsync();
        Assert.Equal(["includes/nav.html"], Single(findings, "/includes/cart.html").Files);
        Assert.StartsWith("line 2: ", Single(findings, "/includes/cart.html").Message);
        Assert.StartsWith("line 3: ", Single(findings, "newer syntax").Message);
    }

    [Fact]
    public async Task A_single_page_app_rule_covers_its_addresses_and_its_page_must_exist()
    {
        Write("index.html", Page("""<a href="/dashboard/settings">Settings</a>"""));
        Write("_redirects", "/* /index.html 200");
        Assert.Empty(await CheckAsync());                          // /dashboard/settings is the app's: not broken

        Write("_redirects", "/* /app.html 200");
        Assert.Contains("line 1: /app.html doesn't exist", Assert.Single(await CheckAsync()).Message);
    }

    [Fact]
    public async Task Links_without_the_extension_are_fine_except_with_a_slash()
    {
        Write("contact.html", Page("Contact"));
        Write("team.shtml", Page("Team"));
        Write("old.htm", Page("Old"));
        Write("404.html", Page("Lost"));
        Write("blog.html", Page("Blog"));
        Write("blog/first.html", Page("""<a href="../contact">Contact</a> <a href="second">Next</a>"""));
        Write("blog/second.html", Page("Second"));
        Write(".draft.html", Page("Draft"));
        Write("index.html", Page("""
            <a href="/contact">a</a> <a href="contact?a=1#map">b</a> <a href="/team">c</a> <a href="/old">d</a>
            <a href="/blog">e</a> <a href="/blog/first">f</a>
            """));
        Assert.Empty(await CheckAsync());

        Write("index.html", Page("""
            <a href="/contact/">a</a> <a href="/404">b</a> <a href="/.draft">c</a> <a href="/gone">d</a>
            <a href="/blog/">e</a> <a href="/Contact">f</a>
            """));
        var findings = await CheckAsync();
        foreach (var link in new[] { "/contact/", "/404", "/.draft", "/gone", "/blog/" })
            Single(findings, $"links to {link}, which doesn't exist");
        Single(findings, "links to /Contact, but the file is named contact.html");
        Assert.Equal(6, findings.Count);
    }

    [Fact]
    public async Task Rules_come_before_pages_without_their_extension()
    {
        Write("contact.html", Page("Contact"));
        Write("a.html", Page("A"));
        Write("blog.html", Page("Blog"));
        Write("blog/first.html", Page("First"));
        Write("index.html", Page("""<a href="/blog/">Blog</a> <a href="/CONTACT">Contact</a>"""));
        Write("_redirects", "/blog /blog.html\n/contact /contact.html\n/hello /contact 200\n/slash /contact/ 200\n/a /b\n/b /a");

        var findings = await CheckAsync();
        Single(findings, "line 4: /contact/ doesn't exist");
        Single(findings, "line 5: The redirects go round in a circle");   // a.html doesn't stop it: the rule is first
        Assert.All(findings, f => Assert.Equal([RedirectRules.FileName], f.Files));   // the links are covered by rules
    }

    [Fact]
    public async Task Includes_need_the_whole_file_name()
    {
        Write("footer.html", "<footer>F</footer>");
        Write("index.html", Page("""<!--#include virtual="/footer" -->"""));
        Assert.NotEmpty(await CheckAsync());
    }
}
