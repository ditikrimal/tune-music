using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Tune.App.ViewModels;

namespace Tune.App.Shell;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Platform.ScrollBench.StartIfAsked(this);
        StateChanged += (_, _) => OnWindowStateChanged();
        // the page header fades to the playing song's colour (or the theme's)
        Tune.App.Platform.ThemeManager.HeaderChanged += c => Dispatcher.BeginInvoke(() =>
            HeaderFill.BeginAnimation(System.Windows.Media.SolidColorBrush.ColorProperty,
                new System.Windows.Media.Animation.ColorAnimation(c, TimeSpan.FromMilliseconds(700))
                {
                    EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut },
                }));
        DataContextChanged += (_, _) =>
        {
            if (DataContext is not ShellViewModel vm) return;
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ShellViewModel.Page)) AnimatePageIn(); };
            vm.Player.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PlayerBarViewModel.IsPlaying)) UpdateSpin(vm.Player.IsPlaying);
            };
            Loaded += (_, _) =>
            {
                UpdateSpin(vm.Player.IsPlaying);
                Dispatcher.BeginInvoke(WarmFullScreen, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            };
            // full-screen Now Playing: the window covers the whole monitor while it's open
            vm.NowPlaying.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(NowPlayingViewModel.IsFullScreen)) SetFullScreen(vm.NowPlaying.IsFullScreen);
            };
        };
                SourceInitialized += (_, _) =>
        {
            UseRoundedCorners();
            Tune.App.Platform.Backdrop.Apply(this, Tune.App.Platform.ThemeManager.Translucent);
            Tune.App.Platform.ThemeManager.TranslucencyChanged += () =>
                Tune.App.Platform.Backdrop.Apply(this, Tune.App.Platform.ThemeManager.Translucent);
            RestorePlacement();
        };
    }

    private Tune.App.Platform.FullScreen? _full;
    private bool _fullShownOnce;

    /// <summary>Lays the full-screen view out once while idle, so its first appearance doesn't stall the transition.</summary>
    private void WarmFullScreen()
    {
        if (Immersive.Visibility != Visibility.Collapsed) return;
        Immersive.Visibility = Visibility.Hidden;
        Immersive.Measure(new Size(ActualWidth, ActualHeight));
        Immersive.Arrange(new Rect(0, 0, ActualWidth, ActualHeight));
        Immersive.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Into / out of full screen as one smooth motion: a picture of the window grows to fill the monitor (or shrinks
    /// back) and crossfades into the result, while the real window switches underneath, cloaked.
    /// </summary>
    private void SetFullScreen(bool on)
    {
        _full ??= new Tune.App.Platform.FullScreen(this);
        void Switch()
        {
            if (on) _full.Enter(); else _full.Exit();
            Immersive.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            UpdateLayout();
            if (on) { Immersive.Lyrics.JumpToCurrent(); UpdateLayout(); }
        }
        if (_full.IsOn == on) { Immersive.Visibility = on ? Visibility.Visible : Visibility.Collapsed; return; }
        if (!IsVisible || WindowState == WindowState.Minimized || Tune.App.Platform.WindowMorph.Busy
            || Tune.App.Platform.WindowMorph.Snapshot(this) is not { } picture)
        {
            Switch();
            return;
        }
        var from = Tune.App.Platform.WindowMorph.ScreenRect(this);
        Tune.App.Platform.WindowMorph.Run(Tune.App.Platform.WindowMorph.MonitorRect(this), from, picture, on ? 8 : 0,
            swap: () =>
            {
                Tune.App.Platform.WindowMorph.Cloak(this, true);
                Switch();
                var rect = Tune.App.Platform.WindowMorph.ScreenRect(this);
                // full screen is big and only seen mid-motion (the real window takes over at the end): half size is plenty
                var shot = Tune.App.Platform.WindowMorph.Snapshot(this, on ? 0.5 : 1);
                // the very first full-screen frame of a session is slow (~100 ms, a few frames in): hold still through it
                var settle = on && !_fullShownOnce ? 10 : 0;
                if (on) _fullShownOnce = true;
                return new(rect, shot, on ? 0 : 8, Reveal: () => Tune.App.Platform.WindowMorph.Cloak(this, false), SettleFrames: settle);
            },
            done: () => { if (on) Activate(); });
    }

    private const string PlacementKey = "window.main";

    private void RestorePlacement()
    {
        var lib = Vm.Services.Library;
        if (WindowPlacement.Parse(lib.GetSetting(PlacementKey)) is not { } saved) return;
        var r = WindowPlacement.Clamp(saved, WindowPlacement.CurrentWorkAreas(this));
        WindowStartupLocation = WindowStartupLocation.Manual;
        (Left, Top, Width, Height) = (r.X, r.Y, r.Width, r.Height);
        if (lib.GetSetting(PlacementKey + ".max") == "1") WindowState = WindowState.Maximized;
    }

    public void SavePlacement()
    {
        var lib = Vm.Services.Library;
        lib.SetSetting(PlacementKey, WindowPlacement.Format(RestoreBounds.IsEmpty ? new Rect(Left, Top, Width, Height) : RestoreBounds));
        lib.SetSetting(PlacementKey + ".max", WindowState == WindowState.Maximized ? "1" : "0");
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        Vm.NowPlaying.IsFullScreen = false; // save the normal window size, not the full-screen one
        SavePlacement();
        if (!App.IsQuitting && Vm.Services.Library.GetSetting("window.closeToTray") == "0")
        {
            App.Quit();
            return;
        }
        if (!App.IsQuitting)
        {
            // close = hide to tray; the music keeps playing
            e.Cancel = true;
            Hide();
            App.OnMainClosedToTray();
        }
        base.OnClosing(e);
    }

    private ShellViewModel Vm => (ShellViewModel)DataContext;

    /// <summary>Keyboard shortcuts (Spotify-like). Space is left alone while typing in a text box.</summary>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var alt = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        var typing = Keyboard.FocusedElement is System.Windows.Controls.TextBox;
        var p = Vm.Player;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        switch (key)
        {
            case Key.K or Key.F when ctrl:
                Vm.GoToCommand.Execute("search");
                Dispatcher.BeginInvoke(FocusSearchBox, System.Windows.Threading.DispatcherPriority.Loaded);
                break;
            case Key.F5 when Vm.Page is HomeViewModel home:
                home.RefreshCommand.Execute(null);
                break;
            case Key.Space when !typing:
                p.PlayPauseCommand.Execute(null);
                break;
            case Key.Right when ctrl:
                p.NextCommand.Execute(null);
                break;
            case Key.Left when ctrl:
                p.PreviousCommand.Execute(null);
                break;
            case Key.Up when ctrl:
                p.Volume = Math.Min(1, p.Volume + 0.05);
                break;
            case Key.Down when ctrl:
                p.Volume = Math.Max(0, p.Volume - 0.05);
                break;
            case Key.L when ctrl:
                p.ToggleLikeCommand.Execute(null);
                break;
            case Key.Left when alt:
                Vm.GoBackCommand.Execute(null);
                break;
            case Key.Right when alt:
                Vm.GoForwardCommand.Execute(null);
                break;
            case Key.F when !ctrl && !alt && !typing:
                Vm.NowPlaying.ToggleCommand.Execute(null);
                break;
            case Key.F11:
                Vm.NowPlaying.ToggleFullScreenCommand.Execute(null);
                break;
            case Key.Escape when !typing && Vm.NowPlaying.IsFullScreen:
                Vm.NowPlaying.IsFullScreen = false;
                break;
            case Key.Escape when !typing && Vm.NowPlaying.IsOpen:
                Vm.NowPlaying.IsOpen = false;
                break;
            case Key.Escape when typing:
                Keyboard.ClearFocus();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private System.Windows.Media.Animation.AnimationClock? _spin;

    /// <summary>The now-playing disc turns slowly while music plays and stops where it is on pause.</summary>
    private void UpdateSpin(bool playing)
    {
        if (_spin is null)
        {
            var anim = new System.Windows.Media.Animation.DoubleAnimation(0, 360, TimeSpan.FromSeconds(14))
            {
                RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
            };
            _spin = anim.CreateClock();
            DiscSpin.ApplyAnimationClock(System.Windows.Media.RotateTransform.AngleProperty, _spin);
        }
        if (playing) _spin.Controller?.Resume();
        else _spin.Controller?.Pause();
    }

    /// <summary>New page fades in while sliding up a little.</summary>
    private void AnimatePageIn()
    {
        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
        PageHost.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
        PageSlide.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
            new System.Windows.Media.Animation.DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
    }

    /// <summary>Raised by the mini-player button; the app wires it to the floating mini-player.</summary>
    public event Action? MiniPlayerRequested;

    private void OnWindowStateChanged()
    {
        // a WindowChrome window overhangs the screen by the resize border when maximized
        Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
        MaxButton.Content = WindowState == WindowState.Maximized ? "" : "";
        App.SyncUpdates();
        RefreshHover();
    }

    /// <summary>
    /// WPF keeps a button "hovered" when the window vanishes or moves under a still mouse (minimize, maximize, restore
    /// from the taskbar, the mini-player), so the caption buttons stayed lit. Re-checking what's under the mouse once
    /// the window has settled clears that.
    /// </summary>
    private void RefreshHover() =>
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, Mouse.Synchronize);

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        RefreshHover();
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        RefreshHover();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        RefreshHover();
    }

    /// <summary>Set by the mini-player so position updates keep flowing while the main window is minimised.</summary>
    public bool MiniVisible { get; set; }

    private void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Max_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Mini_Click(object sender, RoutedEventArgs e) => MiniPlayerRequested?.Invoke();

    private void OfflinePill_Click(object sender, MouseButtonEventArgs e) => Vm.GoToCommand.Execute("downloads");

    /// <summary>Wheel over the volume control: 5 % per notch.</summary>
    private void Volume_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        Vm.Player.Volume = Math.Clamp(Math.Round(Vm.Player.Volume + e.Delta / 120.0 * 0.05, 2), 0, 1);
    }

    /// <summary>Right-click a playlist in the sidebar: the same options as on its page.</summary>
    private void SidebarPlaylist_RightClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Tune.Core.Library.PlaylistInfo p || Views.Views.Local(p.Id) is not { } target) return;
        e.Handled = true;
        Views.Views.ShowCollectionMenu((UIElement)sender, target, atMouse: true);
    }


    private void Sleep_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ViewModels.ShellViewModel { Player: var player }) return;
        var menu = new System.Windows.Controls.ContextMenu
        {
            PlacementTarget = SleepButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Top,
        };
        if (player.SleepActive)
            menu.Items.Add(new System.Windows.Controls.MenuItem { Header = $"Pauses {player.SleepText}", IsEnabled = false, Opacity = 0.6 });
        void Add(string header, string arg) =>
            menu.Items.Add(new System.Windows.Controls.MenuItem { Header = header, Command = player.SetSleepCommand, CommandParameter = arg });
        foreach (var m in new[] { 15, 30, 45, 60, 90 }) Add($"{m} minutes", m.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add("End of this song", "end");
        if (player.SleepActive) Add("Turn off", "off");
        menu.IsOpen = true;
    }

    /// <summary>Puts the cursor in the Search page's box (Ctrl+K), also when that page is already open.</summary>
    private void FocusSearchBox()
    {
        if (Find<System.Windows.Controls.TextBox>(PageHost, "box") is { } box)
        {
            box.Focus();
            box.SelectAll();
        }
    }

    private static T? Find<T>(System.Windows.DependencyObject root, string name) where T : System.Windows.FrameworkElement
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T t && t.Name == name) return t;
            if (Find<T>(child, name) is { } hit) return hit;
        }
        return null;
    }

    private void Disc_Click(object sender, MouseButtonEventArgs e) => Vm.NowPlaying.ToggleCommand.Execute(null);

    private void Seek_Started(object sender, RoutedEventArgs e) => Vm.Player.BeginSeek();

    private void Seek_Completed(object sender, RoutedEventArgs e) => Vm.Player.CommitSeek(SeekSlider.Value);

    // while dragging, the time label follows the pointer
    private void Seek_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Vm.Player.IsSeeking) Vm.Player.PreviewSeek(e.NewValue);
    }

    private async void NewPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (NameDialog.AskNewPlaylist(this, Vm.SuggestedPlaylistName) is not { } answer) return;
        long id;
        if (answer.IsLink)
        {
            Vm.ShowToast("Importing\u2026");
            var (message, imported) = await Vm.ImportPlaylistAsync(answer.Text);
            if (imported is not { } newId) { Vm.ShowToast(message); return; }
            id = newId;
        }
        else
        {
            id = Vm.Services.Library.CreatePlaylist(answer.Text);
            Vm.ReloadPlaylists();
        }
        Vm.GoToCommand.Execute($"playlist:{id}");
    }

    // Windows 11 rounded window corners for our borderless chrome
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    private void UseRoundedCorners()
    {
        const int DwmwaWindowCornerPreference = 33, DwmwcpRound = 2;
        var pref = DwmwcpRound;
        _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, DwmwaWindowCornerPreference, ref pref, sizeof(int));
    }
}
