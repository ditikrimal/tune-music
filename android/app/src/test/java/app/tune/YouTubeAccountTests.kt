package app.tune

import app.tune.data.HomeLayout
import app.tune.data.HomeSection
import app.tune.data.YtSession
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Test
import java.security.MessageDigest

class YouTubeAccountTests {
    private val session = YtSession("HSID=a; SAPISID=sap123; SID=s", "visitor1", "chan||acct", "1")

    @Test fun sapisidhash_matches_the_windows_app_and_the_website() {
        val expected = MessageDigest.getInstance("SHA-1").digest("1700000000 sap123 https://music.youtube.com".toByteArray())
            .joinToString("") { "%02x".format(it) }
        assertEquals("SAPISIDHASH 1700000000_$expected", session.authorization(1700000000))
    }

    @Test fun secure_papisid_and_brand_channel() {
        assertEquals("x3", YtSession("__Secure-3PAPISID=x3", "v").sapisid)
        assertFalse(YtSession("SID=s", "v").isValid)
        assertEquals("chan", session.onBehalfOf)
        assertNull(session.copy(dataSyncId = "acct||").onBehalfOf)
    }

    @Test fun signed_in_home_is_speed_dial_then_youtube_then_the_vibe() {
        assertEquals(listOf(HomeSection.SpeedDial, HomeSection.Discovery, HomeSection.Vibe),
            HomeLayout.effective(HomeLayout.default, true).map { it.section })
        assertEquals(HomeLayout.default, HomeLayout.effective(HomeLayout.default, false))
    }
}
