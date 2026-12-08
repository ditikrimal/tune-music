using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Tune.Core.Util;

namespace Tune.Core.YtMusic;

/// <summary>
/// Client for YouTube Music's internal "InnerTube" API. Anonymous by default; with a <see cref="Session"/>
/// (YouTube Music sign-in) every request is signed like the website's, so Home, radios and up-next are yours.
/// </summary>
public sealed class InnerTubeClient(HttpClient http)
{
    private const string BaseUrl = "https://music.youtube.com/youtubei/v1/";
    public const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Safari/537.36";

    // ytmusicapi convention: a WEB_REMIX version dated about a week ago is always accepted.
    public static readonly string ClientVersion =
        "1." + DateTime.UtcNow.AddDays(-7).ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".01.00";

    private string? _visitorData;
    private volatile YtSession? _session;

    /// <summary>The signed-in YouTube Music session, or null (anonymous).</summary>
    public YtSession? Session
    {
        get => _session;
        set => _session = value is { IsValid: true } ? value : null;
    }

    public bool SignedIn => _session is not null;

    /// <summary>YouTube refused the saved sign-in (it expired or was signed out elsewhere).</summary>
    public event Action? SessionRejected;

    public async Task<JsonNode> PostAsync(string endpoint, JsonObject body, CancellationToken ct = default)
    {
        var session = _session;
        try
        {
            return await SendAsync(endpoint, body, session, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException e) when (session is not null && e.StatusCode is HttpStatusCode.Unauthorized)
        {
            Log.Warn($"YouTube Music sign-in rejected ({endpoint}); continuing signed out", e);
            if (ReferenceEquals(_session, session)) _session = null;
            SessionRejected?.Invoke();
            return await SendAsync(endpoint, body, null, ct).ConfigureAwait(false);
        }
    }

    private async Task<JsonNode> SendAsync(string endpoint, JsonObject body, YtSession? session, CancellationToken ct)
    {
        var user = new JsonObject();
        if (session?.OnBehalfOf is { } page) user["onBehalfOfUser"] = page;
        var payload = new JsonObject
        {
            ["context"] = new JsonObject
            {
                ["client"] = new JsonObject
                {
                    ["clientName"] = "WEB_REMIX",
                    ["clientVersion"] = ClientVersion,
                    ["hl"] = "en",
                    ["gl"] = "NP",
                },
                ["user"] = user,
            },
        };
        foreach (var (key, value) in body)
            payload[key] = value?.DeepClone();

        using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + endpoint + "?prettyPrint=false")
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("Origin", YtSession.Origin);
        req.Headers.Referrer = new Uri("https://music.youtube.com/");
        req.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue("en"));
        if (session is not null) Sign(req, session);
        else if (_visitorData is { } visitor) req.Headers.TryAddWithoutValidation("X-Goog-Visitor-Id", visitor);

        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var node = JsonNode.Parse(text) ?? new JsonObject();
        // continuations are only honoured when the anonymous visitor id is echoed back
        if (session is null) _visitorData ??= node.Str("responseContext", "visitorData");
        return node;
    }

    /// <summary>A signed GET to YouTube's playback statistics (what adds a song to your YouTube history).</summary>
    public async Task<bool> PingStatsAsync(string url, CancellationToken ct = default)
    {
        if (_session is not { } session) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !(uri.Host.EndsWith(".youtube.com", StringComparison.Ordinal) || uri.Host == "youtube.com") ||
            !uri.AbsolutePath.StartsWith("/api/stats/", StringComparison.Ordinal))
            return false;
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("Origin", YtSession.Origin);
        req.Headers.Referrer = new Uri("https://music.youtube.com/");
        req.Headers.TryAddWithoutValidation("X-YouTube-Client-Name", "67");
        req.Headers.TryAddWithoutValidation("X-YouTube-Client-Version", ClientVersion);
        Sign(req, session);
        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        return resp.IsSuccessStatusCode;
    }

    private static void Sign(HttpRequestMessage req, YtSession session)
    {
        req.Headers.TryAddWithoutValidation("Cookie", session.Cookie);
        req.Headers.TryAddWithoutValidation("Authorization", session.AuthorizationHeader(DateTimeOffset.UtcNow));
        req.Headers.TryAddWithoutValidation("X-Origin", YtSession.Origin);
        req.Headers.TryAddWithoutValidation("X-Goog-AuthUser", session.AuthUser);
        req.Headers.TryAddWithoutValidation("X-Goog-Visitor-Id", session.VisitorData);
    }
}
