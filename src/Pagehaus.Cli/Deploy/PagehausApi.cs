using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pagehaus.Cli.Deploy;

/// <summary>The Pagehaus API (https://pagehaus.app/help/api) as far as the tool needs it.</summary>
public sealed class PagehausApi(HttpClient http) : IDisposable
{
    public static PagehausApi Create(string token, string? baseUrl = null)
    {
        var http = new HttpClient { BaseAddress = new Uri((baseUrl ?? Config.Url) + "/api/v1/"), Timeout = TimeSpan.FromMinutes(30) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("pagehaus-cli", Cli.Version));
        return new PagehausApi(http);
    }

    public Task<TokenInfo> MeAsync() => SendAsync(new HttpRequestMessage(HttpMethod.Get, "me"), ApiJson.Default.TokenInfo);

    public Task<List<SiteInfo>> SitesAsync() => SendAsync(new HttpRequestMessage(HttpMethod.Get, "sites"), ApiJson.Default.ListSiteInfo);

    public Task<ZipResult> UploadZipAsync(string site, Stream zip, bool dryRun, bool delete = false) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Post, $"sites/{Uri.EscapeDataString(site)}/zip?path=/{(dryRun ? "&dry=1" : "")}{(delete ? "&delete=1" : "")}")
        {
            Content = new StreamContent(zip) { Headers = { ContentType = new MediaTypeHeaderValue("application/zip") } },
        }, ApiJson.Default.ZipResult);

    public Task<SiteInfo> CreateSiteAsync(string name) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Post, "sites") { Content = JsonContent.Create(new CreateSite(name), ApiJson.Default.CreateSite) },
            ApiJson.Default.SiteInfo);

    public Task<UsageInfo> UsageAsync(string site) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Get, $"sites/{Uri.EscapeDataString(site)}/usage"), ApiJson.Default.UsageInfo);

    /// <summary>The site's files as a zip (without hidden ones), copied into <paramref name="destination"/>.</summary>
    public async Task DownloadZipAsync(string site, Stream destination)
    {
        using var res = await SendRawAsync(new HttpRequestMessage(HttpMethod.Get, $"sites/{Uri.EscapeDataString(site)}/zip"));
        try
        {
            await res.Content.CopyToAsync(destination);
        }
        catch (HttpRequestException e)
        {
            throw new CliException($"The download from {http.BaseAddress?.GetLeftPart(UriPartial.Authority)} broke off: {e.Message}");
        }
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage request, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
    {
        using var res = await SendRawAsync(request);
        return await res.Content.ReadFromJsonAsync(type) ?? throw new CliException("Pagehaus sent an empty answer.");
    }

    /// <summary>A successful response, its body not yet read; anything else is a <see cref="CliException"/> saying why.</summary>
    private async Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage request)
    {
        HttpResponseMessage res;
        try
        {
            res = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        }
        catch (HttpRequestException e)
        {
            throw new CliException($"Couldn't reach {http.BaseAddress?.GetLeftPart(UriPartial.Authority)}: {e.Message}");
        }
        if (res.IsSuccessStatusCode) return res;
        using (res)
        {
            var message = await ErrorAsync(res);
            throw new CliException(res.StatusCode switch
            {
                HttpStatusCode.Unauthorized => $"Your token wasn't accepted ({message}). Run pagehaus login with a new one.",
                _ => message,
            });
        }
    }

    private static async Task<string> ErrorAsync(HttpResponseMessage res)
    {
        try
        {
            if (await res.Content.ReadFromJsonAsync(ApiJson.Default.ApiError) is { Error.Length: > 0 } e) return e.Error;
        }
        catch (JsonException)
        {
            // not the API's error format (a proxy's page, say)
        }
        return $"Pagehaus answered {(int)res.StatusCode} {res.ReasonPhrase}.";
    }

    public void Dispose() => http.Dispose();
}

public sealed record TokenInfo(string Token, string Access, string? Site, DateTime? Expires, string Plan);
public sealed record SiteInfo(string Name, string Url, bool Suspended);
public sealed record ZipResult(List<string> Extracted, List<string> Replaced, List<RemovedFile> Removed, string? Stripped, bool DryRun,
    List<string>? Deleted = null);
public sealed record RemovedFile(string Path, string Reason);
public sealed record ApiError(string Error);
public sealed record CreateSite(string Name);
public sealed record UsageInfo(string Plan, Amount Storage, Amount FilesAndFolders, TrafficInfo Traffic);
public sealed record Amount(long Used, long Limit);
public sealed record TrafficInfo(long ThisSiteThisMonth, long AccountThisMonth, long Limit);

[JsonSerializable(typeof(TokenInfo))]
[JsonSerializable(typeof(List<SiteInfo>))]
[JsonSerializable(typeof(ZipResult))]
[JsonSerializable(typeof(ApiError))]
[JsonSerializable(typeof(SiteInfo))]
[JsonSerializable(typeof(CreateSite))]
[JsonSerializable(typeof(UsageInfo))]
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
internal sealed partial class ApiJson : JsonSerializerContext;
