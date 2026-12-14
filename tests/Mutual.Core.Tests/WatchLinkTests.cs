using System.Net;
using System.Net.Sockets;
using System.Text;
using Mutual.Core;

namespace Mutual.Core.Tests;

public class WatchLinkTests
{
    // two ends of a real loopback socket
    static async Task<(NetworkStream a, NetworkStream b, IDisposable cleanup)> Pipe()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var c = new TcpClient();
        var accept = l.AcceptTcpClientAsync();
        await c.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)l.LocalEndpoint).Port);
        var s = await accept;
        l.Stop();
        return (s.GetStream(), c.GetStream(), new Both(s, c));
    }

    sealed class Both(TcpClient x, TcpClient y) : IDisposable { public void Dispose() { x.Dispose(); y.Dispose(); } }

    static async Task Until(Func<bool> ok, int ms = 3000)
    {
        for (int i = 0; i < ms / 20 && !ok(); i++) await Task.Delay(20);
        Assert.True(ok());
    }

    [Fact]
    public async Task ClockAgreesAndChangesGoBothWays()
    {
        var (sa, sb, c) = await Pipe();
        using var _ = c;
        using var host = new WatchLink(sa, ownsClock: true);
        using var guest = new WatchLink(sb, ownsClock: false);
        WatchState? atHost = null, atGuest = null;
        host.Changed += (s, peer) => { if (peer) atHost = s; };
        guest.Changed += (s, peer) => { if (peer) atGuest = s; };
        host.Start(WatchState.Empty);
        guest.Start(WatchState.Empty);
        await Until(() => guest.ClockReady);
        // it keeps the fastest of the first few quick pings, the very first one can be slow on a busy ci box
        await Task.Delay(1200);
        // same pc, same clock, so the guess should land within a few ms
        Assert.InRange(guest.SharedNow - host.SharedNow, -25, 25);

        host.Set("https://example.com/movie", false, 12.5);
        await Until(() => atGuest != null);
        Assert.Equal("https://example.com/movie", atGuest!.Url);
        Assert.False(atGuest.Paused);
        Assert.InRange(atGuest.PositionAt(guest.SharedNow), 12.5, 13.5);

        guest.Set("https://example.com/movie", true, 30);
        await Until(() => atHost != null);
        Assert.True(atHost!.Paused);
        Assert.Equal(30, atHost.PositionAt(host.SharedNow + 5000));
    }

    [Fact]
    public async Task NewerStateWinsOnReconnect()
    {
        var (sa, sb, c) = await Pipe();
        using var _ = c;
        using var host = new WatchLink(sa, ownsClock: true);
        using var guest = new WatchLink(sb, ownsClock: false);
        long now = WatchLink.LocalNow;
        host.Start(new WatchState("https://example.com/old", true, 5, now - 60000));
        guest.Start(new WatchState("https://example.com/new", false, 100, now));
        await Until(() => host.State.Url == "https://example.com/new" && guest.State.Url == "https://example.com/new");
    }

    [Fact]
    public async Task LeavingSaysSo()
    {
        var (sa, sb, c) = await Pipe();
        using var _ = c;
        var host = new WatchLink(sa, ownsClock: true);
        using var guest = new WatchLink(sb, ownsClock: false);
        string? why = null;
        guest.Ended += w => why = w;
        host.Start(WatchState.Empty);
        guest.Start(WatchState.Empty);
        await Task.Delay(100);
        host.Leave();
        await Until(() => why != null);
        Assert.True(guest.PeerLeft);
        Assert.Equal("left", why);
    }

    [Fact]
    public async Task JunkAndNonWebLinksGetIgnored()
    {
        var (sa, sb, c) = await Pipe();
        using var _ = c;
        using var guest = new WatchLink(sb, ownsClock: false);
        int changes = 0;
        guest.Changed += (_, _) => changes++;
        guest.Start(WatchState.Empty);
        async Task Raw(string line) { var b = Encoding.UTF8.GetBytes(line + "\n"); await sa.WriteAsync(b); }
        await Raw("not json");
        await Raw("[1,2]");
        await Raw("{\"k\":\"state\",\"url\":\"file:///C:/Windows/System32/calc.exe\",\"paused\":false,\"pos\":1,\"at\":1}");
        await Raw("{\"k\":\"state\",\"url\":\"javascript:alert(1)\",\"paused\":false,\"pos\":1,\"at\":1}");
        await Raw("{\"k\":\"state\",\"url\":\"https://ok.example/\",\"paused\":true,\"pos\":1e300,\"at\":1}");
        await Until(() => changes == 1);
        Assert.Equal("https://ok.example/", guest.State.Url);
        Assert.Equal(1e7, guest.State.Pos);
        // a line past the limit ends the link instead of eating memory
        string? why = null;
        guest.Ended += w => why = w;
        await Raw(new string('x', WatchLink.MaxLine + 10));
        await Until(() => why != null);
    }
}
