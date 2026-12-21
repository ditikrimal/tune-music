using Tune.Core.Models;
using Tune.Core.Offline;

namespace Tune.Core.Library;

/// <summary>A playlist, album or Liked songs that was downloaded as a whole (see <see cref="DownloadGroups"/> for keys).</summary>
public sealed record DownloadGroup(string Key, string Title, string? ThumbnailUrl, DateTimeOffset AddedAt);

/// <summary>
/// Which collection a download came from, so Downloads and offline Home can show your songs by playlist / album.
/// Liked songs and your own playlists also keep themselves downloaded: songs added to them later download too.
/// Local to this device (downloads don't sync).
/// </summary>
public sealed partial class LibraryStore
{
    private void MigrateDownloadGroups() => Exec("""
        CREATE TABLE IF NOT EXISTS download_groups (key TEXT PRIMARY KEY, title TEXT NOT NULL, thumb TEXT, added_at INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS download_group_songs (key TEXT NOT NULL, video_id TEXT NOT NULL, pos INTEGER NOT NULL,
            PRIMARY KEY (key, video_id));
        """);

    /// <summary>Records (or refreshes) a downloaded collection and its songs, in order. Songs already listed keep their place.</summary>
    public void SaveDownloadGroup(string key, string title, string? thumbnailUrl, IEnumerable<string> videoIds, DateTimeOffset at)
    {
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            Exec("""
                INSERT INTO download_groups (key, title, thumb, added_at) VALUES ($k, $t, $th, $at)
                ON CONFLICT(key) DO UPDATE SET title = excluded.title, thumb = COALESCE(excluded.thumb, download_groups.thumb)
                """, ("$k", key), ("$t", title), ("$th", (object?)thumbnailUrl ?? DBNull.Value), ("$at", at.ToUnixTimeMilliseconds()));
            var pos = Convert.ToInt64(Scalar("SELECT COALESCE(MAX(pos), -1) + 1 FROM download_group_songs WHERE key = $k", ("$k", key)));
            foreach (var id in videoIds.Distinct())
                Exec("INSERT INTO download_group_songs (key, video_id, pos) VALUES ($k, $v, $p) ON CONFLICT DO NOTHING",
                    ("$k", key), ("$v", id), ("$p", pos++));
            tx.Commit();
        }
    }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<DownloadGroup> GetDownloadGroups()
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT key, title, thumb, added_at FROM download_groups ORDER BY added_at DESC");
            using var r = cmd.ExecuteReader();
            var list = new List<DownloadGroup>();
            while (r.Read())
                list.Add(new DownloadGroup(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
                    DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(3))));
            return list;
        }
    }

    public bool HasDownloadGroup(string key) => Scalar("SELECT 1 FROM download_groups WHERE key = $k", ("$k", key)) is not null;

    /// <summary>The songs a collection had when it was downloaded, in order.</summary>
    public IReadOnlyList<string> DownloadGroupSongs(string key)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT video_id FROM download_group_songs WHERE key = $k ORDER BY pos", ("$k", key));
            using var r = cmd.ExecuteReader();
            var list = new List<string>();
            while (r.Read()) list.Add(r.GetString(0));
            return list;
        }
    }

    public void RemoveDownloadGroup(string key)
    {
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            Exec("DELETE FROM download_group_songs WHERE key = $k", ("$k", key));
            Exec("DELETE FROM download_groups WHERE key = $k", ("$k", key));
            tx.Commit();
        }
    }

    /// <summary>Your playlists with their songs' ids, in library order (for grouping downloads).</summary>
    public IReadOnlyList<(string Uid, string Name, string? ThumbnailUrl, IReadOnlyList<string> VideoIds)> GetPlaylistMembers()
    {
        var list = new List<(string, string, string?, IReadOnlyList<string>)>();
        foreach (var p in GetPlaylists())
            if (PlaylistUid(p.Id) is { } uid)
                list.Add((uid, p.Name, p.ThumbnailUrl, GetPlaylistTracks(p.Id).Select(t => t.VideoId).ToList()));
        return list;
    }

    /// <summary>Everything needed to group these songs by where they came from.</summary>
    public IReadOnlyList<OfflineGroup> GroupOffline(IReadOnlyList<Track> songs) =>
        DownloadGroups.Build(songs, GetLiked().Select(t => t.VideoId).ToList(), GetPlaylistMembers(),
            GetDownloadGroups().Select(g => (g, DownloadGroupSongs(g.Key))).ToList());
}
