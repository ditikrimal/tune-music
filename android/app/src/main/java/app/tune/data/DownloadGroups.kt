package app.tune.data

/** A playlist, album or Liked songs that was downloaded as a whole (keys: see [DownloadGroups]). */
data class DownloadGroup(val key: String, val title: String, val thumbnail: String?, val addedAt: Long)

/** A shelf of songs that play offline: Liked songs, one of your playlists, a downloaded album / playlist, or the rest. */
data class OfflineGroup(val key: String, val title: String, val thumbnail: String?, val tracks: List<Track>) {
    val isLiked get() = key == DownloadGroups.LIKED
}

data class PlaylistMembers(val uid: String, val name: String, val thumbnail: String?, val videoIds: List<String>)

/**
 * Sorts downloaded songs by where they came from (mirrors Windows Core/Offline/DownloadGroups.cs — keep in step).
 * Keys: "liked", "playlist:{uid}" (your playlists), "yt:{playlistId}", "album:{browseId}"; "songs" = the rest; "all".
 * Liked songs and your playlists are live: whatever is in them now and plays offline shows up. Downloaded YouTube
 * playlists / albums keep the songs they had.
 */
object DownloadGroups {
    const val ALL = "all"
    const val LIKED = "liked"
    const val SONGS = "songs"

    fun playlistKey(uid: String) = "playlist:$uid"
    fun ytKey(playlistId: String) = "yt:$playlistId"
    fun albumKey(browseId: String) = "album:$browseId"

    /** Liked songs / your playlists: downloading them keeps new songs downloaded too. */
    fun isLive(key: String) = key == LIKED || key.startsWith("playlist:")

    fun playlistUid(key: String): String? = if (key.startsWith("playlist:")) key.removePrefix("playlist:") else null

    /** Order: Liked songs, your playlists, downloaded albums / playlists (newest first), then "Other songs". Empty ones left out. */
    fun build(songs: List<Track>, likedIds: List<String>, playlists: List<PlaylistMembers>,
              saved: List<Pair<DownloadGroup, List<String>>>): List<OfflineGroup> {
        val byId = LinkedHashMap<String, Track>()
        for (t in songs) byId.putIfAbsent(t.videoId, t)
        val grouped = HashSet<String>()
        val list = ArrayList<OfflineGroup>()
        fun add(key: String, title: String, thumb: String?, ids: List<String>) {
            val tracks = ids.distinct().mapNotNull { byId[it] }
            if (tracks.isEmpty()) return
            tracks.forEach { grouped += it.videoId }
            list += OfflineGroup(key, title, thumb ?: tracks[0].thumbnail, tracks)
        }
        add(LIKED, "Liked songs", null, likedIds)
        for (p in playlists) add(playlistKey(p.uid), p.name, p.thumbnail, p.videoIds)
        for ((g, ids) in saved) if (!isLive(g.key)) add(g.key, g.title, g.thumbnail, ids)
        if (list.isNotEmpty()) add(SONGS, "Other songs", null, songs.map { it.videoId }.filter { it !in grouped })
        return list
    }

    /** The songs of [key] ("all" or unknown → every song). */
    fun pick(songs: List<Track>, groups: List<OfflineGroup>, key: String?): List<Track> =
        if (key == null || key == ALL) songs else groups.firstOrNull { it.key == key }?.tracks ?: songs

    /** Live groups downloaded as a whole: per group, songs added since (not in [recorded]). Removed downloads stay recorded. */
    fun added(liveKeys: List<String>, members: (String) -> List<Track>?, recorded: (String) -> kotlin.collections.Collection<String>): List<Pair<String, List<Track>>> =
        liveKeys.mapNotNull { key ->
            val had = recorded(key).toHashSet()
            val fresh = members(key).orEmpty().filter { it.videoId !in had }.distinctBy { it.videoId }
            if (fresh.isEmpty()) null else key to fresh
        }
}
