using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Mutual.Core;

namespace Mutual;

// watch together. a little browser that stays on top of your game, and whatever video is on the page
// plays, pauses and skips for both of you. any site: the video gets found inside whatever frame its in.
// popups, downloads and ads get blocked, same as syncscreen's browser. Ctrl+Alt+W hides it
sealed class WatchWindow : DarkForm
{
    const int HotkeyId = 0x4D57, Grip = 6;
    readonly string friend;
    readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.Black };
    readonly Panel bar = new() { Dock = DockStyle.Top, Height = 40, Padding = new Padding(8, 5, 6, 5) };
    // the strip along the bottom: whats going on, and play/pause/skip that always work, whatever the site's player does
    readonly Panel strip = new() { Dock = DockStyle.Bottom, Height = 36, Padding = new Padding(8, 3, 6, 3) };
    readonly Label time = new() { Dock = DockStyle.Right, Width = 104, TextAlign = ContentAlignment.MiddleRight, ForeColor = Theme.Dim, Font = Theme.Small, UseMnemonic = false };
    readonly Label grip = new() { Dock = DockStyle.Left, Width = 26, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Theme.Faint, Cursor = Cursors.SizeAll, Text = "\uE76F" };
    readonly FlatButton back, playPause, forward;
    double duration;
    readonly Label status = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Theme.Dim, Font = Theme.Small, UseMnemonic = false, AutoEllipsis = true, Cursor = Cursors.SizeAll, Padding = new Padding(18, 0, 6, 0) };
    readonly Field address = new() { Dock = DockStyle.Fill };
    readonly FlatButton go, share, fit, hide, close;
    bool fitVideo;
    readonly System.Windows.Forms.Timer tick = new() { Interval = 250 };
    WatchState? kept;
    CoreWebView2? core;
    CoreWebView2Environment? env;
    WatchLink? link;
    string shared = "", pending = "";
    bool offPage, fullscreen;
    string? hotkey, linkNote = "waiting for them to accept";
    string videoState = "";
    DateTime lastReport = DateTime.MinValue, noteUntil = DateTime.MinValue;
    string note = "";
    DateTime dbgQuietUntil;

    public event Action? Leaving;
    // for --report
    public string VideoState => videoState;
    public string Status => status.Text;
    public double Cur { get; private set; }
    public double Drift { get; private set; }
    public int Popups { get; private set; }
    public string Page => core?.Source ?? "";
    public bool Ready => core != null;

    public WatchWindow(string friend, string? startUrl = null)
    {
        this.friend = friend;
        if (startUrl != null && WatchLink.IsWebUrl(startUrl)) pending = startUrl;
        Text = "Watch together with " + friend;
        FormBorderStyle = FormBorderStyle.None;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Theme.Panel;
        Padding = new Padding(Grip / 2);
        MinimumSize = new Size(360, 240);
        var area = Screen.PrimaryScreen!.WorkingArea;
        Bounds = new Rectangle(area.Right - 680 - 24, area.Top + 24, 680, 420);

        go = new FlatButton { Text = "Load for both", Kind = ButtonKind.Primary, Dock = DockStyle.Right, Width = 112, Height = 30 };
        share = new FlatButton { Text = "Share this page", Dock = DockStyle.Right, Width = 120, Height = 30, Visible = false };
        fit = new FlatButton { Kind = ButtonKind.Ghost, Glyph = "\uE740", Dock = DockStyle.Right, Width = 32, Height = 30, TabStop = false };
        hide = new FlatButton { Kind = ButtonKind.Ghost, Glyph = "\uE921", Dock = DockStyle.Right, Width = 32, Height = 30, TabStop = false };
        close = new FlatButton { Kind = ButtonKind.Ghost, Glyph = Theme.Glyph.Close, Dock = DockStyle.Right, Width = 32, Height = 30, TabStop = false };
        go.Click += (_, _) => LoadForBoth(address.Box.Text);
        share.Click += (_, _) => { if (core != null) LoadForBoth(core.Source, navigate: false); };
        hide.Click += (_, _) => Hide();
        fit.Click += (_, _) => { fitVideo = !fitVideo; fit.Kind = fitVideo ? ButtonKind.Primary : ButtonKind.Ghost; Tick(); };
        close.Click += (_, _) => Close();
        back = new FlatButton { Text = "−10", Kind = ButtonKind.Ghost, Dock = DockStyle.Right, Width = 44, Height = 30, TabStop = false };
        playPause = new FlatButton { Kind = ButtonKind.Ghost, Glyph = "\uE769", Dock = DockStyle.Right, Width = 36, Height = 30, TabStop = false };
        forward = new FlatButton { Text = "+10", Kind = ButtonKind.Ghost, Dock = DockStyle.Right, Width = 44, Height = 30, TabStop = false };
        back.Click += (_, _) => Control(null, -10);
        forward.Click += (_, _) => Control(null, 10);
        playPause.Click += (_, _) => Control(link?.State.Paused != true, 0);
        grip.Font = Theme.Icons(10);
        address.Box.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; LoadForBoth(address.Box.Text); } };
        address.Box.PlaceholderText = "Paste a link (YouTube or any site with a video)";
        var tip = new ToolTip();
        tip.SetToolTip(hide, "Hide (Ctrl+Alt+W brings it back)");
        tip.SetToolTip(close, "Leave");
        tip.SetToolTip(fit, "Video only (hides the rest of the page)");
        tip.SetToolTip(playPause, "Play/pause for both of you");
        tip.SetToolTip(back, "Back 10 seconds for both of you");
        tip.SetToolTip(forward, "Forward 10 seconds for both of you");

        bar.Controls.Add(address);
        bar.Controls.Add(Gap());
        bar.Controls.Add(go);
        bar.Controls.Add(Gap());
        bar.Controls.Add(share);
        bar.Controls.Add(Gap());
        bar.Controls.Add(fit);
        bar.Controls.Add(hide);
        bar.Controls.Add(close);
        bar.Controls.Add(grip);
        address.BringToFront();
        strip.Controls.Add(status);
        strip.Controls.Add(back);
        strip.Controls.Add(playPause);
        strip.Controls.Add(forward);
        strip.Controls.Add(time);
        status.BringToFront();
        // drag it around by the bar, the grip or the strip
        foreach (var c in new Control[] { bar, grip, strip, status, time })
            c.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) { ReleaseCapture(); SendMessage(Handle, 0xA1, 2, 0); } };
        status.Paint += (_, e) =>
        {
            var c = link == null ? Theme.Faint : videoState == "synced" || videoState == "paused" ? Theme.Online : Theme.Warn;
            float k = Theme.K(status);
            Theme.FillRound(e.Graphics, c, new RectangleF(4 * k, status.Height / 2f - 4.5f * k, 9 * k, 9 * k), 4.5f * k);
        };

        Controls.Add(web);
        Controls.Add(bar);
        Controls.Add(strip);
        tick.Tick += (_, _) => Tick();
        AdBlock.Preload();
        Render();
    }

    static Panel Gap() => new() { Dock = DockStyle.Right, Width = 6 };

    protected override bool ShowWithoutActivation => false;

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        try
        {
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mutual", AppSettings.Profile == null ? "watch" : "watch-" + AppSettings.Profile);
            var args = "--autoplay-policy=no-user-gesture-required";
            // test profiles only: lets a script look inside the page while rehearsing
            if (AppSettings.Profile != null && int.TryParse(Environment.GetEnvironmentVariable("MUTUAL_WATCH_CDP"), out var cdp)) args += " --remote-debugging-port=" + cdp;
            env = await CoreWebView2Environment.CreateAsync(null, data, new CoreWebView2EnvironmentOptions(args) { AreBrowserExtensionsEnabled = true });
            await web.EnsureCoreWebView2Async(env);
            await UBlock.Load(web.CoreWebView2.Profile);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Prompt.Show(this, "Watch together needs Microsoft's WebView2 runtime, which comes with Edge. Install it from microsoft.com/edge/webview2 and try again.", "Mutual");
            Close();
            return;
        }
        catch (Exception ex)
        {
            Diag.Write("watch: browser didnt start: " + ex);
            Prompt.Show(this, "The watch window's browser didn't start: " + ex.Message, "Mutual");
            Close();
            return;
        }
        core = web.CoreWebView2;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDevToolsEnabled = Environment.GetEnvironmentVariable("MUTUAL_DEVTOOLS") == "1";
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;

        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += (_, a) =>
        {
            if (AdBlock.IsBlocked(a.Request.Uri)) a.Response = env!.CreateWebResourceResponse(null, 403, "Blocked", "");
        };
        // no popups, no new tabs, no downloads, no "open this app?", no notification prompts
        core.NewWindowRequested += (_, a) => { a.Handled = true; Popups++; };
        core.DownloadStarting += (_, a) => a.Cancel = true;
        core.LaunchingExternalUriScheme += (_, a) => a.Cancel = true;
        core.PermissionRequested += (_, a) => a.State = CoreWebView2PermissionState.Deny;
        core.NavigationStarting += (_, a) =>
        {
            if (AdBlock.IsBlocked(a.Uri) || !WatchLink.IsWebUrl(a.Uri)) a.Cancel = true;
        };
        core.FrameNavigationStarting += (_, a) => { if (AdBlock.IsBlocked(a.Uri)) a.Cancel = true; };
        // you clicked to some other video on the site. yours stops following theirs till you share it or go back
        core.SourceChanged += (_, _) => { if (!address.Box.Focused) address.Box.Text = core.Source; offPage = shared.Length > 0 && !SamePage(core.Source, shared); Render(); };
        core.ContainsFullScreenElementChanged += (_, _) => { fullscreen = core.ContainsFullScreenElement; bar.Visible = strip.Visible = !fullscreen; Padding = new Padding(fullscreen ? 0 : Grip / 2); };
        core.WebMessageReceived += (_, a) => OnPage(a.WebMessageAsJson);
        using (var s = typeof(WatchWindow).Assembly.GetManifestResourceStream("watch.js")!)
        using (var r = new StreamReader(s))
            await core.AddScriptToExecuteOnDocumentCreatedAsync(await r.ReadToEndAsync());

        var start = link?.State.Url is { Length: > 0 } u ? u : pending;
        if (start.Length > 0) Navigate(start, isShared: true);
        else address.Box.Focus();
        tick.Start();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        foreach (var (mods, vk, name) in new[] { (0x1u | 0x2u, 0x57u, "Ctrl+Alt+W"), (0x1u | 0x2u | 0x4u, 0x57u, "Ctrl+Alt+Shift+W") })
            if (RegisterHotKey(Handle, HotkeyId, mods | 0x4000, vk)) { hotkey = name; break; }
        if (hotkey != null) new ToolTip().SetToolTip(hide, "Hide (" + hotkey + " brings it back)");
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        tick.Stop();
        UnregisterHotKey(Handle, HotkeyId);
        Leaving?.Invoke();
        web.Dispose();
        base.OnFormClosed(e);
    }

    // the link to them came up (or came back)
    public void Attach(WatchLink l)
    {
        link = l;
        linkNote = null;
        l.Changed += (s, fromPeer) => { if (fromPeer) Ui(() => FromPeer(s)); };
        l.Start(Mine());
        Render();
    }

    public void Detach(string why)
    {
        if (link != null && link.State.Url.Length > 0) kept = link.State;
        link = null;
        linkNote = why;
        Render();
    }

    // what this side has, handed over when the link comes up so the newest one wins
    WatchState Mine()
    {
        if (kept != null && kept.Url == shared) return kept;
        if (shared.Length > 0) return new WatchState(shared, true, 0, 0);
        return pending.Length > 0 ? new WatchState(pending, true, 0, 0) : WatchState.Empty;
    }

    public WatchState? Current => link?.State;

    void LoadForBoth(string text, bool navigate = true)
    {
        var url = text.Trim();
        if (url.Length == 0) return;
        if (!url.Contains("://")) url = "https://" + url;
        if (!WatchLink.IsWebUrl(url)) { Note("That's not a web link"); return; }
        offPage = false;
        if (link != null) { shared = url; link.Set(url, true, 0); }
        else pending = url;
        if (navigate) Navigate(url, isShared: true);
        Note(link != null ? "Loaded for both of you. Press play on the video" : "Loaded. " + friend + " gets it once they join");
        web.Focus();
    }

    // the strip's buttons. paused null = keep it as is
    void Control(bool? paused, double skip)
    {
        if (link == null || offPage || shared.Length == 0) return;
        var now = link.State;
        double pos = Math.Max(0, now.PositionAt(link.SharedNow) + skip);
        if (duration > 1) pos = Math.Min(pos, duration - 0.5);
        bool p = paused ?? now.Paused;
        link.Set(shared, p, pos);
        Note(skip != 0 ? "You skipped to " + Clock(pos) : "You " + (p ? "paused" : "played") + " at " + Clock(pos));
    }

    void Navigate(string url, bool isShared)
    {
        if (core == null) { pending = url; return; }
        if (isShared) { shared = url; offPage = false; }
        try { core.Navigate(url); } catch (ArgumentException) { }
        address.Box.Text = url;
        Render();
    }

    void FromPeer(WatchState s)
    {
        if (s.Url.Length == 0) return;
        if (s.Url != shared || offPage)
        {
            Navigate(s.Url, isShared: true);
            Note(friend + " loaded a page");
        }
        else Note(friend + (s.Paused ? " paused" : " played") + " at " + Clock(s.Pos));
        if (!Visible) Show();
    }

    // sites tack stuff onto links when they load (tracking bits, youtube's &pp=), so this compares the
    // part that says which video it is: host and path, and for youtube just the v=
    static bool SamePage(string a, string b)
    {
        if (!Uri.TryCreate(a, UriKind.Absolute, out var x) || !Uri.TryCreate(b, UriKind.Absolute, out var y)) return a == b;
        static string Host(Uri u) => u.Host.StartsWith("www.") || u.Host.StartsWith("m.") ? u.Host[(u.Host.IndexOf('.') + 1)..] : u.Host;
        if (Host(x) != Host(y)) return false;
        if (Host(x) is "youtube.com" or "youtu.be") return YouTubeId(x) == YouTubeId(y);
        return x.AbsolutePath.TrimEnd('/') == y.AbsolutePath.TrimEnd('/');
    }

    static string? YouTubeId(Uri u)
    {
        if (u.Host.EndsWith("youtu.be")) return u.AbsolutePath.Trim('/');
        foreach (var part in u.Query.TrimStart('?').Split('&'))
            if (part.StartsWith("v=")) return Uri.UnescapeDataString(part[2..]);
        return u.AbsolutePath.StartsWith("/shorts/") || u.AbsolutePath.StartsWith("/live/") ? u.AbsolutePath.Split('/')[2] : null;
    }

    static string Clock(double sec)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, sec));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
    }

    void Tick()
    {
        if (core == null) return;
        bool on = link != null && !offPage && link.State.Url.Length > 0 && link.ClockReady;
        double t = on ? link!.State.PositionAt(link.SharedNow) : 0;
        bool paused = !on || link!.State.Paused;
        var call = FormattableString.Invariant($"window.__mwTick&&window.__mwTick({(on ? "true" : "false")},{t:0.000},{(paused ? "true" : "false")},{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()},{(fitVideo ? "true" : "false")})");
        _ = core.ExecuteScriptAsync(call);
        time.Text = on ? Clock(t) + (duration > 1 ? " / " + Clock(duration) : "") : "";
        if (DateTime.UtcNow - lastReport > TimeSpan.FromSeconds(3) && videoState != "") { videoState = ""; Render(); }
        else if (DateTime.UtcNow > noteUntil && note.Length > 0) { note = ""; Render(); }
    }

    // a report or a click from the page. any script on the page can post here, so only numbers get used
    void OnPage(string json)
    {
        try
        {
            using var d = JsonDocument.Parse(json);
            var m = d.RootElement;
            if (m.ValueKind != JsonValueKind.Object || !m.TryGetProperty("k", out var k)) return;
            var kind = k.GetString();
            if (kind == "rep")
            {
                lastReport = DateTime.UtcNow;
                if (m.TryGetProperty("cur", out var cu) && cu.TryGetDouble(out var cv)) Cur = cv;
                Drift = m.TryGetProperty("drift", out var dr) && dr.TryGetDouble(out var dv) ? dv : 0;
                if (m.TryGetProperty("dur", out var du) && du.TryGetDouble(out var dd) && double.IsFinite(dd) && dd > 1) duration = dd;
                var st = m.TryGetProperty("state", out var s) ? s.GetString() ?? "" : "";
                if (st != videoState) { videoState = st; Render(); }
            }
            else if (kind == "dbg" && m.TryGetProperty("msg", out var dm) && dm.ValueKind == JsonValueKind.String && DateTime.UtcNow > dbgQuietUntil)
            {
                // so "it wont pause" turns into a line in mutual.log saying why. a page could spam these, so a few a second at most
                var msg = dm.GetString() ?? "";
                Diag.Write("watch: " + (msg.Length > 120 ? msg[..120] : msg));
                dbgQuietUntil = DateTime.UtcNow.AddMilliseconds(300);
            }
            else if (kind == "user" && link != null && !offPage && shared.Length > 0)
            {
                if (!m.TryGetProperty("cur", out var c) || !c.TryGetDouble(out var cur) || !double.IsFinite(cur)) return;
                bool paused = m.TryGetProperty("paused", out var p) && p.ValueKind == JsonValueKind.True;
                var now = link.State;
                // a pause that lands right where we already are isnt news
                if (now.Paused == paused && Math.Abs(now.PositionAt(link.SharedNow) - cur) < 0.5) return;
                link.Set(shared, paused, cur);
                Note("You " + (paused ? "paused" : "played") + " at " + Clock(cur));
                Diag.Write("watch: page " + (m.TryGetProperty("what", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() : "?") + " at " + Clock(cur) + ", sent to " + friend);
            }
        }
        catch (JsonException) { }
    }

    void Note(string text)
    {
        note = text;
        noteUntil = DateTime.UtcNow.AddSeconds(4);
        Render();
    }

    void Render()
    {
        if (IsDisposed) return;
        string s = note.Length > 0 ? note
            : linkNote != null ? linkNote
            : offPage ? "Off on your own page"
            : shared.Length == 0 ? "With " + friend + ". Load something"
            : videoState switch
            {
                "synced" or "paused" => "In sync with " + friend,
                "seek" or "buffering" or "loading" => "Catching up…",
                "live" => "Live, can't sync a livestream",
                "error" => "The video won't play",
                "solo" => "Waiting for " + friend,
                "ended" => "Ended",
                _ => "Looking for the video…",
            };
        status.Text = s;
        status.Invalidate();
        share.Visible = link != null && offPage;
        bool live = link != null && !offPage && shared.Length > 0;
        back.Enabled = playPause.Enabled = forward.Enabled = live;
        playPause.Glyph = link?.State.Paused == false ? "\uE769" : "\uE768";
        playPause.Invalidate();
        go.Text = link == null ? "Load" : "Load for both";
    }

    void Ui(Action a) { try { if (!IsDisposed) BeginInvoke(a); } catch { } }

    // resize from the edges, theres no border to grab
    protected override void WndProc(ref Message m)
    {
        const int WM_NCHITTEST = 0x84, WM_HOTKEY = 0x312;
        if (m.Msg == WM_HOTKEY && m.WParam == HotkeyId)
        {
            if (Visible) Hide(); else { Show(); Activate(); }
            return;
        }
        base.WndProc(ref m);
        if (m.Msg == WM_NCHITTEST && !fullscreen)
        {
            var p = PointToClient(new Point(unchecked((short)(long)m.LParam), unchecked((short)((long)m.LParam >> 16))));
            int g = this.S(Grip);
            bool l = p.X < g, r = p.X >= ClientSize.Width - g, t = p.Y < g, b = p.Y >= ClientSize.Height - g;
            m.Result = (t && l) ? 13 : (t && r) ? 14 : (b && l) ? 16 : (b && r) ? 17 : l ? 10 : r ? 11 : t ? 12 : b ? 15 : m.Result;
        }
    }

    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern nint SendMessage(nint h, int msg, int w, int l);
    [DllImport("user32.dll")] static extern bool RegisterHotKey(nint h, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(nint h, int id);
}
