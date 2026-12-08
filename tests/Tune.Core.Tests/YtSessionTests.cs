using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Tune.Core.Feed;
using Tune.Core.YtMusic;

namespace Tune.Core.Tests;

public class YtSessionTests
{
    private static readonly YtSession Signed = new("HSID=a; SAPISID=sap123; SID=s", "visitor1", "chan||acct", "1");

    [Fact]
    public void Sapisidhash_matches_the_websites_formula()
    {
        var at = DateTimeOffset.FromUnixTimeSeconds(1700000000);
        var expected = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes("1700000000 sap123 https://music.youtube.com")));
        Assert.Equal($"SAPISIDHASH 1700000000_{expected}", Signed.AuthorizationHeader(at));
    }

    [Fact]
    public void Secure_papisid_is_used_when_sapisid_is_missing()
    {
        Assert.Equal("x3", new YtSession("__Secure-3PAPISID=x3", "v").Sapisid);
        Assert.False(new YtSession("SID=s", "v").IsValid);
    }

    [Fact]
    public void Brand_channel_comes_from_datasync_id()
    {
        Assert.Equal("chan", Signed.OnBehalfOf);
        Assert.Null((Signed with { DataSyncId = "acct||" }).OnBehalfOf);
    }

    [Fact]
    public void Json_round_trips()
    {
        Assert.Equal(Signed, YtSession.FromJson(Signed.ToJson()));
        Assert.Null(YtSession.FromJson("not json"));
    }

    [Fact]
    public async Task Signed_in_requests_carry_cookie_auth_and_page()
    {
        var h = new CapturingHandler();
        var c = new InnerTubeClient(new HttpClient(h)) { Session = Signed };
        await c.PostAsync("browse", new JsonObject { ["browseId"] = "FEmusic_home" });
        var (req, body) = h.Requests.Single();
        Assert.Equal("HSID=a; SAPISID=sap123; SID=s", req.Headers.GetValues("Cookie").Single());
        Assert.StartsWith("SAPISIDHASH ", req.Headers.GetValues("Authorization").Single());
        Assert.Equal("1", req.Headers.GetValues("X-Goog-AuthUser").Single());
        Assert.Equal("visitor1", req.Headers.GetValues("X-Goog-Visitor-Id").Single());
        Assert.Equal("chan", JsonNode.Parse(body)!.Str("context", "user", "onBehalfOfUser"));
    }

    [Fact]
    public async Task Anonymous_requests_carry_no_cookie()
    {
        var h = new CapturingHandler();
        await new InnerTubeClient(new HttpClient(h)).PostAsync("browse", new JsonObject());
        Assert.False(h.Requests.Single().Request.Headers.Contains("Cookie"));
    }

    [Fact]
    public void Profile_is_read_from_account_menu()
    {
        var menu = JsonNode.Parse("""
            {"actions":[{"openPopupAction":{"popup":{"multiPageMenuRenderer":{"header":{"activeAccountHeaderRenderer":{
              "accountName":{"runs":[{"text":"Ditik"}]},"channelHandle":{"runs":[{"text":"@ditik"}]},
              "accountPhoto":{"thumbnails":[{"url":"https://p/s48","width":48},{"url":"https://p/s88","width":88}]}}}}}}}]}
            """)!;
        var s = YtAccount.WithProfile(Signed, menu);
        Assert.Equal(("Ditik", "@ditik", "https://p/s88"), (s.Name, s.Handle, s.PhotoUrl));
    }

    [Fact]
    public void Signed_in_home_is_speed_dial_then_youtube_then_the_vibe()
    {
        var order = HomeLayout.Effective(HomeLayout.Default, ytSignedIn: true).Select(s => s.Section).ToList();
        Assert.Equal([HomeSection.SpeedDial, HomeSection.Discovery, HomeSection.Vibe], order);
        Assert.Same(HomeLayout.Default, HomeLayout.Effective(HomeLayout.Default, ytSignedIn: false));
    }

    [Fact]
    public void Hidden_youtube_rows_stay_hidden_when_signed_in()
    {
        var layout = HomeLayout.Parse("speeddial,vibe,-discovery");
        var yt = HomeLayout.Effective(layout, true).Single(s => s.Section == HomeSection.Discovery);
        Assert.False(yt.Visible);
    }
}
