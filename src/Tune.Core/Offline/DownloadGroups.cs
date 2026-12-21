using Tune.Core.Library;
using Tune.Core.Models;

namespace Tune.Core.Offline;

/// <summary>A shelf of songs that play offline: Liked songs, one of your playlists, a downloaded album / playlist, or the rest.</summary>
public sealed record OfflineGroup(string Key, string Title, string? ThumbnailUrl, IReadOnlyList<Track> Tracks)
{
    public bool IsLiked => Key == DownloadGroups.Liked;
}

/// <summary>
/// Sorts downloaded songs by where they came from. Group keys: "liked", "playlist:{uid}" (your playlists),
/// "yt:{playlistId}", "album:{browseId}"; "songs" = downloaded on their own; "all" = everything.
/// Liked songs and your playlists are live: whatever is in them now and plays offline shows up, even songs
/// downloaded on their own or added later. Downloaded YouTube playlists / albums keep the songs they had.
/// </summary>
public static class DownloadGroups
{
    public const string All = "all";
    public const string Liked = "liked";
    public const string Songs = "songs";

    public static string PlaylistKey(string uid) => "playlist:" + uid;
    public static string YtKey(string playlistId) => "yt:" + playlistId;
    public static string AlbumKey(string browseId) => "album:" + browseId;

    /// <summary>Liked songs / your playlists: downloading them keeps new songs downloaded too.</summary>
    public static bool IsLive(string key) => key == Liked || key.StartsWith("playlist:", StringComparison.Ordinal);

    public static string? PlaylistUid(string key) => key.StartsWith("playlist:", StringComparison.Ordinal) ? key["playlist:".Length..] : null;

    /// <summary>
    /// Groups <paramref name="songs"/> (what plays offline, in display order). Order: Liked songs, your playlists,
    /// downloaded albums / playlists (newest first), then "Other songs" that belong to none. Empty groups are left out.
    /// </summary>
    public static IReadOnlyList<OfflineGroup> Build(IReadOnlyList<Track> songs, IReadOnlyList<string> likedIds,
        IReadOnlyList<(string Uid, string Name, string? ThumbnailUrl, IReadOnlyList<string> VideoIds)> playlists,
        IReadOnlyList<(DownloadGroup Group, IReadOnlyList<string> VideoIds)> saved)
    {
        var byId = new Dictionary<string, Track>();
        foreach (var t in songs) byId.TryAdd(t.VideoId, t);
        var grouped = new HashSet<string>();
        var list = new List<OfflineGroup>();

        void Add(string key, string title, string? thumb, IEnumerable<string> ids)
        {
            var tracks = ids.Distinct().Where(byId.ContainsKey).Select(id => byId[id]).ToList();
            if (tracks.Count == 0) return;
            foreach (var t in tracks) grouped.Add(t.VideoId);
            list.Add(new OfflineGroup(key, title, thumb ?? tracks[0].ThumbnailUrl, tracks));
        }

        Add(Liked, "Liked songs", null, likedIds);
        foreach (var p in playlists) Add(PlaylistKey(p.Uid), p.Name, p.ThumbnailUrl, p.VideoIds);
        foreach (var (g, ids) in saved)
            if (!IsLive(g.Key)) Add(g.Key, g.Title, g.ThumbnailUrl, ids);
        if (list.Count > 0) Add(Songs, "Other songs", null, songs.Select(t => t.VideoId).Where(id => !grouped.Contains(id)));
        return list;
    }

    /// <summary>The songs of <paramref name="key"/> ("all" or unknown → every song).</summary>
    public static IReadOnlyList<Track> Pick(IReadOnlyList<Track> songs, IReadOnlyList<OfflineGroup> groups, string? key) =>
        key is null or All ? songs : groups.FirstOrDefault(g => g.Key == key)?.Tracks ?? songs;

    /// <summary>
    /// Live groups (Liked / your playlists) downloaded as a whole: per group, the songs added since (not yet in
    /// <paramref name="recorded"/>, the songs it had when last checked). A download you removed stays recorded, so it
    /// is not fetched again.
    /// </summary>
    public static IReadOnlyList<(string Key, IReadOnlyList<Track> Tracks)> Added(IReadOnlyList<string> liveKeys,
        Func<string, IReadOnlyList<Track>?> members, Func<string, IReadOnlyCollection<string>> recorded)
    {
        var list = new List<(string, IReadOnlyList<Track>)>();
        foreach (var key in liveKeys)
        {
            var had = recorded(key).ToHashSet();
            var fresh = (members(key) ?? []).Where(t => !had.Contains(t.VideoId)).DistinctBy(t => t.VideoId).ToList();
            if (fresh.Count > 0) list.Add((key, fresh));
        }
        return list;
    }
}
