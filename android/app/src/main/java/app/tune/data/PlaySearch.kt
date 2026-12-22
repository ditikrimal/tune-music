package app.tune.data

/** "Play …" said to an assistant (or sent by another app): what boss's words mean in Tune. */
object PlaySearch {
    sealed interface Wanted
    /** Nothing named: carry on with the queue. */
    data object Resume : Wanted
    data object Liked : Wanted
    data object Downloads : Wanted
    data class Mine(val index: Int) : Wanted
    data class Search(val query: String, val album: Boolean = false, val playlist: Boolean = false) : Wanted

    private val filler = Regex("^(hey |please |can you |play |put on |start |some |me |a |the |my |song |songs |track |music (by|from) |songs? (by|from) )+", RegexOption.IGNORE_CASE)
    private val whereAt = Regex("\\s*\\b(on|in|from|with|using) (tune|there|the tune app|tune app)\\W*$", RegexOption.IGNORE_CASE)
    private fun plain(s: String) = s.lowercase().split(Regex("[^\\p{L}\\p{N}]+")).filter { it.isNotEmpty() }.joinToString(" ")

    fun wanted(said: String, playlists: List<String>): Wanted {
        val asked = said.replace(whereAt, "").trim()
        // The user's own playlist by its exact name first: it may be called "Some songs" or "Music".
        val names = playlists.map(::plain)
        names.indexOf(plain(asked)).takeIf { it >= 0 && names[it].isNotEmpty() }?.let { return Mine(it) }
        val q = asked.replace(filler, "").trim()
        val p = plain(q)
        if (p in setOf("", "music", "something", "anything", "songs", "song", "it", "tune", "again")) return Resume
        if (Regex("^(liked|likes|favou?rites?|favou?rite (songs|music)|liked (songs|music)|songs i like)$").matches(p)) return Liked
        if (Regex("^(downloads|downloaded|downloaded (songs|music)|offline (songs|music))$").matches(p)) return Downloads
        val playlist = Regex("\\bplay ?list\\b", RegexOption.IGNORE_CASE)
        val bare = plain(q.replace(playlist, " "))
        names.indexOf(bare).takeIf { it >= 0 && bare.isNotEmpty() }?.let { return Mine(it) }
        if (playlist.containsMatchIn(q) && bare.isNotEmpty())
            names.indexOfFirst { n -> n.isNotEmpty() && bare.split(" ").all { it in n.split(" ") } }.takeIf { it >= 0 }?.let { return Mine(it) }
        return Search(q, album = Regex("\\balbum\\b", RegexOption.IGNORE_CASE).containsMatchIn(q), playlist = playlist.containsMatchIn(q))
    }

    /** The songs to play for [w], best guess first; empty if nothing was found. Blocking: never on the main thread. */
    fun songs(w: Wanted, lib: Library, yt: YtMusic, online: Boolean, playable: (String) -> Boolean): List<Track> {
        fun saved() = lib.downloads().map { it.track }.filter { playable(it.videoId) }
        val list = when (w) {
            Resume -> emptyList()
            Liked -> lib.liked()
            Downloads -> saved()
            is Mine -> lib.playlists().getOrNull(w.index)?.let { lib.playlistTracks(it.id) }.orEmpty()
            is Search -> return if (online) found(w, yt) else matching(w.query, (saved() + lib.liked()).distinctBy { it.videoId }.filter { playable(it.videoId) })
        }
        return if (online) list else list.filter { playable(it.videoId) }
    }

    /** Offline: songs on the phone with every word of [query] in the title or artist. */
    fun matching(query: String, tracks: List<Track>): List<Track> {
        val words = plain(query).split(" ").filter { it.length > 2 && it != "by" }
        return if (words.isEmpty()) emptyList() else tracks.filter { t -> plain("${t.title} ${t.artistLine} ${t.album?.title.orEmpty()}").let { s -> words.all { it in s } } }
    }

    /** The real release rather than someone's upload of it (found on the phone: the top hit for a song was a fan channel's video). */
    fun official(query: String, top: Track?, songs: List<Track>): Track? {
        if (top?.album != null) return top
        val said = plain(query).split(" ")
        return songs.take(5).firstOrNull { s -> s.album != null && plain(s.title.replace(Regex("[(\\[].*"), "")).split(" ").all { it in said || it.isEmpty() } }
    }

    private fun found(w: Search, yt: YtMusic): List<Track> {
        val r = yt.search(w.query)
        fun open(c: Card): List<Track> = runCatching {
            when (c.kind) {
                CardKind.Song -> listOfNotNull(c.track)
                CardKind.Album -> c.browseId?.let { yt.album(it).tracks }.orEmpty()
                CardKind.Playlist -> (c.playlistId ?: c.browseId)?.let { yt.playlist(it).tracks }.orEmpty()
                CardKind.Artist -> c.browseId?.let { yt.artist(it).topSongs }.orEmpty()
            }
        }.getOrDefault(emptyList())
        val named = if (w.album) r.albums.firstOrNull() else if (w.playlist) r.playlists.firstOrNull() else null
        named?.let(::open)?.takeIf { it.isNotEmpty() }?.let { return it }
        if (r.top?.kind == CardKind.Song) official(w.query, r.top.track, r.songs)?.let { return listOf(it) }
        return r.top?.let(::open)?.takeIf { it.isNotEmpty() } ?: r.songs.take(1)
    }
}
