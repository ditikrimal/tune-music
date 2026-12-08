using System.IO;
using System.Security.Cryptography;
using System.Text;
using Tune.Core.Util;
using Tune.Core.YtMusic;

namespace Tune.App.Platform;

/// <summary>The YouTube Music sign-in, encrypted for this Windows user (DPAPI) in the data folder. Never synced.</summary>
public sealed class YtSessionFile(string path) : IYtSessionStore
{
    private static readonly byte[] Entropy = "Tune.YouTubeMusic.v1"u8.ToArray();

    public YtSession? Load()
    {
        try
        {
            if (!File.Exists(path)) return null;
            var json = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser));
            return YtSession.FromJson(json);
        }
        catch (Exception e) when (e is CryptographicException or IOException)
        {
            Log.Warn("Saved YouTube Music sign-in unreadable", e);
            return null;
        }
    }

    public void Save(YtSession? session)
    {
        try
        {
            if (session is null)
            {
                File.Delete(path);
                return;
            }
            var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(session.ToJson()), Entropy, DataProtectionScope.CurrentUser);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception e) when (e is CryptographicException or IOException)
        {
            Log.Warn("Couldn't save the YouTube Music sign-in", e);
        }
    }
}
