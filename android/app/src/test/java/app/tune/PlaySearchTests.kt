package app.tune

import app.tune.data.ArtistRef
import app.tune.data.PlaySearch
import app.tune.data.PlaySearch.wanted
import app.tune.data.Track
import org.junit.Assert.assertEquals
import org.junit.Test

class PlaySearchTests {
    private val mine = listOf("Gym", "Late night drive", "Music")

    @Test fun nothing_named_carries_on() {
        for (s in listOf("", "music", "play some music", "play music from there", "play something in Tune")) assertEquals(s, PlaySearch.Resume, wanted(s, listOf("Gym")))
    }

    @Test fun own_music_by_name() {
        assertEquals(PlaySearch.Liked, wanted("my liked songs", mine)); assertEquals(PlaySearch.Liked, wanted("play my favourites", mine))
        assertEquals(PlaySearch.Downloads, wanted("downloaded songs", mine))
        assertEquals(PlaySearch.Mine(0), wanted("my gym playlist", mine)); assertEquals(PlaySearch.Mine(1), wanted("late night drive", mine))
        assertEquals(PlaySearch.Mine(1), wanted("the late night playlist", mine))
        assertEquals(PlaySearch.Mine(2), wanted("music", mine)) // a playlist really called that
    }

    @Test fun anything_else_is_searched() {
        assertEquals(PlaySearch.Search("Blinding Lights by The Weeknd"), wanted("play Blinding Lights by The Weeknd in Tune", mine))
        assertEquals(PlaySearch.Search("the album After Hours", album = true).album, wanted("the album After Hours", mine).let { (it as PlaySearch.Search).album })
        assertEquals("Late", (wanted("Late", mine) as PlaySearch.Search).query) // part of a playlist's name isn't the playlist
        assertEquals(PlaySearch.Search("Stay with Me"), wanted("Stay with Me", mine))
    }

    @Test fun the_release_beats_an_upload() {
        fun t(id: String, title: String, album: String?) = Track(id, title, listOf(ArtistRef("A", null)), album?.let { app.tune.data.AlbumRef(it, null) }, 200, null)
        val upload = t("u", "The Weeknd - Blinding Lights", null); val real = t("r", "Blinding Lights (Remastered)", "After Hours"); val other = t("o", "Save Your Tears", "After Hours")
        assertEquals("r", PlaySearch.official("Blinding Lights by the weeknd", upload, listOf(other, real))?.videoId)
        assertEquals(null, PlaySearch.official("some live set 2019", upload, listOf(other, real)))
        assertEquals("r", PlaySearch.official("anything", real, listOf(other))?.videoId)
    }

    @Test fun offline_every_word_must_be_there() {
        fun t(id: String, title: String, artist: String) = Track(id, title, listOf(ArtistRef(artist, null)), null, 200, null)
        val l = listOf(t("1", "Blinding Lights", "The Weeknd"), t("2", "Lights", "Someone"))
        assertEquals(listOf("1"), PlaySearch.matching("Blinding Lights by the weeknd", l).map { it.videoId })
        assertEquals(emptyList<Track>(), PlaySearch.matching("by", l))
    }
}
