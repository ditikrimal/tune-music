package app.tune.data

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Log
import org.json.JSONObject
import java.io.File
import java.security.KeyStore
import java.security.MessageDigest
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec
import kotlin.random.Random

/**
 * A signed-in YouTube Music session (port of Tune.Core YtSession): the cookies of music.youtube.com plus the page's
 * VISITOR_DATA, DATASYNC_ID and SESSION_INDEX, taken after the user signs in in a WebView (as Metrolist does).
 * Requests are signed like the website's: Cookie + "SAPISIDHASH ts_sha1(ts SAPISID origin)".
 */
data class YtSession(
    val cookie: String,
    val visitorData: String,
    val dataSyncId: String = "",
    val authUser: String = "0",
    val name: String? = null,
    val handle: String? = null,
    val photoUrl: String? = null,
) {
    val sapisid: String?
        get() {
            val c = parseCookies(cookie)
            return listOf("SAPISID", "__Secure-3PAPISID", "__Secure-1PAPISID").firstNotNullOfOrNull { c[it]?.takeIf(String::isNotEmpty) }
        }

    val isValid get() = sapisid != null && visitorData.isNotBlank()

    /** A brand channel picked on the website: DATASYNC_ID is "channel||account" then (sent as onBehalfOfUser). */
    val onBehalfOf: String?
        get() {
            val p = dataSyncId.split("||")
            return if (p.size == 2 && p[0].isNotEmpty() && p[1].isNotEmpty()) p[0] else null
        }

    fun authorization(nowSeconds: Long = System.currentTimeMillis() / 1000, origin: String = ORIGIN): String {
        val hash = MessageDigest.getInstance("SHA-1").digest("$nowSeconds $sapisid $origin".toByteArray())
            .joinToString("") { "%02x".format(it) }
        return "SAPISIDHASH ${nowSeconds}_$hash"
    }

    fun toJson(): String = JSONObject().put("cookie", cookie).put("visitorData", visitorData).put("dataSyncId", dataSyncId)
        .put("authUser", authUser).putOpt("name", name).putOpt("handle", handle).putOpt("photoUrl", photoUrl).toString()

    companion object {
        const val ORIGIN = "https://music.youtube.com"

        fun parseCookies(cookie: String): MutableMap<String, String> {
            val map = LinkedHashMap<String, String>()
            for (part in cookie.split(';')) {
                val p = part.trim()
                val eq = p.indexOf('=')
                if (eq > 0) map[p.substring(0, eq)] = p.substring(eq + 1)
            }
            return map
        }

        fun fromJson(json: String?): YtSession? = runCatching {
            val o = JSONObject(json ?: return null)
            YtSession(o.getString("cookie"), o.getString("visitorData"), o.optString("dataSyncId"), o.optString("authUser", "0"),
                o.optString("name").ifEmpty { null }, o.optString("handle").ifEmpty { null }, o.optString("photoUrl").ifEmpty { null })
        }.getOrNull()?.takeIf { it.isValid }
    }
}

/** The session, encrypted with an Android Keystore key (never leaves the phone, not in backups, never synced). */
class YtSessionStore(context: Context) {
    private val file = File(context.noBackupFilesDir, "yt-session.bin")

    private fun key(): SecretKey {
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (ks.getEntry(ALIAS, null) as? KeyStore.SecretKeyEntry)?.let { return it.secretKey }
        val gen = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
        gen.init(KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).build())
        return gen.generateKey()
    }

    fun load(): YtSession? = runCatching {
        if (!file.exists()) return null
        val bytes = file.readBytes()
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, bytes.copyOfRange(0, 12)))
        YtSession.fromJson(String(cipher.doFinal(bytes.copyOfRange(12, bytes.size))))
    }.onFailure { Log.w("Tune", "Saved YouTube Music sign-in unreadable", it) }.getOrNull()

    fun save(session: YtSession?) {
        runCatching {
            if (session == null) { file.delete(); return }
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.ENCRYPT_MODE, key())
            val tmp = File(file.path + ".tmp")
            tmp.writeBytes(cipher.iv + cipher.doFinal(session.toJson().toByteArray()))
            tmp.renameTo(file)
        }.onFailure { Log.w("Tune", "Couldn't save the YouTube Music sign-in", it) }
    }

    private companion object { const val ALIAS = "tune.youtube.session" }
}

/**
 * YouTube Music sign-in (port of Tune.Core YtAccount): installs the session on the InnerTube client and reports plays
 * so your YouTube history and recommendations follow Tune. Streams are still resolved signed out (NewPipe).
 */
class YtAccount(private val client: InnerTube, private val store: YtSessionStore) {
    /** Bumped on sign-in / sign-out (also when YouTube refuses a saved sign-in). */
    val version = kotlinx.coroutines.flow.MutableStateFlow(0)

    init {
        client.session = store.load()
        client.onSessionRejected = { store.save(null); version.value++ }
    }

    val session get() = client.session
    val isSignedIn get() = client.session != null

    /** Installs a session from the sign-in screen and fills in name and picture. Blocking: call off the main thread. */
    fun signIn(session: YtSession) {
        require(session.isValid) { "That sign-in didn't include a YouTube session." }
        client.session = session
        var s = session
        runCatching { s = withProfile(session, client.post("account/account_menu", JSONObject())) }
            .onFailure { Log.w("Tune", "YouTube account details unavailable", it) }
        client.session = s
        store.save(s)
        version.value++
    }

    fun signOut() {
        client.session = null
        store.save(null)
        version.value++
    }

    /** Adds a song to your YouTube Music history: the player's playback ping, then one watch-time ping. Blocking. */
    fun reportPlay(videoId: String, heardSeconds: Double, lengthSeconds: Double?): Boolean {
        if (!isSignedIn) return false
        return runCatching {
            val player = client.post("player", JSONObject().put("videoId", videoId))
            val playback = player.str("playbackTracking", "videostatsPlaybackUrl", "baseUrl") ?: return false
            val cpn = cpn()
            val ok = client.pingStats(statsUrl(playback, cpn))
            player.str("playbackTracking", "videostatsWatchtimeUrl", "baseUrl")?.let { wt ->
                val secs = "%.3f".format(java.util.Locale.US, heardSeconds)
                var extra = "&st=0&et=$secs&cmt=$secs&rt=$secs&final=1"
                if (lengthSeconds != null) extra += "&len=" + "%.3f".format(java.util.Locale.US, lengthSeconds)
                client.pingStats(statsUrl(wt, cpn) + extra)
            }
            ok
        }.onFailure { Log.w("Tune", "Couldn't report play of $videoId to YouTube", it) }.getOrDefault(false)
    }

    private fun statsUrl(base: String, cpn: String) =
        base + (if ('?' in base) "&" else "?") + "ver=2&c=WEB_REMIX&cver=${client.clientVersion}&cpn=$cpn"

    private fun cpn(): String {
        val alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_"
        return (1..16).map { alphabet[Random.nextInt(alphabet.length)] }.joinToString("")
    }

    companion object {
        fun withProfile(session: YtSession, menu: JSONObject): YtSession {
            val h = menu.find("activeAccountHeaderRenderer") ?: return session
            return session.copy(
                name = h.at("accountName").runsText() ?: session.name,
                handle = h.at("channelHandle").runsText() ?: h.at("email").runsText() ?: session.handle,
                photoUrl = h.at("accountPhoto").bestThumbnail() ?: session.photoUrl,
            )
        }
    }
}
