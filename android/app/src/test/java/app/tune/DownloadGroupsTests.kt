package app.tune

import app.tune.data.ArtistRef
import app.tune.data.DownloadGroup
import app.tune.data.DownloadGroups
import app.tune.data.PlaylistMembers
import app.tune.data.Track
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class DownloadGroupsTests {
    private fun t(id: String) = Track(id, "Song $id", listOf(ArtistRef("A", null)), null, 200, null)

    @Test fun groups_by_liked_playlists_saved_collections_and_the_rest() {
        val songs = listOf(t("a"), t("b"), t("c"), t("d"), t("e"))
        val groups = DownloadGroups.build(songs, listOf("a", "zz"), listOf(PlaylistMembers("u1", "Road trip", null, listOf("b", "c", "x"))),
            listOf(DownloadGroup("album:M", "Some album", null, 0L) to listOf("d", "c"), DownloadGroup("liked", "Liked songs", null, 0L) to listOf("a")))
        assertEquals(listOf("Liked songs", "Road trip", "Some album", "Other songs"), groups.map { it.title })
        assertEquals(listOf("b", "c"), groups[1].tracks.map { it.videoId })
        assertEquals(listOf("d", "c"), groups[2].tracks.map { it.videoId })
        assertEquals(listOf("e"), groups[3].tracks.map { it.videoId })
    }

    @Test fun nothing_grouped_means_no_shelves() {
        assertTrue(DownloadGroups.build(listOf(t("a")), listOf("y"), emptyList(), emptyList()).isEmpty())
    }

    @Test fun live_groups_report_only_songs_added_since() {
        val added = DownloadGroups.added(listOf("liked", "playlist:u"), { k -> if (k == "liked") listOf(t("a"), t("b")) else listOf(t("c")) },
            { k -> if (k == "liked") listOf("a") else listOf("c") })
        assertEquals(listOf("liked" to listOf("b")), added.map { it.first to it.second.map { s -> s.videoId } })
    }
}
