using Pagehaus.Ssi;

namespace Pagehaus.Ssi.Tests;

public sealed class GuestbookTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ph-gb").FullName;
    private readonly SsiProcessor _ssi = new();
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private readonly List<GuestbookQuery> _asked = [];

    private Task<string> Run(string content, string query = "", IReadOnlyList<GuestbookEntry>? entries = null, bool older = false,
        bool hook = true, string? report = "https://pagehaus.app/report?site=demo") =>
        _ssi.ProcessAsync(content, new SsiContext
        {
            SiteRoot = _root, DocumentPath = "guestbook.html", RequestPath = "/guestbook.html", QueryString = query, Now = Now,
            ReportUrl = report,
            Guestbook = hook
                ? q => { _asked.Add(q); return ValueTask.FromResult(new GuestbookData(entries ?? [], older)); }
                : null,
        });

    [Fact]
    public async Task The_default_guestbook_has_a_form_that_posts_back_and_says_when_its_empty()
    {
        var html = await Run("<!--#guestbook -->");
        Assert.Contains("<section class=\"pagehaus-guestbook\" id=\"guestbook\">", html);
        Assert.Contains("action=\"/_guestbook/main\"", html);
        Assert.Contains("name=\"_page\" value=\"/guestbook.html\"", html);
        Assert.Contains($"name=\"_t\" value=\"{Now.ToUnixTimeSeconds()}\"", html);
        Assert.Contains("name=\"_gotcha\"", html);
        Assert.Contains("<button>Sign the guestbook</button>", html);
        Assert.Contains("No messages yet.", html);
        Assert.Contains("href=\"https://pagehaus.app/report?site=demo\" rel=\"nofollow\">Report</a>", html);
        Assert.Equal(new GuestbookQuery("main", 0, 50), Assert.Single(_asked));
    }

    [Fact]
    public async Task Messages_are_encoded_text_and_addresses_never_become_links()
    {
        var html = await Run("<!--#guestbook -->", entries:
        [
            new("<b>Ann</b>", "Lovely site!\nVisit https://spam.example and <a href=\"https://x.example\">this</a>", Now.AddDays(-1)),
        ]);
        Assert.Contains("<strong class=\"pagehaus-guestbook-name\">&lt;b&gt;Ann&lt;/b&gt;</strong>", html);
        Assert.Contains("Lovely site!<br>Visit https://spam.example and &lt;a href=&quot;https://x.example&quot;&gt;this&lt;/a&gt;", html);
        Assert.DoesNotContain("href=\"https://spam.example", html);
        Assert.DoesNotContain("href=\"https://x.example", html);
        Assert.Contains("<time datetime=\"2026-11-27\">2026-11-27</time>", html);
        Assert.DoesNotContain("No messages yet.", html);
    }

    [Fact]
    public async Task Paging_asks_for_the_right_messages_and_links_both_ways()
    {
        var entries = new GuestbookEntry[] { new("A", "a", Now) };
        var html = await Run("<!--#guestbook show=\"10\" -->", "?guestbook-page=3", entries, older: true);
        Assert.Equal(new GuestbookQuery("main", 20, 10), Assert.Single(_asked));
        Assert.Contains("href=\"?guestbook-page=2#guestbook\">Newer messages</a> · <a href=\"?guestbook-page=4#guestbook\">Older messages</a>", html);

        var first = await Run("<!--#guestbook -->", "", entries, older: false);
        Assert.DoesNotContain("pagehaus-guestbook-pages", first);
    }

    [Fact]
    public async Task A_named_book_keeps_its_own_address_paging_and_notices()
    {
        var html = await Run("<!--#guestbook name=\"party\" -->", "?guestbook-name=party&guestbook-page=2&guestbook=pending", older: true);
        Assert.Contains("id=\"guestbook-party\"", html);
        Assert.Contains("action=\"/_guestbook/party\"", html);
        Assert.Equal("party", _asked[0].Book);
        Assert.Equal(50, _asked[0].Skip);
        Assert.Contains("Your message will appear once it&#39;s approved.", html);
        Assert.Contains("href=\"?guestbook-name=party&amp;guestbook-page=3#guestbook-party\"", html);

        // The main book on the same page ignores the other book's page and notice.
        var main = await Run("<!--#guestbook -->", "?guestbook-name=party&guestbook-page=2&guestbook=pending");
        Assert.DoesNotContain("pagehaus-guestbook-notice", main);
        Assert.Equal(0, _asked[^1].Skip);
    }

    [Theory]
    [InlineData("thanks", "Thanks for signing!")]
    [InlineData("pending", "once it&#39;s approved")]
    [InlineData("full", "can&#39;t take more messages this month")]
    [InlineData("slow", "Too many messages at once")]
    [InlineData("invalid", "Please fill in your name and a message.")]
    public async Task Notices_after_posting(string notice, string text) =>
        Assert.Contains(text, await Run("<!--#guestbook -->", "?guestbook=" + notice));

    [Fact]
    public async Task Unknown_notices_are_ignored()
    {
        Assert.DoesNotContain("pagehaus-guestbook-notice", await Run("<!--#guestbook -->", "?guestbook=<script>"));
    }

    [Fact]
    public async Task Labels_can_be_changed_and_are_shown_as_text()
    {
        var html = await Run("<!--#guestbook button=\"Firmar\" name_label=\"Nombre\" message_label=\"Mensaje\" thanks=\"¡Gracias <3!\" -->", "?guestbook=thanks");
        Assert.Contains("<button>Firmar</button>", html);
        Assert.Contains("Nombre<br><input", html);
        Assert.Contains("Mensaje<br><textarea", html);
        Assert.Contains("Gracias &lt;3!", html); // "¡" comes out as a character reference, which browsers show the same
    }

    [Fact]
    public async Task The_box_theme_takes_the_counters_style_attributes()
    {
        var html = await Run("<!--#guestbook theme=\"box\" color=\"#333\" background=\"lightyellow\" border=\"hotpink\" font=\"serif\" size=\"large\" corners=\"rounded\" -->");
        Assert.Contains("style=\"display:block;padding:1em;color:#333;background:lightyellow;border:2px solid hotpink;border-radius:0.5em;font-family:Georgia,'Times New Roman',serif;font-size:1.6em\"", html);
    }

    [Theory]
    [InlineData("<!--#guestbook name=\"Party\" -->")]
    [InlineData("<!--#guestbook name=\"a b\" -->")]
    [InlineData("<!--#guestbook name=\"x\\\"><script>\" -->")]
    [InlineData("<!--#guestbook show=\"0\" -->")]
    [InlineData("<!--#guestbook show=\"201\" -->")]
    [InlineData("<!--#guestbook button=\"\" -->")]
    [InlineData("<!--#guestbook button=\"a very very very long button label that goes on\" -->")]
    [InlineData("<!--#guestbook theme=\"disco\" -->")]
    [InlineData("<!--#guestbook color=\"red\" -->")] // a look without the box
    [InlineData("<!--#guestbook theme=\"box\" color=\"red;background:url(x)\" -->")]
    [InlineData("<!--#guestbook theme=\"box\" size=\"9000\" -->")]
    [InlineData("<!--#guestbook website=\"yes\" -->")]
    public async Task Malformed_directives_are_errors(string directive) =>
        Assert.Equal("[an error occurred while processing this directive]", await Run(directive));

    [Fact]
    public async Task Without_the_hosts_guestbook_it_is_an_error()
    {
        Assert.Equal("[an error occurred while processing this directive]", await Run("<!--#guestbook -->", hook: false));
    }

    [Fact]
    public async Task Without_a_report_address_there_is_no_report_link()
    {
        Assert.DoesNotContain("Report", await Run("<!--#guestbook -->", report: null));
    }
}
