using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Mutual.Core;

// what you're both watching. Pos is where the video was at At (on the shared clock), so where it is
// right now is worked out from the clock instead of being sent every second. same idea as syncscreen
public sealed record WatchState(string Url, bool Paused, double Pos, long At)
{
    public static readonly WatchState Empty = new("", true, 0, 0);
    public double PositionAt(long sharedNow) => Paused ? Pos : Pos + Math.Max(0, sharedNow - At) / 1000.0;
}

// one watch together session over a hub link. one line of json per message.
// the tls server side owns the clock, the other side pings it and keeps the least late answer
// (syncscreen 1.6.2 lesson: averaging in late samples guessed the clock low for ages)
public sealed class WatchLink : IDisposable
{
    public const int MaxLine = 8192, MaxUrl = 4096;
    public static readonly Version Since = new(1, 5, 0);

    readonly System.IO.Stream link;
    readonly bool ownsClock;
    readonly StreamReader reader;
    readonly SemaphoreSlim writing = new(1, 1);
    readonly CancellationTokenSource stop = new();
    readonly object gate = new();
    readonly List<(long at, long offset, long rtt)> samples = new();
    long offset;
    WatchState state = WatchState.Empty;

    // fromPeer is false for changes made on this pc
    public event Action<WatchState, bool>? Changed;
    public event Action<string>? Ended;
    public bool PeerLeft { get; private set; }
    public bool ClockReady => ownsClock || samples.Count > 0;
    public long Rtt { get { lock (gate) return samples.Count == 0 ? -1 : samples.Min(s => s.rtt); } }

    public WatchLink(System.IO.Stream link, bool ownsClock)
    {
        this.link = link; this.ownsClock = ownsClock;
        reader = new StreamReader(link, new UTF8Encoding(false), false, 1024, leaveOpen: true);
    }

    public static long LocalNow => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;
    public long SharedNow { get { lock (gate) return LocalNow + offset; } }
    public WatchState State { get { lock (gate) return state; } }

    // reads in the background and pings if this side needs the clock. hand it the state you had
    // (after a reconnect) so the newest one wins on both ends
    public void Start(WatchState mine)
    {
        _ = ReadLoop();
        if (!ownsClock) _ = PingLoop();
        _ = Hello(mine);
    }

    async Task Hello(WatchState mine)
    {
        // wait for the clock before saying where we are, an At on the wrong clock looks newer or older than it is
        for (int i = 0; i < 40 && !ClockReady && !stop.IsCancellationRequested; i++) await Task.Delay(50);
        if (mine.Url.Length == 0) return;
        lock (gate) state = mine;
        await Send(StateJson("hello", mine));
    }

    // something changed on this pc: you loaded a page, paused, played or dragged the bar
    public void Set(string url, bool paused, double pos)
    {
        if (url.Length > MaxUrl) return;
        var s = new WatchState(url, paused, Math.Max(0, pos), SharedNow);
        lock (gate) state = s;
        Changed?.Invoke(s, false);
        _ = Send(StateJson("state", s));
    }

    public void Leave()
    {
        try { Send("{\"k\":\"bye\"}").Wait(1000); } catch { }
        Dispose();
    }

    static string StateJson(string kind, WatchState s) => JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["k"] = kind, ["url"] = s.Url, ["paused"] = s.Paused, ["pos"] = Math.Round(s.Pos, 3), ["at"] = s.At,
    });

    async Task Send(string line)
    {
        try
        {
            await writing.WaitAsync(stop.Token);
            try
            {
                var bytes = Encoding.UTF8.GetBytes(line + "\n");
                await link.WriteAsync(bytes, stop.Token);
                await link.FlushAsync(stop.Token);
            }
            finally { writing.Release(); }
        }
        catch (Exception e) when (e is not OperationCanceledException) { End("link dropped"); }
        catch (OperationCanceledException) { }
    }

    async Task PingLoop()
    {
        // a few quick ones so the clock is good right away, then every 2 s (doubles as the keepalive)
        for (int n = 0; !stop.IsCancellationRequested; n++)
        {
            await Send("{\"k\":\"ping\",\"a\":" + LocalNow + "}");
            try { await Task.Delay(n < 5 ? 150 : 2000, stop.Token); } catch { return; }
        }
    }

    async Task ReadLoop()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var line = await ReadLine();
                if (line == null) { End(PeerLeft ? "left" : "link dropped"); return; }
                Handle(line);
            }
        }
        catch (Exception) { End(PeerLeft ? "left" : "link dropped"); }
    }

    // ReadLineAsync would take a line of any length, this stops at MaxLine
    async Task<string?> ReadLine()
    {
        var sb = new StringBuilder();
        var one = new char[1];
        while (true)
        {
            int n = await reader.ReadAsync(one, stop.Token);
            if (n == 0) return null;
            if (one[0] == '\n') return sb.ToString();
            if (sb.Length >= MaxLine) throw new InvalidDataException("watch line too long");
            sb.Append(one[0]);
        }
    }

    void Handle(string line)
    {
        JsonElement m;
        try { m = JsonDocument.Parse(line).RootElement; } catch (JsonException) { return; }
        if (m.ValueKind != JsonValueKind.Object || !m.TryGetProperty("k", out var k) || k.ValueKind != JsonValueKind.String) return;
        switch (k.GetString())
        {
            case "ping" when ownsClock && m.TryGetProperty("a", out var a) && a.TryGetInt64(out var sentAt):
                _ = Send("{\"k\":\"pong\",\"a\":" + sentAt + ",\"b\":" + LocalNow + "}");
                break;
            case "pong" when !ownsClock:
                OnPong(m);
                break;
            case "state":
            case "hello":
                OnState(m, k.GetString() == "hello");
                break;
            case "bye":
                PeerLeft = true;
                break;
        }
    }

    void OnPong(JsonElement m)
    {
        if (!m.TryGetProperty("a", out var a) || !a.TryGetInt64(out var sent) || !m.TryGetProperty("b", out var b) || !b.TryGetInt64(out var theirs)) return;
        long now = LocalNow, rtt = now - sent;
        if (rtt < 0 || rtt > 10000) return;
        lock (gate)
        {
            samples.Add((now, theirs + rtt / 2 - now, rtt));
            samples.RemoveAll(s => now - s.at > 30000);
            // the answer that came back fastest was held up least, so its the most honest
            var best = samples.MinBy(s => s.rtt);
            offset = best.offset;
        }
    }

    void OnState(JsonElement m, bool hello)
    {
        if (!m.TryGetProperty("url", out var u) || u.ValueKind != JsonValueKind.String) return;
        var url = u.GetString() ?? "";
        if (url.Length > MaxUrl || (url.Length > 0 && !IsWebUrl(url))) return;
        bool paused = m.TryGetProperty("paused", out var p) && p.ValueKind == JsonValueKind.True;
        double pos = m.TryGetProperty("pos", out var q) && q.TryGetDouble(out var d) && double.IsFinite(d) ? Math.Clamp(d, 0, 1e7) : 0;
        long at = m.TryGetProperty("at", out var t) && t.TryGetInt64(out var l) ? l : 0;
        var s = new WatchState(url, paused, pos, at);
        lock (gate)
        {
            // on a reconnect both say where they were, the newer one wins. a normal change always wins
            if (hello && state.Url.Length > 0 && state.At >= at) return;
            state = s;
        }
        Changed?.Invoke(s, true);
    }

    public static bool IsWebUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    int ended;
    void End(string why)
    {
        if (Interlocked.Exchange(ref ended, 1) == 1) return;
        stop.Cancel();
        Ended?.Invoke(why);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref ended, 1) == 0) stop.Cancel();
        try { link.Dispose(); } catch { }
    }
}
