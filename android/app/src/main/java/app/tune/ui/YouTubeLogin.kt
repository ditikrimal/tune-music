package app.tune.ui

import android.annotation.SuppressLint
import android.webkit.CookieManager
import android.webkit.WebResourceRequest
import android.webkit.WebView
import android.webkit.WebViewClient
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import app.tune.data.YtSession
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import org.json.JSONObject

private const val LOGIN_URL = "https://accounts.google.com/ServiceLogin?continue=https%3A%2F%2Fmusic.youtube.com%2F"

/**
 * Google's own sign-in page in a WebView (as Metrolist does). Once it lands on music.youtube.com signed in, the
 * screen reads the site's cookies and its VISITOR_DATA / DATASYNC_ID / SESSION_INDEX: that is the session.
 * The password only ever goes to Google. Screenshots are blocked while it's open.
 */
@SuppressLint("SetJavaScriptEnabled")
@Composable
fun YouTubeLoginScreen() {
    val app = LocalApp.current
    val c = LocalTune.current
    val scope = rememberCoroutineScope()
    var status by remember { mutableStateOf("Sign in with the Google account you use for YouTube Music.") }
    var finishing by remember { mutableStateOf(false) }
    var web by remember { mutableStateOf<WebView?>(null) }
    val activity = androidx.compose.ui.platform.LocalContext.current as? android.app.Activity

    DisposableEffect(Unit) {
        activity?.window?.addFlags(android.view.WindowManager.LayoutParams.FLAG_SECURE)
        onDispose {
            activity?.window?.clearFlags(android.view.WindowManager.LayoutParams.FLAG_SECURE)
            web?.apply { stopLoading(); destroy() }
        }
    }
    BackHandler { if (web?.canGoBack() == true) web?.goBack() else app.nav.popBackStack() }

    fun config(view: WebView, key: String): CompletableDeferred<String?> {
        val d = CompletableDeferred<String?>()
        view.evaluateJavascript("(() => { const y = window.yt && window.yt.config_ || {}; const c = window.ytcfg && window.ytcfg.data_ || {}; " +
            "const v = y.$key ?? c.$key; return v == null ? null : String(v); })()") { raw ->
            d.complete(raw?.takeUnless { it == "null" }?.let { runCatching { JSONObject("{\"v\":$it}").optString("v") }.getOrNull() })
        }
        return d
    }

    fun tryFinish(view: WebView) {
        if (finishing || android.net.Uri.parse(view.url ?: return).host != "music.youtube.com") return
        finishing = true
        scope.launch {
            try {
                repeat(10) {
                    val cm = CookieManager.getInstance()
                    val cookie = listOfNotNull(cm.getCookie("https://www.youtube.com"), cm.getCookie("https://music.youtube.com"))
                        .flatMap { YtSession.parseCookies(it).entries }.associate { it.key to it.value }
                        .entries.joinToString("; ") { "${it.key}=${it.value}" }
                    val session = withTimeoutOrNull(5_000) {
                        YtSession(cookie, config(view, "VISITOR_DATA").await().orEmpty(), config(view, "DATASYNC_ID").await().orEmpty(),
                            config(view, "SESSION_INDEX").await() ?: "0")
                    }
                    if (session != null && session.isValid) {
                        status = "Finishing sign-in…"
                        withContext(Dispatchers.IO) { app.graph.youtube.signIn(session) }
                        app.graph.toast("Signed in to YouTube Music" + (app.graph.youtube.session?.name?.let { " as $it" } ?: ""))
                        app.nav.popBackStack()
                        return@launch
                    }
                    if (it == 0 && session?.sapisid == null && config(view, "LOGGED_IN").await() == "false") {
                        status = "Not signed in yet. Sign in with your Google account."
                        view.loadUrl(LOGIN_URL)
                        return@launch
                    }
                    delay(500)
                }
                status = "Couldn't read the sign-in. Go back and try again."
            } catch (e: Exception) {
                if (e is kotlinx.coroutines.CancellationException) throw e
                android.util.Log.w("Tune", "Reading the YouTube Music sign-in failed", e)
                status = "Couldn't sign in: ${e.message}"
            } finally {
                finishing = false
            }
        }
    }

    Column(Modifier.fillMaxSize().background(c.base).statusBarsPadding().navigationBarsPadding()) {
        Row(Modifier.fillMaxWidth().padding(start = 4.dp, end = 16.dp), verticalAlignment = Alignment.CenterVertically) {
            IconBtn(Ico.Close, "Close", tint = c.text) { app.nav.popBackStack() }
            Text(status, style = Type.caption, color = c.subtle, modifier = Modifier.weight(1f))
        }
        AndroidView(modifier = Modifier.fillMaxSize(), factory = { ctx ->
            WebView(ctx).apply {
                settings.javaScriptEnabled = true
                settings.domStorageEnabled = true
                settings.allowFileAccess = false
                settings.allowContentAccess = false
                settings.mixedContentMode = android.webkit.WebSettings.MIXED_CONTENT_NEVER_ALLOW
                CookieManager.getInstance().setAcceptCookie(true)
                CookieManager.getInstance().setAcceptThirdPartyCookies(this, true)
                webViewClient = object : WebViewClient() {
                    // Workspace accounts may hop to their own sign-in page: any https page is fine, nothing else is
                    override fun shouldOverrideUrlLoading(view: WebView, request: WebResourceRequest) = request.url.scheme != "https"
                    override fun onPageFinished(view: WebView, url: String?) = tryFinish(view)
                }
                loadUrl(LOGIN_URL)
                web = this
            }
        })
    }
}

/** Sign-out: forget the WebView's Google cookies too, so the next sign-in starts clean. */
fun forgetYouTubeBrowser() {
    CookieManager.getInstance().removeAllCookies(null)
    CookieManager.getInstance().flush()
}
