using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Tune.Core.Util;
using Tune.Core.YtMusic;

namespace Tune.App.Shell;

/// <summary>
/// Google's own sign-in page in a WebView2 window. Once it lands on music.youtube.com signed in, the window reads the
/// site's cookies and its VISITOR_DATA / DATASYNC_ID / SESSION_INDEX and closes: that is the YouTube Music session.
/// The password only ever goes to Google. WebView2 is created here and gone when the window closes.
/// </summary>
public sealed class YtLoginWindow : Window
{
    private const string LoginUrl = "https://accounts.google.com/ServiceLogin?continue=https%3A%2F%2Fmusic.youtube.com%2F";

    private readonly string _profileDir;
    private readonly WebView2 _web = new();
    private readonly TextBlock _status;
    private bool _extracting;

    public YtSession? Result { get; private set; }

    private YtLoginWindow(string profileDir)
    {
        _profileDir = profileDir;
        Title = "Sign in to YouTube Music";
        Width = 520;
        Height = 760;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (Brush)Application.Current.FindResource("BaseBrush");
        ShowInTaskbar = false;

        _status = new TextBlock
        {
            Text = "Sign in with the Google account you use for YouTube Music.",
            Margin = new Thickness(18, 12, 18, 12),
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.FindResource("Subtle"),
        };
        var root = new DockPanel();
        DockPanel.SetDock(_status, Dock.Top);
        root.Children.Add(_status);
        root.Children.Add(_web);
        Content = root;

        Loaded += async (_, _) => await StartAsync();
        Closed += (_, _) => _web.Dispose();
    }

    /// <summary>Shows the window; the session, or null when the user closed it.</summary>
    public static YtSession? SignIn(Window? owner, string dataDir)
    {
        var w = new YtLoginWindow(ProfileDir(dataDir)) { Owner = owner };
        w.ShowDialog();
        return w.Result;
    }

    public static string ProfileDir(string dataDir) => Path.Combine(dataDir, "webview");

    /// <summary>Sign-out: forget the browser's Google cookies too, so the next sign-in starts clean.</summary>
    public static void ForgetBrowser(string dataDir)
    {
        try
        {
            if (Directory.Exists(ProfileDir(dataDir))) Directory.Delete(ProfileDir(dataDir), recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("Couldn't clear the sign-in browser data", e);
        }
    }

    private async Task StartAsync()
    {
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: _profileDir);
            await _web.EnsureCoreWebView2Async(env);
        }
        catch (Exception e) when (e is WebView2RuntimeNotFoundException or System.Runtime.InteropServices.COMException)
        {
            Log.Warn("WebView2 unavailable", e);
            _status.Text = "Signing in needs Microsoft Edge WebView2. Install it from microsoft.com/edge/webview2 and try again.";
            return;
        }
        var core = _web.CoreWebView2;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.NavigationStarting += (_, e) =>
        {
            if (!Allowed(e.Uri)) e.Cancel = true;
        };
        core.NewWindowRequested += (_, e) =>
        {
            // popups (Workspace sign-in, "learn more") open in this window instead
            e.Handled = true;
            if (Allowed(e.Uri)) core.Navigate(e.Uri);
        };
        core.NavigationCompleted += async (_, _) => await TryFinishAsync();
        core.Navigate(LoginUrl);
    }

    // Workspace accounts may hop to their own identity provider: any https page is fine, nothing else is
    private static bool Allowed(string url) =>
        url == "about:blank" || Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https";

    private async Task TryFinishAsync()
    {
        var core = _web.CoreWebView2;
        if (_extracting || core is null || !Uri.TryCreate(core.Source, UriKind.Absolute, out var page) || page.Host != "music.youtube.com") return;
        _extracting = true;
        try
        {
            for (var attempt = 0; attempt < 10 && IsLoaded; attempt++)
            {
                var cookies = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var url in new[] { "https://www.youtube.com", "https://music.youtube.com" })
                    foreach (var c in await core.CookieManager.GetCookiesAsync(url))
                        cookies[c.Name] = c.Value;
                var cookie = string.Join("; ", cookies.Select(kv => $"{kv.Key}={kv.Value}"));
                const string script = """
                    (() => { const y = window.yt && window.yt.config_ || {}; const c = window.ytcfg && window.ytcfg.data_ || {};
                      return { visitorData: y.VISITOR_DATA || c.VISITOR_DATA || null, dataSyncId: y.DATASYNC_ID || c.DATASYNC_ID || null,
                               authUser: String(y.SESSION_INDEX ?? c.SESSION_INDEX ?? '0'), loggedIn: !!(y.LOGGED_IN ?? c.LOGGED_IN) }; })()
                    """;
                using var cfg = JsonDocument.Parse(await core.ExecuteScriptAsync(script));
                string? Read(string key) => cfg.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                var session = new YtSession(cookie, Read("visitorData") ?? "", Read("dataSyncId") ?? "", Read("authUser") ?? "0");
                if (session.IsValid)
                {
                    Result = session;
                    Close();
                    return;
                }
                if (attempt == 0 && session.Sapisid is null)
                {
                    // on YouTube Music but not signed in (e.g. "Not now"): back to the sign-in page
                    _status.Text = "Not signed in yet. Sign in with your Google account.";
                    if (cfg.RootElement.TryGetProperty("loggedIn", out var li) && li.ValueKind == JsonValueKind.False)
                    {
                        core.Navigate(LoginUrl);
                        return;
                    }
                }
                _status.Text = "Finishing sign-in…";
                await Task.Delay(500);
            }
            _status.Text = "Couldn't read the sign-in. Close this window and try again.";
        }
        catch (Exception e)
        {
            Log.Warn("Reading the YouTube Music sign-in failed", e);
            _status.Text = "Couldn't read the sign-in: " + e.Message;
        }
        finally
        {
            _extracting = false;
        }
    }
}
