using System.Collections.Concurrent;
using System.Net;
using Tune.Core.Library;
using Tune.Core.Models;
using Tune.Core.Playback;
using Tune.Core.Streams;
using Tune.Core.Util;

namespace Tune.Core.Offline;

public enum DownloadState { None, Queued, Downloading, Done }

/// <summary>What playback needs to know about offline songs.</summary>
public interface IOfflineSource
{
    /// <summary>The downloaded audio file, or null.</summary>
    string? LocalPath(string videoId);

    IConnectivity Network { get; }

    /// <summary>Songs that play without internet (downloads first, newest first; then the streaming cache).</summary>
    IReadOnlyList<Track> PlayableTracks();

    /// <summary>Playing online: the current song and the next few, so the cache can keep them for offline.</summary>
    void KeepForOffline(IReadOnlyList<Track> tracks) { }
}

/// <summary>
/// Saves songs for offline play: one at a time, in the order asked, surviving restarts (the list lives in
/// the library database). Waits while offline and carries on when the connection returns.
/// </summary>
public sealed class DownloadManager : IOfflineSource, IDisposable
{
    private const int MaxAttempts = 3;

    private readonly LibraryStore _lib;
    private readonly IStreamResolver _resolver;
    private readonly HttpClient _http;
    private readonly string _dir;
    private readonly IClock _clock;
    private readonly Func<Track, string, CancellationToken, Task<string?>>? _saveArt;

    private readonly ConcurrentDictionary<string, string> _files = new();      // videoId → audio file
    private readonly ConcurrentDictionary<string, string> _artByThumb = new(); // thumbnail URL → saved art
    private readonly Lock _gate = new();
    private readonly List<Track> _queue = [];
    private readonly Dictionary<string, int> _attempts = [];
    private readonly SemaphoreSlim _wake = new(0);
    private readonly CancellationTokenSource _stop = new();
    private (string Id, CancellationTokenSource Cts)? _active;
    private double _activeProgress;

    public DownloadManager(LibraryStore lib, IStreamResolver resolver, HttpClient http, string dir, IConnectivity network,
        IClock clock, Func<Track, string, CancellationToken, Task<string?>>? saveArt = null)
    {
        _lib = lib;
        _resolver = resolver;
        _http = http;
        _dir = dir;
        Network = network;
        _clock = clock;
        _saveArt = saveArt;
        Network.Changed += online =>
        {
            if (online) _wake.Release();
        };
    }

    public IConnectivity Network { get; }

    /// <summary>A song's download state or progress changed (any thread). Argument: video id.</summary>
    public event Action<string>? Changed;

    /// <summary>A download gave up (any thread). Argument: a message for a toast.</summary>
    public event Action<string>? Failed;

    /// <summary>Loads the saved list and starts the background downloader.</summary>
    public void Start()
    {
        Directory.CreateDirectory(_dir);
        foreach (var d in _lib.GetDownloads().Reverse()) // oldest first, so the queue keeps the asked order
        {
            if (d.Path is not null && File.Exists(d.Path))
            {
                _files[d.Track.VideoId] = d.Path;
                if (d.ArtPath is not null && d.Track.ThumbnailUrl is { } thumb && File.Exists(d.ArtPath)) _artByThumb[thumb] = d.ArtPath;
            }
            else
            {
                lock (_gate) _queue.Add(d.Track); // never finished, or the file was deleted: fetch it again
            }
        }
        foreach (var part in Directory.EnumerateFiles(_dir, "*.part")) TryDelete(part);
        _ = Task.Run(WorkAsync);
    }

    public string? LocalPath(string videoId) => _files.TryGetValue(videoId, out var p) ? p : null;

    public bool IsDownloaded(string videoId) => _files.ContainsKey(videoId);

    /// <summary>Saved cover art for a thumbnail URL (so pictures show while offline).</summary>
    public string? ArtFor(string thumbnailUrl) => _artByThumb.TryGetValue(thumbnailUrl, out var p) ? p : null;

    public DownloadState StateOf(string videoId)
    {
        if (_files.ContainsKey(videoId)) return DownloadState.Done;
        lock (_gate)
        {
            if (_active?.Id == videoId) return DownloadState.Downloading;
            return _queue.Any(t => t.VideoId == videoId) ? DownloadState.Queued : DownloadState.None;
        }
    }

    /// <summary>0..1 for the song being downloaded right now.</summary>
    public double ProgressOf(string videoId)
    {
        lock (_gate) return _active?.Id == videoId ? _activeProgress : 0;
    }

    /// <summary>Songs waiting or downloading.</summary>
    public int PendingCount
    {
        get { lock (_gate) return _queue.Count; }
    }

    /// <summary>Copy of a song from the streaming cache, so downloading it needs no data. Set by the app.</summary>
    public Func<string, string?>? FromCache { get; set; }

    public IReadOnlyList<Track> PlayableTracks() => DownloadedTracks();

    /// <summary>Downloaded songs, newest first.</summary>
    public IReadOnlyList<Track> DownloadedTracks() =>
        _lib.GetDownloads().Where(d => _files.ContainsKey(d.Track.VideoId)).Select(d => d.Track).ToList();

    /// <summary>Everything on the download list (done or not), newest first.</summary>
    public IReadOnlyList<DownloadInfo> All() => _lib.GetDownloads();

    public long DownloadedBytes() => _lib.GetDownloads().Where(d => _files.ContainsKey(d.Track.VideoId)).Sum(d => d.Bytes);

    /// <summary>Video ids that smart downloads picked (and may swap out later).</summary>
    public IReadOnlySet<string> SmartIds() => _lib.SmartDownloadIds();

    /// <summary>
    /// Adds songs to download. <paramref name="smart"/>: picked by smart downloads, which may remove them later;
    /// asking for a song yourself always makes it yours (never removed automatically). Returns how many were new.
    /// </summary>
    public int Enqueue(IEnumerable<Track> tracks, bool smart = false)
    {
        var list = tracks.DistinctBy(t => t.VideoId).ToList();
        if (!smart) _lib.ClaimDownloads(list.Select(t => t.VideoId));
        var fresh = new List<Track>();
        lock (_gate)
        {
            foreach (var t in list)
            {
                if (_files.ContainsKey(t.VideoId) || _queue.Any(q => q.VideoId == t.VideoId)) continue;
                _queue.Add(t);
                _attempts.Remove(t.VideoId);
                fresh.Add(t);
            }
        }
        if (fresh.Count == 0) return 0;
        _lib.AddDownloads(fresh, _clock.Now, smart);
        foreach (var t in fresh) Changed?.Invoke(t.VideoId);
        _wake.Release();
        return fresh.Count;
    }

    /// <summary>
    /// Downloads a whole playlist / album / Liked songs and remembers where the songs came from, so Downloads and
    /// offline Home can show them together. Liked songs and your own playlists then stay downloaded (see
    /// <see cref="KeepGroupsDownloaded"/>). Returns how many songs were new.
    /// </summary>
    public int EnqueueGroup(string key, string title, string? thumbnailUrl, IReadOnlyList<Track> tracks)
    {
        _lib.SaveDownloadGroup(key, title, thumbnailUrl, tracks.Select(t => t.VideoId), _clock.Now);
        var n = Enqueue(tracks);
        GroupsChanged?.Invoke();
        return n;
    }

    /// <summary>Which collections were downloaded as a whole changed.</summary>
    public event Action? GroupsChanged;

    /// <summary>Forgets that a collection was downloaded (its songs stay unless removed separately).</summary>
    public void ForgetGroup(string key)
    {
        _lib.RemoveDownloadGroup(key);
        GroupsChanged?.Invoke();
    }

    /// <summary>
    /// Liked songs / your playlists that were downloaded: fetches songs added to them since (on this device or synced
    /// from another). Songs you removed a download of are not fetched again. Returns how many were queued.
    /// </summary>
    public int KeepGroupsDownloaded()
    {
        var live = _lib.GetDownloadGroups().Where(g => DownloadGroups.IsLive(g.Key)).Select(g => g.Key).ToList();
        if (live.Count == 0) return 0;
        var added = DownloadGroups.Added(live, key =>
            key == DownloadGroups.Liked ? _lib.GetLiked()
            : DownloadGroups.PlaylistUid(key) is { } uid && _lib.PlaylistIdByUid(uid) is { } id ? _lib.GetPlaylistTracks(id)
            : null,
            _lib.DownloadGroupSongs);
        var n = 0;
        foreach (var (key, tracks) in added)
        {
            var g = _lib.GetDownloadGroups().First(x => x.Key == key);
            _lib.SaveDownloadGroup(key, g.Title, g.ThumbnailUrl, tracks.Select(t => t.VideoId), g.AddedAt);
            n += Enqueue(tracks);
        }
        return n;
    }

    /// <summary>Deletes the song's file (or stops its download) and takes it off the list.</summary>
    public void Remove(IEnumerable<string> videoIds)
    {
        foreach (var id in videoIds.ToList())
        {
            lock (_gate)
            {
                _queue.RemoveAll(t => t.VideoId == id);
                if (_active?.Id == id) _active.Value.Cts.Cancel();
            }
            if (_files.TryRemove(id, out var path)) TryDelete(path);
            foreach (var kv in _artByThumb.Where(kv => Path.GetFileNameWithoutExtension(kv.Value) == id).ToList())
            {
                _artByThumb.TryRemove(kv.Key, out _);
                TryDelete(kv.Value);
            }
            _lib.RemoveDownload(id);
            Changed?.Invoke(id);
        }
    }

    /// <summary>Downloads wait while this is true (YouTube asked this connection for a bot check).</summary>
    public Func<bool>? Paused { get; set; }

    /// <summary>Pause between downloads (none in tests; the app spaces them a few seconds apart).</summary>
    public Func<TimeSpan> Gap { get; set; } = () => TimeSpan.Zero;

    // ---------- worker ----------

    private async Task WorkAsync()
    {
        var ct = _stop.Token;
        while (!ct.IsCancellationRequested)
        {
            Track? next;
            lock (_gate) next = _queue.FirstOrDefault();
            if (next is null || !Network.IsOnline || Paused?.Invoke() == true)
            {
                try { await _wake.WaitAsync(next is null ? Timeout.InfiniteTimeSpan : TimeSpan.FromMinutes(1), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                continue;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lock (_gate)
            {
                _active = (next.VideoId, cts);
                _activeProgress = 0;
            }
            Changed?.Invoke(next.VideoId);
            try
            {
                await DownloadAsync(next, cts.Token).ConfigureAwait(false);
                lock (_gate) _queue.RemoveAll(t => t.VideoId == next.VideoId);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // removed by the user while downloading
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Log.Warn($"Download failed for {next.VideoId}", e);
                if (!await Network.CheckNowAsync().ConfigureAwait(false))
                {
                    // the connection went: keep it queued, the loop waits until we're back
                }
                else
                {
                    int attempts;
                    lock (_gate)
                    {
                        attempts = _attempts[next.VideoId] = _attempts.GetValueOrDefault(next.VideoId) + 1;
                        _queue.RemoveAll(t => t.VideoId == next.VideoId);
                        if (attempts < MaxAttempts) _queue.Add(next); // try the others first
                    }
                    if (attempts >= MaxAttempts)
                    {
                        _lib.RemoveDownload(next.VideoId);
                        Failed?.Invoke($"Couldn't download {next.Title}");
                    }
                }
            }
            finally
            {
                lock (_gate) _active = null;
                Changed?.Invoke(next.VideoId);
            }
            // a gentle pace: a burst of lookups is what makes YouTube ask this connection for a bot check
            if (Gap() is { } gap && gap > TimeSpan.Zero)
            {
                try { await Task.Delay(gap, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task DownloadAsync(Track track, CancellationToken ct)
    {
        var id = track.VideoId;
        var part = Path.Combine(_dir, id + ".part");
        if (FromCache?.Invoke(id) is { } cached && File.Exists(cached))
        {
            // already streamed in full: copy it instead of downloading again
            File.Copy(cached, part, overwrite: true);
            var copy = Path.Combine(_dir, id + Path.GetExtension(cached));
            File.Move(part, copy, overwrite: true);
            await FinishAsync(track, copy, new FileInfo(copy).Length, ct).ConfigureAwait(false);
            return;
        }
        var url = await _resolver.ResolveAsync(id, ct).ConfigureAwait(false);
        long bytes;
        try
        {
            bytes = await FetchAsync(url, part, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone or HttpStatusCode.NotFound)
        {
            // a stale or wrongly-routed link: get a fresh one once
            _resolver.ReportBroken(id);
            _resolver.Invalidate(id);
            try
            {
                url = await _resolver.ResolveAsync(id, ct).ConfigureAwait(false);
                bytes = await FetchAsync(url, part, ct).ConfigureAwait(false);
            }
            catch
            {
                TryDelete(part);
                throw;
            }
        }
        catch
        {
            TryDelete(part);
            throw;
        }

        var file = Path.Combine(_dir, id + ExtensionFor(url));
        File.Move(part, file, overwrite: true);
        await FinishAsync(track, file, bytes, ct).ConfigureAwait(false);
    }

    private async Task FinishAsync(Track track, string file, long bytes, CancellationToken ct)
    {
        var id = track.VideoId;
        string? art = null;
        if (_saveArt is not null && track.ThumbnailUrl is { } thumb)
        {
            try { art = await _saveArt(track, Path.Combine(_dir, id + ".jpg"), ct).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException) { Log.Warn($"Art for download {id} failed", e); }
            if (art is not null) _artByThumb[thumb] = art;
        }

        _lib.SetDownloaded(id, file, art, bytes);
        _files[id] = file;
        Log.Info($"Downloaded {id} ({bytes / 1024} KB)");
    }

    private Task<long> FetchAsync(Uri url, string target, CancellationToken ct) =>
        ChunkedDownload.FetchAsync(_http, url, target, fraction =>
        {
            lock (_gate) _activeProgress = fraction;
            if (_active is { } a) Changed?.Invoke(a.Id);
        }, ct);

    /// <summary>googlevideo links carry the size ("clen") and type ("mime") in the query string.</summary>
    public static long? ContentLength(Uri url) =>
        long.TryParse(Query(url, "clen"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : null;

    public static string ExtensionFor(Uri url) => Query(url, "mime") switch
    {
        "audio/webm" => ".webm",
        "audio/mp4" => ".m4a",
        _ => ".audio",
    };

    private static string? Query(Uri url, string key)
    {
        foreach (var pair in url.Query.TrimStart('?').Split('&'))
        {
            var i = pair.IndexOf('=');
            if (i > 0 && pair[..i] == key) return Uri.UnescapeDataString(pair[(i + 1)..]);
        }
        return null;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        _stop.Cancel();
        lock (_gate) _active?.Cts.Cancel();
    }
}
