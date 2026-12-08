using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tune.App.Shell;
using Tune.Core.Util;

namespace Tune.App.ViewModels;

/// <summary>
/// YouTube Music sign-in (separate from the Tune account): your YouTube Home, mixes and radio, and plays go to
/// your YouTube history. Songs still stream without the account.
/// </summary>
public sealed partial class ShellViewModel
{
    [ObservableProperty] private bool _isConnectingYouTube;

    public bool YouTubeSignedIn => Services.YouTube.IsSignedIn;
    public bool YouTubeSignedOut => !YouTubeSignedIn;
    public string YouTubeTitle => Services.YouTube.Session is { } s ? s.Name ?? "YouTube Music" : "YouTube Music";
    public string YouTubeStatus => Services.YouTube.Session is { } s
        ? (s.Handle is { Length: > 0 } h ? h + " · " : "") + "Home and radio are yours"
        : "Sign in for your own Home, mixes and radio.";
    public string? YouTubePhoto => Services.YouTube.Session?.PhotoUrl is { Length: > 0 } u ? u : null;

    [RelayCommand]
    private async Task ConnectYouTubeAsync()
    {
        if (IsConnectingYouTube) return;
        IsConnectingYouTube = true;
        try
        {
            var session = YtLoginWindow.SignIn(System.Windows.Application.Current.MainWindow, Services.DataDir);
            if (session is null) return;
            await Services.YouTube.SignInAsync(session);
            ShowToast($"Signed in to YouTube Music{(Services.YouTube.Session?.Name is { } n ? " as " + n : "")}");
        }
        catch (Exception e)
        {
            Log.Warn("YouTube Music sign-in failed", e);
            ShowToast("Couldn't sign in: " + e.Message);
        }
        finally
        {
            IsConnectingYouTube = false;
        }
    }

    [RelayCommand]
    private void DisconnectYouTube()
    {
        if (!Confirm("Sign out of YouTube Music?", "Home goes back to Tune's picks. Your library stays.", "Sign out")) return;
        Services.YouTube.SignOut();
        YtLoginWindow.ForgetBrowser(Services.DataDir);
        ShowToast("Signed out of YouTube Music");
    }

    /// <summary>Signed in or out (or YouTube ended the sign-in): refresh the card and rebuild Home.</summary>
    public void OnYouTubeChanged()
    {
        OnPropertyChanged(nameof(YouTubeSignedIn));
        OnPropertyChanged(nameof(YouTubeSignedOut));
        OnPropertyChanged(nameof(YouTubeTitle));
        OnPropertyChanged(nameof(YouTubeStatus));
        OnPropertyChanged(nameof(YouTubePhoto));
        HomeChanged();
    }
}
