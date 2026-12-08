using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Tune.Core.YtMusic;

/// <summary>
/// A signed-in YouTube Music session, taken from music.youtube.com after the user signs in in a browser window:
/// its cookies plus the page's VISITOR_DATA, DATASYNC_ID and SESSION_INDEX (the same values Metrolist keeps).
/// Requests are signed like the website signs them: Cookie + "SAPISIDHASH ts_sha1(ts SAPISID origin)".
/// </summary>
public sealed record YtSession(
    string Cookie,
    string VisitorData,
    string DataSyncId = "",
    string AuthUser = "0",
    string? Name = null,
    string? Handle = null,
    string? PhotoUrl = null)
{
    public const string Origin = "https://music.youtube.com";

    private static readonly string[] SapisidNames = ["SAPISID", "__Secure-3PAPISID", "__Secure-1PAPISID"];

    /// <summary>The cookie that signs requests; null when the cookies are not from a signed-in page.</summary>
    public string? Sapisid
    {
        get
        {
            var cookies = ParseCookies(Cookie);
            return SapisidNames.Select(n => cookies.GetValueOrDefault(n)).FirstOrDefault(v => !string.IsNullOrEmpty(v));
        }
    }

    public bool IsValid => Sapisid is not null && !string.IsNullOrWhiteSpace(VisitorData);

    /// <summary>A brand channel picked on the website: DATASYNC_ID is "channel||account" then (sent as onBehalfOfUser).</summary>
    public string? OnBehalfOf
    {
        get
        {
            var parts = DataSyncId.Split("||", StringSplitOptions.None);
            return parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0 ? parts[0] : null;
        }
    }

    public string AuthorizationHeader(DateTimeOffset now, string origin = Origin)
    {
        var ts = now.ToUnixTimeSeconds();
        var hash = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes($"{ts} {Sapisid} {origin}")));
        return $"SAPISIDHASH {ts}_{hash}";
    }

    public static Dictionary<string, string> ParseCookies(string cookie)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in cookie.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0) map[part[..eq]] = part[(eq + 1)..];
        }
        return map;
    }

    public string ToJson() => JsonSerializer.Serialize(this);

    public static YtSession? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<YtSession>(json) is { IsValid: true } s ? s : null; }
        catch (JsonException) { return null; }
    }
}

/// <summary>Where the session is kept between runs (Windows: DPAPI-encrypted file; tests: memory).</summary>
public interface IYtSessionStore
{
    YtSession? Load();
    void Save(YtSession? session);
}
