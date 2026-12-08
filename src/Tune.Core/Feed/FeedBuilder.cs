using System.Collections.Concurrent;
using Tune.Core.Library;
using Tune.Core.Models;
using Tune.Core.Playback;
using Tune.Core.Util;

namespace Tune.Core.Feed;

public sealed record FeedResult(IReadOnlyList<Shelf> Shelves, bool Offline);

/// <summary>
/// Builds Home in the user's layout (Settings > Home): speed dial, quick picks, because-you-played, forgotten
/// favourites, top artists, recently played, then YouTube Music's own rows. Everything personal is ranked by
/// <see cref="Taste"/> (plays with recency, likes, skips) and changes day to day; a manual refresh reshuffles.
/// </summary>
public sealed class FeedBuilder(LibraryStore lib, IYtMusic api, IClock clock, VibeEngine? vibe = null)
{
    private const int MinRowItems = 3;
    private const int BecauseRows = 3;
    private const int BecauseItems = 12;
    private const int RadioSeeds = 6;
    private const int RelatedSeeds = 2;
    private const int MixRows = 3;
    private const int SpeedDialMax = 27;
    private const int QuickPicksMax = 20;
    private const int QuickPicksMin = 8;
    private const int QuickFamiliar = 6;
    private static readonly TimeSpan HistoryWindow = TimeSpan.FromDays(365);
    private static readonly TimeSpan RadioTtl = TimeSpan.FromHours(6);

    private readonly ConcurrentDictionary<string, (DateTimeOffset At, IReadOnlyList<Track> Tracks)> _radioCache = new();

    /// <summary>Randomness for refreshes (tests pin it).</summary>
    public Random Random { get; init; } = Random.Shared;

    public Taste LoadTaste()
    {
        var now = clock.Now;
        return new Taste(lib.GetPlays(now - HistoryWindow), lib.GetLiked(), lib.GetSkips(now - TimeSpan.FromDays(90)), now, lib.GetNotInterested());
    }

    /// <param name="fresh">A manual refresh: radios refetched, other seeds, quick picks reshuffled.</param>
    public async Task<FeedResult> BuildAsync(bool fresh = false, CancellationToken ct = default)
    {
        var now = clock.Now;
        var layout = HomeLayout.Effective(HomeLayout.Load(lib), api.SignedIn).Where(s => s.Visible).Select(s => s.Section).ToList();
        var discoveryTask = layout.Contains(HomeSection.Discovery) ? DiscoveryAsync(ct) : Task.FromResult<(IReadOnlyList<Shelf>, bool)>(([], false));
        var taste = LoadTaste();
        // the same picks all day (Home doesn't jump around between opens); new ones tomorrow or on refresh
        var random = fresh ? Random : new Random(now.UtcDateTime.DayOfYear * 7919 + now.Year);

        // Tune's own radio-based rows (signed out): seeds' radios and Related; YouTube's Home replaces them when signed in
        var needsRadios = layout.Contains(HomeSection.QuickPicks) || layout.Contains(HomeSection.Because);
        var seeds = needsRadios ? taste.Seeds(RadioSeeds, random).ToList() : [];
        if (needsRadios && seeds.Count == 0) seeds = lib.GetRecent(RadioSeeds).ToList();
        var radios = await Task.WhenAll(seeds.Select(s => RadioAsync(s.VideoId, now, ct, fresh))).ConfigureAwait(false);
        // "You might also like" of what you played most these days widens Quick picks the way YouTube's does
        var related = vibe is null || !layout.Contains(HomeSection.QuickPicks) ? [] : await Task.WhenAll(taste.RightNow().Take(RelatedSeeds).Select(async e =>
            await vibe.Signals.RelatedAsync(e.Track.VideoId, ct).ConfigureAwait(false) is { Songs.Count: > 0 } r
                ? (IReadOnlyList<Track>?)[e.Track, .. r.Songs] : null)).ConfigureAwait(false);

        var shelves = new Dictionary<HomeSection, List<Shelf>>();
        var shown = new HashSet<string>(); // songs already on Home (no row repeats another)

        // signed in: the speed dial is filled from YouTube's Listen again and Quick picks (Metrolist's order)
        IReadOnlyList<Shelf>? youtube = null;
        if (api.SignedIn && layout.Contains(HomeSection.Discovery))
        {
            var (yt, _) = await discoveryTask.ConfigureAwait(false);
            youtube = yt;
        }
        if (layout.Contains(HomeSection.SpeedDial) && SpeedDial(taste, youtube) is { Count: > 0 } dial)
            shelves[HomeSection.SpeedDial] = [new Shelf("Speed dial", dial, IsLocal: true, IsSpeedDial: true)];

        if (layout.Contains(HomeSection.QuickPicks))
        {
            var picks = QuickPicks(taste, [.. radios, .. related], shown, random, jitter: fresh);
            if (picks.Count >= QuickPicksMin)
            {
                shelves[HomeSection.QuickPicks] = [new Shelf("Quick picks", picks.Select(SongCard).ToList(), IsLocal: true, IsList: true)];
                foreach (var t in picks) shown.Add(t.VideoId);
            }
        }

        if (vibe is not null && layout.Contains(HomeSection.Vibe) && await VibeRowAsync(shown, random, ct).ConfigureAwait(false) is { } vibeRow)
        {
            shelves[HomeSection.Vibe] = [vibeRow];
            foreach (var c in vibeRow.Items) if (c.VideoId is { } id) shown.Add(id);
        }

        if (vibe is not null && layout.Contains(HomeSection.Mixes))
        {
            var mixes = await SafeAsync(() => vibe.MixesAsync(taste, shown, MixRows, BecauseItems, random, ct), "Mood mixes").ConfigureAwait(false) ?? [];
            shelves[HomeSection.Mixes] = mixes.Select(m => new Shelf($"Your {m.Mood.ToLowerInvariant()} mix", m.Tracks.Select(SongCard).ToList(), IsLocal: true)).ToList();
            foreach (var m in mixes) foreach (var t in m.Tracks) shown.Add(t.VideoId);
        }

        if (layout.Contains(HomeSection.Because))
        {
            var rows = new List<Shelf>();
            for (var i = 0; i < seeds.Count && rows.Count < BecauseRows; i++)
            {
                if (radios[i] is not { } radio) continue;
                var items = Taste.CapPerArtist(radio.Skip(1).Where(t => !taste.SkippedIds.Contains(t.VideoId) && !shown.Contains(t.VideoId)
                                                                     && seeds.All(s => s.VideoId != t.VideoId)), 3)
                    .Take(BecauseItems).ToList();
                foreach (var t in items) shown.Add(t.VideoId);
                if (items.Count > 0) rows.Add(new Shelf("Because you played " + seeds[i].Title, items.Select(SongCard).ToList(), IsLocal: true));
            }
            shelves[HomeSection.Because] = rows;
        }

        if (layout.Contains(HomeSection.Forgotten) && taste.Forgotten(BecauseItems) is { Count: >= MinRowItems } forgotten)
            shelves[HomeSection.Forgotten] = [new Shelf("Forgotten favourites", forgotten.Select(SongCard).ToList(), IsLocal: true)];

        if (layout.Contains(HomeSection.Artists))
        {
            var top = taste.TopArtists(8);
            var pictures = await Task.WhenAll(top.Select(a => ArtistPictureAsync(a.BrowseId!, now, ct))).ConfigureAwait(false);
            var artists = top.Select((a, i) => new Card(CardKind.Artist, a.Name, "Artist", pictures[i], null, a.BrowseId, null, null)).ToList();
            if (artists.Count >= MinRowItems) shelves[HomeSection.Artists] = [new Shelf("Your top artists", artists, IsLocal: true)];
        }

        if (layout.Contains(HomeSection.Recent) && lib.GetRecent(12) is { Count: >= MinRowItems } recent)
            shelves[HomeSection.Recent] = [new Shelf("Recently played", recent.Select(SongCard).ToList(), IsLocal: true)];

        var (discovery, offline) = await discoveryTask.ConfigureAwait(false);
        // Listen again lives in the speed dial now, like on YouTube Music
        shelves[HomeSection.Discovery] = api.SignedIn && layout.Contains(HomeSection.SpeedDial)
            ? discovery.Where(sh => !IsListenAgain(sh)).ToList()
            : discovery.ToList();
        return new FeedResult(layout.SelectMany(s => shelves.GetValueOrDefault(s) ?? []).ToList(), offline);
    }

    private static bool IsListenAgain(Shelf s) => s.Title.Equals("Listen again", StringComparison.OrdinalIgnoreCase);

    /// <summary>YouTube's quick picks row: called "Quick picks" or (lately) "Song mixes"; else its first song list.</summary>
    private static Shelf? QuickPicksRow(IReadOnlyList<Shelf> youtube) =>
        youtube.FirstOrDefault(s => s.Title.Equals("Quick picks", StringComparison.OrdinalIgnoreCase) ||
                                    s.Title.Equals("Song mixes", StringComparison.OrdinalIgnoreCase))
        ?? youtube.FirstOrDefault(s => s.IsList);

    /// <summary>
    /// Pins first (your own playlists kept up to date: name, art, deleted), then the songs you come back to.
    /// Signed in to YouTube Music the unpinned tiles follow YouTube, as in Metrolist: Listen again, YouTube's Quick picks,
    /// then what you play most in Tune, then YouTube's other rows taken in turns to fill what's left.
    /// </summary>
    public IReadOnlyList<Card> SpeedDial(Taste taste, IReadOnlyList<Shelf>? youtube = null)
    {
        var cards = new List<Card>();
        foreach (var pin in SpeedDialPins.Load(lib))
        {
            if (pin.PlaylistId is { } p && p.StartsWith("tune:", StringComparison.Ordinal))
            {
                if (lib.PlaylistIdByUid(p[5..]) is not { } id) continue; // deleted
                var info = lib.GetPlaylists().FirstOrDefault(x => x.Id == id);
                if (info is null) continue;
                cards.Add(pin with { Title = info.Name, ThumbnailUrl = info.ThumbnailUrl ?? pin.ThumbnailUrl, Pinned = true });
            }
            else cards.Add(pin with { Pinned = true });
        }
        var pinnedSongs = cards.Where(c => c.Kind == CardKind.Song).Select(c => c.VideoId).Concat(taste.SkippedIds).ToHashSet();
        if (youtube is { Count: > 0 })
        {
            var quick = QuickPicksRow(youtube);
            var others = youtube.Where(s => s != quick && !IsListenAgain(s)).Select(s => s.Items).ToList();
            var turns = Enumerable.Range(0, others.Count == 0 ? 0 : others.Max(o => o.Count))
                .SelectMany(i => others.Where(o => i < o.Count).Select(o => o[i]));
            var candidates = youtube.Where(IsListenAgain).SelectMany(s => s.Items)
                .Concat(quick?.Items ?? [])
                .Concat(taste.SpeedDial(9).Select(SongCard))
                .Concat(turns);
            var keys = cards.Select(SpeedDialPins.PinKey).ToHashSet();
            foreach (var c in candidates)
            {
                if (cards.Count >= SpeedDialMax) break;
                if (c.Kind == CardKind.Song && c.VideoId is { } v && pinnedSongs.Contains(v)) continue;
                if (keys.Add(SpeedDialPins.PinKey(c))) cards.Add(c);
            }
            return cards;
        }
        var songs = taste.SpeedDial(SpeedDialMax).ToList();
        // little history yet: fill the dial (2 rows across a wide window / 3 pages on a phone) with recent plays and likes
        if (songs.Count < SpeedDialMax)
            songs.AddRange(lib.GetRecent(60).Concat(lib.GetLiked()).Where(t => songs.All(s => s.VideoId != t.VideoId))
                .DistinctBy(t => t.VideoId).Take(SpeedDialMax - songs.Count));
        cards.AddRange(songs.Where(t => !pinnedSongs.Contains(t.VideoId)).DistinctBy(t => t.VideoId).Select(SongCard));
        return cards.Take(SpeedDialMax).ToList();
    }

    /// <summary>
    /// Like YouTube Music's Quick picks: mostly new songs, ranked by how many of your radios suggest them (and how
    /// early), boosted by artists you love; nothing you heard in the last day and a half or keep skipping; at most
    /// two per artist; with a familiar favourite you haven't heard today every third song.
    /// </summary>
    private static List<Track> QuickPicks(Taste taste, IReadOnlyList<Track>?[] radios, IReadOnlySet<string> shown, Random random, bool jitter)
    {
        var candidates = new Dictionary<string, (Track Track, double Score)>();
        foreach (var radio in radios)
        {
            if (radio is null) continue;
            for (var rank = 1; rank < radio.Count; rank++) // [0] is the seed itself
            {
                var t = radio[rank];
                if (shown.Contains(t.VideoId) || taste.SkippedIds.Contains(t.VideoId)) continue;
                var c = candidates.GetValueOrDefault(t.VideoId, (t, 0));
                candidates[t.VideoId] = (t, c.Score + 1.0 / (1 + 0.12 * rank));
            }
        }
        var ranked = candidates.Values
            .Select(c =>
            {
                var s = c.Score * (1 + 0.8 * taste.ArtistAffinity(c.Track));
                if (taste.HeardWithin(c.Track.VideoId, TimeSpan.FromHours(36))) s *= 0.15;
                if (jitter) s *= 0.6 + 0.8 * random.NextDouble();
                return (c.Track, Score: s);
            })
            .OrderByDescending(x => x.Score).Select(x => x.Track).ToList();
        var fresh = new Queue<Track>(Taste.CapPerArtist(ranked.Where(t => !taste.Knows(t.VideoId)), 2));

        var familiarPool = taste.Lately()
            .Where(e => !shown.Contains(e.Track.VideoId) && !taste.HeardWithin(e.Track.VideoId, TimeSpan.FromHours(20)))
            .Take(25).Select(e => (e.Track, Key: e.Lately * (0.5 + random.NextDouble()))).OrderByDescending(x => x.Key).Select(x => x.Track);
        var familiar = new Queue<Track>(Taste.CapPerArtist(familiarPool, 1).Take(QuickFamiliar));
        // songs you know that the radios suggested also count as familiar
        foreach (var t in ranked.Where(t => taste.Knows(t.VideoId) && !taste.HeardWithin(t.VideoId, TimeSpan.FromHours(20)) && familiar.All(f => f.VideoId != t.VideoId)).Take(2))
            familiar.Enqueue(t);

        var picks = new List<Track>();
        var perArtist = new Dictionary<string, int>();
        bool Fits(Track t)
        {
            if (picks.Any(p => p.VideoId == t.VideoId)) return false;
            var key = t.Artists.Count > 0 ? Taste.ArtistKey(t.Artists[0]) : t.VideoId;
            if (perArtist.GetValueOrDefault(key) >= 2) return false;
            perArtist[key] = perArtist.GetValueOrDefault(key) + 1;
            return true;
        }
        while (picks.Count < QuickPicksMax && (fresh.Count > 0 || familiar.Count > 0))
        {
            var wantFamiliar = picks.Count % 3 == 1 && familiar.Count > 0;
            var next = wantFamiliar || fresh.Count == 0 ? familiar.Dequeue() : fresh.Dequeue();
            if (Fits(next)) picks.Add(next);
        }
        return picks;
    }

    /// <summary>
    /// "Keep the vibe going": your latest listening session (up to half a day ago) continued in its vibe, like the
    /// radio would have; "· Chill" when the session had a clear mood.
    /// </summary>
    private async Task<Shelf?> VibeRowAsync(IReadOnlySet<string> shown, Random random, CancellationToken ct)
    {
        var session = vibe!.CurrentSession(null, TimeSpan.FromHours(12));
        if (session.Played.Count() < 2) return null;
        var result = await SafeAsync(() => vibe.RankAsync(session, [.. shown], BecauseItems, null, random, ct), "Keep the vibe").ConfigureAwait(false);
        if (result is not { Tracks.Count: >= MinRowItems } r) return null;
        var title = r.Vibe is { } v ? $"Keep the vibe going · {v}" : "Keep the vibe going";
        return new Shelf(title, r.Tracks.Select(SongCard).ToList(), IsLocal: true);
    }

    private static async Task<T?> SafeAsync<T>(Func<Task<T>> work, string what)
    {
        try { return await work().ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Warn(what + " unavailable", e);
            return default;
        }
    }

    private async Task<(IReadOnlyList<Shelf>, bool Offline)> DiscoveryAsync(CancellationToken ct)
    {
        try
        {
            return (await api.GetHomeAsync(ct).ConfigureAwait(false), false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Warn("Discovery rows unavailable", e);
            return ([], true);
        }
    }

    private async Task<IReadOnlyList<Track>?> RadioAsync(string videoId, DateTimeOffset now, CancellationToken ct, bool bypassCache = false)
    {
        if (!bypassCache && _radioCache.TryGetValue(videoId, out var hit) && now - hit.At < RadioTtl) return hit.Tracks;
        try
        {
            var tracks = await api.GetRadioAsync(videoId, ct).ConfigureAwait(false);
            _radioCache[videoId] = (now, tracks);
            return tracks;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Warn($"Radio for {videoId} unavailable", e);
            return null;
        }
    }

    private static readonly TimeSpan PictureTtl = TimeSpan.FromHours(24);
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, string? Url)> _artistPictures = new();

    /// <summary>History only knows artist names; the picture comes from the artist page (cached a day).</summary>
    private async Task<string?> ArtistPictureAsync(string browseId, DateTimeOffset now, CancellationToken ct)
    {
        if (_artistPictures.TryGetValue(browseId, out var hit) && now - hit.At < PictureTtl) return hit.Url;
        try
        {
            var page = await api.GetArtistAsync(browseId, ct).ConfigureAwait(false);
            _artistPictures[browseId] = (now, page.ThumbnailUrl);
            return page.ThumbnailUrl;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Warn($"Artist picture for {browseId} unavailable", e);
            return null;
        }
    }

    private static Card SongCard(Track t) =>
        new(CardKind.Song, t.Title, t.ArtistLine, t.ThumbnailUrl, t.VideoId, null, null, t);
}
