using System.Globalization;
using System.Text;
using Tune.Core.Playback;
using Tune.Core.Util;
using Tune.Core.YtMusic;

namespace Tune.Core.Streams;

/// <summary>
/// "Sign in to confirm you're not a bot": YouTube sometimes refuses signed-out lookups from this connection.
/// Remembers when that last happened so background work (downloads) can stand down instead of hammering YouTube.
/// </summary>
public sealed class YouTubeBlock(IClock clock)
{
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(30);
    private DateTimeOffset _last = DateTimeOffset.MinValue;

    /// <summary>YouTube asked for a bot check in the last <see cref="Cooldown"/>.</summary>
    public bool Active => clock.Now - _last < Cooldown;

    /// <summary>First bot check after a quiet spell (not raised again while it's still active).</summary>
    public event Action? Started;

    public void Hit()
    {
        var wasActive = Active;
        _last = clock.Now;
        if (!wasActive)
        {
            Log.Warn("YouTube asked to confirm we're not a bot; background lookups pause for 30 min");
            Started?.Invoke();
        }
    }

    public static bool IsBotCheck(Exception e) =>
        e.Message.Contains("not a bot", StringComparison.OrdinalIgnoreCase) ||
        e.Message.Contains("Sign in to confirm", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Metrolist's order for finding a song's audio: signed out first; only when YouTube asks for a bot check is the
/// song looked up again with the YouTube Music sign-in. While the check is fresh (30 min) the sign-in goes first,
/// so each song costs one lookup, not two. Signed-in lookups are capped per hour so the account never carries
/// bulk traffic, and the cookies yt-dlp gets back (YouTube rotates some) are kept so the sign-in stays alive.
/// </summary>
public sealed class BotCheckGuard(
    IStreamBackend anonymous,
    Func<string, IReadOnlyList<string>, CancellationToken, Task<ExtractedStream>> lookupWithArgs,
    Func<YtSession?> session,
    Action<YtSession> sessionRefreshed,
    YouTubeBlock block,
    string tempDir,
    IClock clock) : IStreamBackend, IBrokenLinkSink
{
    public const int SignedPerHour = 40;

    private readonly Queue<DateTimeOffset> _signedUses = new();
    private readonly Lock _gate = new();

    public bool LinkBroken(string source) => anonymous is IBrokenLinkSink sink && sink.LinkBroken(source);

    public async Task<ExtractedStream> ExtractAsync(string videoId, CancellationToken ct)
    {
        if (block.Active && session() is { } early && TakeBudget())
        {
            try { return await SignedAsync(videoId, early, ct).ConfigureAwait(false); }
            catch (StreamResolveException e) { Log.Warn($"Signed-in lookup failed for {videoId}; trying signed out", e); }
        }
        try
        {
            return await anonymous.ExtractAsync(videoId, ct).ConfigureAwait(false);
        }
        catch (StreamResolveException e) when (YouTubeBlock.IsBotCheck(e))
        {
            block.Hit();
            if (session() is not { } s) throw;
            if (!TakeBudget()) throw new StreamResolveException(videoId, "YouTube is asking this connection for a bot check. Try again in a while.");
            Log.Info($"Bot check for {videoId}: looking it up with the YouTube Music sign-in");
            return await SignedAsync(videoId, s, ct).ConfigureAwait(false);
        }
    }

    private bool TakeBudget()
    {
        lock (_gate)
        {
            var hourAgo = clock.Now - TimeSpan.FromHours(1);
            while (_signedUses.Count > 0 && _signedUses.Peek() < hourAgo) _signedUses.Dequeue();
            if (_signedUses.Count >= SignedPerHour) return false;
            _signedUses.Enqueue(clock.Now);
            return true;
        }
    }

    private async Task<ExtractedStream> SignedAsync(string videoId, YtSession s, CancellationToken ct)
    {
        Directory.CreateDirectory(tempDir);
        var file = Path.Combine(tempDir, "c" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            await File.WriteAllTextAsync(file, ToNetscape(s.Cookie, clock.Now), ct).ConfigureAwait(false);
            var stream = await lookupWithArgs(videoId, ["--cookies", file], ct).ConfigureAwait(false);
            try
            {
                if (File.Exists(file) && Merge(s.Cookie, await File.ReadAllTextAsync(file, ct).ConfigureAwait(false)) is { } fresher)
                    sessionRefreshed(s with { Cookie = fresher });
            }
            catch (IOException e) { Log.Warn("Couldn't read refreshed cookies", e); }
            return stream;
        }
        finally
        {
            try { File.Delete(file); } catch (IOException) { }
        }
    }

    /// <summary>The session's cookies as a yt-dlp cookies.txt (all on .youtube.com, secure).</summary>
    public static string ToNetscape(string cookie, DateTimeOffset now)
    {
        var expiry = (now + TimeSpan.FromDays(180)).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var sb = new StringBuilder("# Netscape HTTP Cookie File\n");
        foreach (var (name, value) in YtSession.ParseCookies(cookie))
            sb.Append(".youtube.com\tTRUE\t/\tTRUE\t").Append(expiry).Append('\t').Append(name).Append('\t').Append(value).Append('\n');
        return sb.ToString();
    }

    /// <summary>Values YouTube changed for cookies the session already has; null when nothing changed.</summary>
    public static string? Merge(string cookie, string netscape)
    {
        var current = YtSession.ParseCookies(cookie);
        var changed = false;
        foreach (var line in netscape.Split('\n'))
        {
            var cols = line.TrimEnd('\r').Split('\t');
            if (cols.Length < 7 || line.StartsWith('#') && !line.StartsWith("#HttpOnly_", StringComparison.Ordinal)) continue;
            if (!cols[0].EndsWith("youtube.com", StringComparison.Ordinal)) continue;
            var (name, value) = (cols[5], cols[6]);
            if (current.TryGetValue(name, out var old) && old != value && value.Length > 0)
            {
                current[name] = value;
                changed = true;
            }
        }
        return changed ? string.Join("; ", current.Select(kv => $"{kv.Key}={kv.Value}")) : null;
    }
}
