using Tune.Core.Library;
using Tune.Core.Offline;
using static Tune.Core.Tests.LibraryStoreTests;

namespace Tune.Core.Tests;

public class DownloadGroupsTests : IDisposable
{
    private readonly LibraryStore _lib = new(":memory:");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tune-dg-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        _lib.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static string Id(string s) => T(s).VideoId;

    [Fact]
    public void Songs_are_grouped_by_liked_playlists_saved_collections_and_the_rest()
    {
        var pl = _lib.CreatePlaylist("Road trip");
        _lib.AddToPlaylist(pl, T("b"));
        _lib.AddToPlaylist(pl, T("c"));
        _lib.SetLiked(T("a"), true);
        _lib.SaveDownloadGroup(DownloadGroups.AlbumKey("MPREb_x"), "Some album", null, [Id("d"), Id("c")], DateTimeOffset.UnixEpoch);

        var songs = new[] { T("a"), T("b"), T("c"), T("d"), T("e") };
        var groups = _lib.GroupOffline(songs);

        Assert.Equal(["Liked songs", "Road trip", "Some album", "Other songs"], groups.Select(g => g.Title));
        Assert.Equal([Id("a")], groups[0].Tracks.Select(t => t.VideoId));
        Assert.Equal([Id("b"), Id("c")], groups[1].Tracks.Select(t => t.VideoId));
        Assert.Equal([Id("d"), Id("c")], groups[2].Tracks.Select(t => t.VideoId)); // a song can be in two groups
        Assert.Equal([Id("e")], groups[3].Tracks.Select(t => t.VideoId));
    }

    [Fact]
    public void Groups_only_show_songs_that_play_offline_and_empty_ones_are_hidden()
    {
        var pl = _lib.CreatePlaylist("Not downloaded");
        _lib.AddToPlaylist(pl, T("x"));
        _lib.SetLiked(T("y"), true);
        var groups = _lib.GroupOffline([T("a")]);
        Assert.Empty(groups); // nothing grouped: no "Other songs" shelf either, the plain list is enough
        Assert.Equal([Id("a")], DownloadGroups.Pick([T("a")], groups, DownloadGroups.Liked).Select(t => t.VideoId));
    }

    [Fact]
    public void Downloaded_playlist_keeps_new_songs_downloaded_but_not_removed_ones()
    {
        var pl = _lib.CreatePlaylist("Gym");
        _lib.AddToPlaylist(pl, T("a"));
        var uid = _lib.PlaylistUid(pl)!;
        using var dm = new DownloadManager(_lib, new FakeResolver(), new HttpClient(), _dir, new FakeNetwork(), new FakeClock(DateTimeOffset.UnixEpoch));
        // not started: the queue just fills, nothing is fetched
        dm.EnqueueGroup(DownloadGroups.PlaylistKey(uid), "Gym", null, _lib.GetPlaylistTracks(pl));
        Assert.Equal(DownloadState.Queued, dm.StateOf(Id("a")));
        Assert.Equal(0, dm.KeepGroupsDownloaded());

        _lib.AddToPlaylist(pl, T("b"));
        Assert.Equal(1, dm.KeepGroupsDownloaded());
        Assert.Equal(DownloadState.Queued, dm.StateOf(Id("b")));

        dm.Remove([Id("b")]);
        Assert.Equal(0, dm.KeepGroupsDownloaded()); // you removed it: it stays removed
        Assert.Equal(DownloadState.None, dm.StateOf(Id("b")));
    }

    [Fact]
    public void Downloaded_liked_songs_pick_up_new_likes_and_youtube_playlists_do_not_grow()
    {
        _lib.SetLiked(T("a"), true);
        using var dm = new DownloadManager(_lib, new FakeResolver(), new HttpClient(), _dir, new FakeNetwork(), new FakeClock(DateTimeOffset.UnixEpoch));
        dm.EnqueueGroup(DownloadGroups.Liked, "Liked songs", null, _lib.GetLiked());
        dm.EnqueueGroup(DownloadGroups.YtKey("PLx"), "Mix", null, [T("c")]);
        _lib.SetLiked(T("b"), true);
        Assert.Equal(1, dm.KeepGroupsDownloaded());
        Assert.Equal(DownloadState.Queued, dm.StateOf(Id("b")));
    }

    [Fact]
    public void Pick_returns_the_group_or_everything()
    {
        _lib.SetLiked(T("a"), true);
        var picked = DownloadGroups.Pick([T("a"), T("b")], _lib.GroupOffline([T("a"), T("b")]), DownloadGroups.Liked);
        Assert.Equal([Id("a")], picked.Select(t => t.VideoId));
        var all = DownloadGroups.Pick([T("a"), T("b")], [], DownloadGroups.All);
        Assert.Equal(2, all.Count);
    }
}
