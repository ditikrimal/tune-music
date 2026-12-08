using Tune.Core.Streams;
using Tune.Core.YtMusic;

namespace Tune.Core.Tests;

public class BotCheckGuardTests : IDisposable
{
    private const string Bot = "ERROR: [youtube] x: Sign in to confirm you're not a bot. Use --cookies-from-browser";
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "tune-guard-" + Guid.NewGuid().ToString("N"));
    private readonly FakeClock _clock = new(DateTimeOffset.Parse("2026-12-08T10:00:00Z"));
    private static readonly ExtractedStream Url = new(new Uri("https://rr1.googlevideo.com/a"), 0, "worker");

    private sealed class Anon(Func<string, ExtractedStream> answer) : IStreamBackend
    {
        public int Calls;
        public Task<ExtractedStream> ExtractAsync(string videoId, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(answer(videoId));
        }
    }

    private (BotCheckGuard Guard, Anon Anon, List<string> Cookies, YouTubeBlock Block, List<YtSession> Refreshed) Make(
        Func<string, ExtractedStream> anon, YtSession? session, string? rotateTo = null)
    {
        var a = new Anon(anon);
        var cookies = new List<string>();
        var refreshed = new List<YtSession>();
        var block = new YouTubeBlock(_clock);
        var guard = new BotCheckGuard(a, async (id, args, ct) =>
        {
            var file = args[args.ToList().IndexOf("--cookies") + 1];
            cookies.Add(await File.ReadAllTextAsync(file, ct));
            if (rotateTo is not null) await File.WriteAllTextAsync(file, BotCheckGuard.ToNetscape(rotateTo, _clock.Now), ct);
            return Url with { Source = "signed" };
        }, () => session, refreshed.Add, block, _tmp, _clock);
        return (guard, a, cookies, block, refreshed);
    }

    private static readonly YtSession Session = new("SAPISID=s1; SID=a; __Secure-3PSIDTS=old", "v");

    [Fact]
    public async Task Signed_out_lookup_is_used_when_it_works()
    {
        var (g, a, cookies, block, _) = Make(_ => Url, Session);
        Assert.Equal("worker", (await g.ExtractAsync("x", default)).Source);
        Assert.Empty(cookies);
        Assert.False(block.Active);
    }

    [Fact]
    public async Task Bot_check_retries_with_the_sign_in_then_goes_signed_first_for_a_while()
    {
        var (g, a, cookies, block, _) = Make(_ => throw new StreamResolveException("x", Bot), Session);
        Assert.Equal("signed", (await g.ExtractAsync("x", default)).Source);
        Assert.True(block.Active);
        Assert.Contains(".youtube.com\tTRUE\t/\tTRUE\t", cookies.Single());
        Assert.Contains("\tSAPISID\ts1", cookies[0]);

        await g.ExtractAsync("y", default);
        Assert.Equal(1, a.Calls); // no second wasted signed-out try while the check is fresh
        _clock.Now += YouTubeBlock.Cooldown + TimeSpan.FromMinutes(1);
        Assert.False(block.Active);
    }

    [Fact]
    public async Task Without_a_sign_in_the_bot_check_is_passed_on()
    {
        var (g, _, _, block, _) = Make(_ => throw new StreamResolveException("x", Bot), null);
        await Assert.ThrowsAsync<StreamResolveException>(() => g.ExtractAsync("x", default));
        Assert.True(block.Active);
    }

    [Fact]
    public async Task Other_errors_never_touch_the_sign_in()
    {
        var (g, _, cookies, _, _) = Make(_ => throw new StreamResolveException("x", "Video unavailable"), Session);
        await Assert.ThrowsAsync<StreamResolveException>(() => g.ExtractAsync("x", default));
        Assert.Empty(cookies);
    }

    [Fact]
    public async Task Signed_in_lookups_are_capped_per_hour()
    {
        var (g, _, cookies, _, _) = Make(_ => throw new StreamResolveException("x", Bot), Session);
        for (var i = 0; i < BotCheckGuard.SignedPerHour; i++) await g.ExtractAsync("v" + i, default);
        var e = await Assert.ThrowsAsync<StreamResolveException>(() => g.ExtractAsync("over", default));
        Assert.Contains("bot check", e.Message);
        Assert.Equal(BotCheckGuard.SignedPerHour, cookies.Count);
        _clock.Now += TimeSpan.FromMinutes(61);
        await g.ExtractAsync("later", default);
    }

    [Fact]
    public async Task Rotated_cookies_are_kept_and_the_file_is_deleted()
    {
        var (g, _, _, _, refreshed) = Make(_ => throw new StreamResolveException("x", Bot), Session,
            rotateTo: "SAPISID=s1; SID=a; __Secure-3PSIDTS=new; NEW=ignored");
        await g.ExtractAsync("x", default);
        Assert.Equal("SAPISID=s1; SID=a; __Secure-3PSIDTS=new", refreshed.Single().Cookie);
        Assert.Empty(Directory.GetFiles(_tmp));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tmp, true); } catch (IOException) { }
    }
}
