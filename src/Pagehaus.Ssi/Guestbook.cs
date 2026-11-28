using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Pagehaus.Ssi;

/// <summary>One approved guestbook message, as the host stores it.</summary>
public sealed record GuestbookEntry(string Name, string Message, DateTimeOffset At);

/// <summary>What <c>#guestbook</c> asks the host for: one page of a book's approved messages, newest first.</summary>
public sealed record GuestbookQuery(string Book, int Skip, int Take);

/// <summary>The host's answer: the messages to show, and whether there are older ones.</summary>
public sealed record GuestbookData(IReadOnlyList<GuestbookEntry> Entries, bool HasOlder);

/// <summary>
/// <c>&lt;!--#guestbook --&gt;</c>: a form to sign and the messages so far. The library builds the HTML; where messages
/// are kept, and the posting itself (to <c>/_guestbook/{book}</c>), are the host's. Every value shown is HTML-encoded,
/// messages are never given links, and style attributes are parsed into fixed values as the counter's are.
/// </summary>
public sealed partial class GuestbookStyle
{
    public const string DefaultBook = "main";
    public const int DefaultShow = 50;
    public const int MaxShow = 200;
    public const int MaxLabel = 40;
    public const int MaxName = 40;
    public const int MaxMessage = 1000;

    /// <summary>The query string the host adds when it sends the visitor back after posting, and the paging links use.</summary>
    public const string NoticeParameter = "guestbook";
    public const string BookParameter = "guestbook-name";
    public const string PageParameter = "guestbook-page";

    /// <summary>What the host can tell the visitor after posting (the value of <see cref="NoticeParameter"/>).</summary>
    public static readonly IReadOnlyList<string> Notices = ["thanks", "pending", "full", "slow", "invalid"];

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,38}[a-z0-9])?$")]
    private static partial Regex BookName();

    public string Book { get; private init; } = DefaultBook;
    public int Show { get; private init; } = DefaultShow;
    public string Button { get; private init; } = "Sign the guestbook";
    public string NameLabel { get; private init; } = "Name";
    public string MessageLabel { get; private init; } = "Message";
    public string Thanks { get; private init; } = "Thanks for signing!";
    public bool Box { get; private init; }
    public string? Color { get; private init; }
    public string? Background { get; private init; }
    public string? Border { get; private init; }
    public string? Size { get; private init; }
    public string? Font { get; private init; }
    public bool Rounded { get; private init; }

    /// <summary>The anchor the guestbook sits at, so posting and paging come back to it: "guestbook" or "guestbook-party".</summary>
    public string Anchor => Book == DefaultBook ? "guestbook" : "guestbook-" + Book;

    public static bool IsBookName(string value) => BookName().IsMatch(value);

    /// <summary>The style the attributes describe, or null if any of them is unknown, malformed or out of place.</summary>
    public static GuestbookStyle? Parse(IReadOnlyList<(string Name, string Value)> attrs)
    {
        string book = DefaultBook, button = "Sign the guestbook", nameLabel = "Name", messageLabel = "Message", thanks = "Thanks for signing!";
        int show = DefaultShow;
        string? theme = null, color = null, background = null, border = null, size = null, font = null;
        bool? rounded = null;
        static bool Label(string v) => v.Trim().Length > 0 && v.Length <= MaxLabel;
        foreach (var (name, value) in attrs)
        {
            switch (name)
            {
                case "name" when IsBookName(value): book = value; break;
                case "show" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= MaxShow: show = n; break;
                case "button" when Label(value): button = value.Trim(); break;
                case "name_label" when Label(value): nameLabel = value.Trim(); break;
                case "message_label" when Label(value): messageLabel = value.Trim(); break;
                case "thanks" when value.Trim().Length > 0 && value.Length <= 100: thanks = value.Trim(); break;
                case "theme" when value is "box" or "none": theme = value; break;
                case "color" when CounterStyle.ParseColor(value) is { } c: color = c; break;
                case "background" when CounterStyle.ParseColor(value) is { } c: background = c; break;
                case "border" when value == "none" || CounterStyle.ParseColor(value) is not null:
                    border = value == "none" ? "none" : CounterStyle.ParseColor(value);
                    break;
                case "size" when CounterStyle.ParseSizeValue(value) is { } px: size = px; break;
                case "font" when CounterStyle.FontStack(value) is not null: font = value; break;
                case "corners" when value is "square" or "rounded": rounded = value == "rounded"; break;
                // Unknown attributes are errors, so new ones can be added without changing existing pages.
                default: return null;
            }
        }
        // The look only means something in the box.
        if (theme != "box" && ((color ?? background ?? border ?? size ?? font) is not null || rounded is not null)) return null;
        return new GuestbookStyle
        {
            Book = book, Show = show, Button = button, NameLabel = nameLabel, MessageLabel = messageLabel, Thanks = thanks,
            Box = theme == "box", Color = color, Background = background, Border = border, Size = size, Font = font,
            Rounded = rounded ?? false,
        };
    }

    /// <summary>Which page of messages the visitor asked for (1 is the newest), from the query string.</summary>
    public int PageFrom(string queryString)
    {
        var q = Query(queryString);
        if ((q.GetValueOrDefault(BookParameter) ?? DefaultBook) != Book) return 1;
        return int.TryParse(q.GetValueOrDefault(PageParameter), NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is >= 1 and <= 10_000 ? p : 1;
    }

    /// <summary>The notice to show after posting to this book, from the query string the host sent the visitor back with.</summary>
    public string? NoticeFrom(string queryString)
    {
        var q = Query(queryString);
        if ((q.GetValueOrDefault(BookParameter) ?? DefaultBook) != Book) return null;
        return q.GetValueOrDefault(NoticeParameter) is { } n && Notices.Contains(n) ? n : null;
    }

    /// <param name="pagePath">The page's own address, where the visitor comes back to after signing.</param>
    /// <param name="shownAt">When the form was made, sent with it: posting within seconds of it is a bot's speed.</param>
    /// <param name="reportUrl">Where to report the guestbook, or null for no link (a preview).</param>
    public string Render(GuestbookData data, int page, string? notice, string pagePath, DateTimeOffset shownAt, string? reportUrl)
    {
        static string E(string s) => WebUtility.HtmlEncode(s);
        var sb = new StringBuilder();
        sb.Append("<section class=\"pagehaus-guestbook\" id=\"").Append(Anchor).Append('"');
        if (Box) sb.Append(" style=\"").Append(BoxCss()).Append('"');
        sb.Append('>');

        if (notice is not null)
        {
            var text = notice switch
            {
                "thanks" => Thanks,
                "pending" => "Thanks! Your message will appear once it's approved.",
                "full" => "This guestbook can't take more messages this month. Please try again next month.",
                "slow" => "Too many messages at once. Please wait a few minutes and try again.",
                _ => "Please fill in your name and a message.",
            };
            sb.Append("<p class=\"pagehaus-guestbook-notice\" role=\"status\">").Append(E(text)).Append("</p>");
        }

        sb.Append("<form class=\"pagehaus-guestbook-form\" method=\"post\" action=\"/_guestbook/").Append(Book).Append("\">")
            .Append("<input type=\"hidden\" name=\"_page\" value=\"").Append(E(pagePath)).Append("\">")
            .Append("<input type=\"hidden\" name=\"_t\" value=\"").Append(shownAt.ToUnixTimeSeconds()).Append("\">")
            // A field people never see: bots fill in every field they find.
            .Append("<p style=\"position:absolute;left:-10000px\" aria-hidden=\"true\"><label>Leave this empty <input name=\"_gotcha\" tabindex=\"-1\" autocomplete=\"off\"></label></p>")
            .Append("<p><label>").Append(E(NameLabel)).Append("<br><input name=\"name\" maxlength=\"").Append(MaxName).Append("\" size=\"30\" required></label></p>")
            .Append("<p><label>").Append(E(MessageLabel)).Append("<br><textarea name=\"message\" maxlength=\"").Append(MaxMessage).Append("\" rows=\"5\" cols=\"40\" required></textarea></label></p>")
            .Append("<p><button>").Append(E(Button)).Append("</button></p></form>");

        if (data.Entries.Count == 0 && page == 1)
            sb.Append("<p class=\"pagehaus-guestbook-empty\">No messages yet.</p>");
        else
        {
            sb.Append("<div class=\"pagehaus-guestbook-entries\">");
            foreach (var entry in data.Entries)
            {
                sb.Append("<article class=\"pagehaus-guestbook-entry\"><p class=\"pagehaus-guestbook-meta\"><strong class=\"pagehaus-guestbook-name\">")
                    .Append(E(entry.Name)).Append("</strong> · <time datetime=\"")
                    .Append(entry.At.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append("\">")
                    .Append(entry.At.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append("</time></p>")
                    // Text only: an address in a message stays text, never a link.
                    .Append("<p class=\"pagehaus-guestbook-message\">")
                    .Append(E(entry.Message.Replace("\r\n", "\n")).Replace("\n", "<br>")).Append("</p></article>");
            }
            sb.Append("</div>");
        }

        if (page > 1 || data.HasOlder)
        {
            sb.Append("<p class=\"pagehaus-guestbook-pages\">");
            if (page > 1) sb.Append("<a href=\"").Append(E(PageLink(page - 1))).Append("\">Newer messages</a>");
            if (page > 1 && data.HasOlder) sb.Append(" · ");
            if (data.HasOlder) sb.Append("<a href=\"").Append(E(PageLink(page + 1))).Append("\">Older messages</a>");
            sb.Append("</p>");
        }
        if (reportUrl is not null)
            sb.Append("<p class=\"pagehaus-guestbook-report\"><small><a href=\"").Append(E(reportUrl)).Append("\" rel=\"nofollow\">Report</a></small></p>");
        sb.Append("</section>");
        return sb.ToString();
    }

    private string PageLink(int page) =>
        "?" + (Book == DefaultBook ? "" : BookParameter + "=" + Book + "&") + PageParameter + "=" + page.ToString(CultureInfo.InvariantCulture) + "#" + Anchor;

    private string BoxCss()
    {
        var css = new StringBuilder("display:block;padding:1em;");
        css.Append("color:").Append(Color ?? "inherit").Append(';');
        css.Append("background:").Append(Background ?? "transparent").Append(';');
        css.Append(Border == "none" ? "border:0;" : $"border:2px solid {Border ?? "currentColor"};");
        css.Append("border-radius:").Append(Rounded ? "0.5em" : "0").Append(';');
        if (Font is not null) css.Append("font-family:").Append(CounterStyle.FontStack(Font)).Append(';');
        if (Size is not null) css.Append("font-size:").Append(Size).Append(';');
        return css.ToString().TrimEnd(';');
    }

    private static Dictionary<string, string> Query(string queryString)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in queryString.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            var key = Uri.UnescapeDataString(eq < 0 ? part : part[..eq]);
            var value = eq < 0 ? "" : Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
            result.TryAdd(key, value);
        }
        return result;
    }
}
