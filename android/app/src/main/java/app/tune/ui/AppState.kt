package app.tune.ui

import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import androidx.navigation.NavHostController
import app.tune.Graph
import app.tune.data.Card
import app.tune.data.CardKind
import app.tune.data.Track
import app.tune.playback.PlayerConnection
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

/** App-wide UI state and actions every screen can reach (via [LocalApp]). */
class AppState(val graph: Graph, val player: PlayerConnection, val nav: NavHostController) {
    /** Song whose action sheet is open. */
    var menuFor by mutableStateOf<Track?>(null)
    var menuPlaylistId by mutableStateOf<Long?>(null)
    var menuPlaylistIndex by mutableStateOf(-1)
    /** Songs waiting for "Add to playlist" (one from a menu, or many chosen). */
    var addToPlaylist by mutableStateOf<List<Track>?>(null)

    /** Set from an options sheet's "Select songs": the page opens in selection mode. */
    var startSelecting by mutableStateOf<String?>(null)

    fun notInterested(t: Track) {
        graph.library.setNotInterested(t.videoId)
        graph.toast("Got it — you won't get this song in recommendations")
        homeChanged++
    }
    var nowPlayingOpen by mutableStateOf(false)
    var queueOpen by mutableStateOf(false)

    fun openCard(card: Card) {
        when (card.kind) {
            CardKind.Song -> card.track?.let { player.playRadio(it) }
            CardKind.Album -> card.browseId?.let { nav.navigate("album/$it") }
            CardKind.Playlist -> {
                val p = card.playlistId ?: card.browseId
                if (p != null && p.startsWith("tune:")) graph.library.playlistIdByUid(p.removePrefix("tune:"))?.let { nav.navigate("local/$it") }
                else p?.let { nav.navigate("ytplaylist/$it") }
            }
            CardKind.Artist -> card.browseId?.let { nav.navigate("artist/$it") }
        }
    }

    /** The options sheet for a playlist or album (long-press, or ⋯ on its page). */
    var collectionMenuFor by mutableStateOf<CollectionTarget?>(null)
    var renamePlaylistId by mutableStateOf<Long?>(null)

    /** Long-press on an album/playlist card: its options sheet. */
    fun showCardMenu(card: Card) {
        CollectionTarget.of(card) { graph.library.playlistIdByUid(it) }?.let { collectionMenuFor = it }
    }

    fun isPinned(card: Card) = app.tune.data.SpeedDialPins.isPinned(graph.library, card)

    /** Pin to / unpin from the speed dial (Home rebuilds). */
    fun togglePin(card: Card) {
        val pinned = app.tune.data.SpeedDialPins.toggle(graph.library, card)
        graph.toast(if (pinned) "Pinned to speed dial" else "Removed from speed dial")
        homeChanged++
    }

    /** Ticks when pins or the Home layout change: Home rebuilds. */
    var homeChanged by mutableStateOf(0)

    /** "Show all" on a row: playlists open as playlists, releases (albums, singles) as a grid page. */
    fun openMore(shelf: app.tune.data.Shelf, owner: String?) {
        val link = shelf.more ?: return
        if (link.browseId.startsWith("VL")) nav.navigate("ytplaylist/${link.browseId.removePrefix("VL")}")
        else nav.navigate("grid/${android.net.Uri.encode(link.browseId)}/${android.net.Uri.encode(link.params ?: "-")}/" +
            "${android.net.Uri.encode(shelf.title)}/${android.net.Uri.encode(owner ?: "-")}")
    }

    fun openArtist(browseId: String?) { if (browseId != null) { nowPlayingOpen = false; nav.navigate("artist/$browseId") } }

    fun toggleLike(t: Track) {
        val now = !graph.library.isLiked(t.videoId)
        graph.library.setLiked(t, now)
        graph.toast(if (now) "Saved to Liked songs" else "Removed from Liked songs")
    }

    fun download(tracks: List<Track>) {
        val n = graph.downloads.enqueue(tracks)
        graph.toast(when (n) { 0 -> "Already downloaded"; 1 -> "Downloading ${tracks.first().title}"; else -> "Downloading $n songs" })
    }

    /** Downloads a whole playlist / album / Liked songs, grouped by where it came from; Liked and your playlists stay downloaded. */
    fun downloadCollection(key: String?, title: String, thumb: String?, tracks: List<Track>) {
        if (key == null) { download(tracks); return }
        val n = graph.downloads.enqueueGroup(key, title, thumb, tracks)
        val keeps = if (app.tune.data.DownloadGroups.isLive(key)) " \u2022 new songs download too" else ""
        graph.toast((when (n) { 0 -> "Already downloaded"; 1 -> "Downloading 1 song"; else -> "Downloading $n songs" }) + keeps)
    }

    /** "Remove downloads" on a playlist / album: also stops keeping it downloaded. */
    fun removeCollectionDownloads(key: String?, tracks: List<Track>) {
        val mine = tracks.filter { graph.downloads.stateOf(it.videoId) != app.tune.data.DownloadState.None }
        if (mine.isEmpty()) { key?.let(graph.downloads::forgetGroup); return }
        removeDownloads(mine) { key?.let(graph.downloads::forgetGroup) }
    }

    fun removeDownloads(tracks: List<Track>, then: () -> Unit = {}) {
        if (tracks.isEmpty()) return
        val what = if (tracks.size == 1) "“${tracks[0].title}”" else "${tracks.size} songs"
        ask(if (tracks.size == 1) "Remove download?" else "Remove ${tracks.size} downloads?", "$what will need internet to play again.", "Remove") {
            graph.downloads.remove(tracks.map { it.videoId })
            then()
            graph.toast(if (tracks.size == 1) "Removed download" else "Removed ${tracks.size} downloads")
        }
    }

    /** "Are you sure?" before anything is removed or deleted (shown by ConfirmDialogHost). */
    data class Confirmation(val title: String, val message: String, val ok: String, val action: () -> Unit)
    var confirmation by mutableStateOf<Confirmation?>(null)
    fun ask(title: String, message: String, ok: String, action: () -> Unit) { confirmation = Confirmation(title, message, ok, action) }

    /** Imports a YouTube Music playlist link into the library; returns a message and the new playlist id. */
    suspend fun importPlaylist(link: String): Pair<String, Long?> {
        val listId = app.tune.data.PlaylistLinks.parse(link) ?: return "That doesn\u2019t look like a playlist link. It should contain list=\u2026" to null
        val col = withContext(Dispatchers.IO) { runCatching { graph.yt.playlist(listId) }.getOrNull() }
            ?: return "Couldn\u2019t import \u2014 check the link and your connection." to null
        if (col.tracks.isEmpty()) return "That playlist is empty or private (only public and unlisted playlists can be imported)." to null
        val id = withContext(Dispatchers.IO) { graph.library.createPlaylist(col.title).also { graph.library.addManyToPlaylist(it, col.tracks) } }
        graph.toast("Imported ${col.title}")
        return "Imported ${col.tracks.size} songs into \u201c${col.title}\u201d." to id
    }

    /** Offline and not downloaded: the song can't play right now. */
    fun unavailable(t: Track) = !graph.online.value && !graph.isAvailableOffline(t.videoId)

    /** Plays a list, but offline it skips to the downloaded songs (same rules as the Windows app). */
    fun playList(tracks: List<Track>, index: Int, shuffle: Boolean = false) {
        if (tracks.isEmpty()) return
        if (!graph.online.value) {
            val local = tracks.filter { graph.isAvailableOffline(it.videoId) }
            if (local.isEmpty()) { graph.toast("You're offline and none of these songs are downloaded"); return }
            val start = tracks.getOrNull(index)?.let { local.indexOf(it) }?.takeIf { it >= 0 } ?: 0
            player.playList(local, if (shuffle) local.indices.random() else start, shuffle)
            return
        }
        player.playList(tracks, if (shuffle) tracks.indices.random() else index, shuffle)
    }
}

val LocalApp = staticCompositionLocalOf<AppState> { error("no app state") }

/** Loads something once per screen instance and survives configuration changes / back navigation. */
class Loader<T> : ViewModel() {
    private val _state = MutableStateFlow<Result<T>?>(null)
    val state: StateFlow<Result<T>?> = _state
    private var started = false

    fun load(force: Boolean = false, block: suspend () -> T) {
        if (started && !force) return
        started = true
        if (force) _state.value = null
        viewModelScope.launch { _state.value = withContext(Dispatchers.IO) { runCatching { block() } } }
    }

    private val _refreshing = MutableStateFlow(false)
    val refreshing: StateFlow<Boolean> = _refreshing

    /** Pull-to-refresh: reload but keep showing the old content until the new one is ready (and if it fails). */
    fun refresh(block: suspend () -> T) {
        if (_refreshing.value) return
        started = true
        _refreshing.value = true
        viewModelScope.launch {
            val r = withContext(Dispatchers.IO) { runCatching { block() } }
            if (r.isSuccess || _state.value == null) _state.value = r
            _refreshing.value = false
        }
    }
}

@Composable
fun greeting(): String = when (java.time.LocalTime.now().hour) {
    in 0..4 -> "Good evening"
    in 5..11 -> "Good morning"
    in 12..17 -> "Good afternoon"
    else -> "Good evening"
}
