using System.Globalization;
using System.Text.Json.Nodes;
using Tune.Core.Util;

namespace Tune.Core.YtMusic;

/// <summary>
/// YouTube Music sign-in: keeps the session (in <see cref="IYtSessionStore"/>), installs it on the InnerTube client
/// and tells YouTube what you played, so your YouTube history and recommendations follow Tune.
/// Streams are still resolved anonymously (yt-dlp / NewPipe); only browsing, radio and play reports are signed.
/// </summary>
public sealed class YtAccount
{
    private readonly InnerTubeClient _client;
    private readonly IYtSessionStore _store;

    public YtAccount(InnerTubeClient client, IYtSessionStore store)
    {
        _client = client;
        _store = store;
        _client.Session = store.Load();
        _client.SessionRejected += () =>
        {
            _store.Save(null);
            Changed?.Invoke();
        };
    }

    public YtSession? Session => _client.Session;
    public bool IsSignedIn => _client.SignedIn;

    /// <summary>Sign-in or sign-out (also when YouTube refuses a saved sign-in).</summary>
    public event Action? Changed;

    /// <summary>Installs a session taken from the sign-in window and fills in the name and picture.</summary>
    public async Task SignInAsync(YtSession session, CancellationToken ct = default)
    {
        if (!session.IsValid) throw new InvalidOperationException("That sign-in didn't include a YouTube session.");
        _client.Session = session;
        try
        {
            var menu = await _client.PostAsync("account/account_menu", new JsonObject(), ct).ConfigureAwait(false);
            session = WithProfile(session, menu);
            _client.Session = session;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Warn("YouTube account details unavailable", e);
        }
        _store.Save(session);
        Changed?.Invoke();
    }

    /// <summary>YouTube rotated some cookies (seen by a signed-in yt-dlp lookup): keep the fresher ones.</summary>
    public void Refresh(YtSession session)
    {
        if (!IsSignedIn || !session.IsValid) return;
        _client.Session = session;
        _store.Save(session);
    }

    public void SignOut()
    {
        _client.Session = null;
        _store.Save(null);
        Changed?.Invoke();
    }

    /// <summary>Name, @handle and picture from account/account_menu.</summary>
    public static YtSession WithProfile(YtSession session, JsonNode menu)
    {
        var header = menu.Find("activeAccountHeaderRenderer");
        if (header is null) return session;
        return session with
        {
            Name = header.At("accountName").RunsText() ?? session.Name,
            Handle = header.At("channelHandle").RunsText() ?? header.At("email").RunsText() ?? session.Handle,
            PhotoUrl = header.At("accountPhoto").BestThumbnail() ?? session.PhotoUrl,
        };
    }

    /// <summary>
    /// Adds a song to your YouTube Music history, like the website does once a song has played a while:
    /// the player's playback ping, then one watch-time ping covering what was heard.
    /// </summary>
    public async Task<bool> ReportPlayAsync(string videoId, TimeSpan heard, TimeSpan? length, CancellationToken ct = default)
    {
        if (!IsSignedIn) return false;
        try
        {
            var player = await _client.PostAsync("player", new JsonObject { ["videoId"] = videoId }, ct).ConfigureAwait(false);
            var tracking = player.At("playbackTracking");
            if (tracking.Str("videostatsPlaybackUrl", "baseUrl") is not { } playback)
            {
                Log.Info($"No playback tracking for {videoId} ({player.Str("playabilityStatus", "status")})");
                return false;
            }
            var cpn = Cpn();
            var ok = await _client.PingStatsAsync(StatsUrl(playback, cpn), ct).ConfigureAwait(false);
            if (tracking.Str("videostatsWatchtimeUrl", "baseUrl") is { } watchtime)
            {
                var secs = heard.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
                var extra = $"&st=0&et={secs}&cmt={secs}&rt={secs}&final=1";
                if (length is { } len) extra += "&len=" + len.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
                await _client.PingStatsAsync(StatsUrl(watchtime, cpn) + extra, ct).ConfigureAwait(false);
            }
            return ok;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Warn($"Couldn't report play of {videoId} to YouTube", e);
            return false;
        }
    }

    internal static string StatsUrl(string baseUrl, string cpn)
    {
        // YouTube's own client adds these; the base URL already carries docid, ei, plid, el…
        var sep = baseUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        return $"{baseUrl}{sep}ver=2&c=WEB_REMIX&cver={InnerTubeClient.ClientVersion}&cpn={cpn}";
    }

    /// <summary>A client playback nonce: 16 characters of YouTube's url-safe alphabet.</summary>
    private static string Cpn()
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        return string.Create(16, 0, (span, _) =>
        {
            for (var i = 0; i < span.Length; i++) span[i] = alphabet[Random.Shared.Next(alphabet.Length)];
        });
    }
}
