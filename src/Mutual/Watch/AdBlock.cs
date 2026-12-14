namespace Mutual;

// syncscreen's ad blocker. StevenBlack's hosts list plus youtube's ad paths, checked against
// every request the watch window makes, frames included
static class AdBlock
{
    static readonly string[] YouTubeAdPaths = { "/pagead/", "/api/stats/ads", "/ptracking", "/get_midroll_", "/youtubei/v1/player/ad_break" };
    static HashSet<string>? domains;
    static readonly object gate = new();
    public static int Blocked;

    public static void Preload() => _ = Task.Run(Domains);

    public static bool IsBlocked(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return false;
        var host = uri.Host.ToLowerInvariant();
        bool hit = false;
        if (host.EndsWith("youtube.com") || host.EndsWith("youtube-nocookie.com"))
            foreach (var p in YouTubeAdPaths) if (uri.AbsolutePath.StartsWith(p)) { hit = true; break; }
        if (!hit)
        {
            var set = Domains();
            // ads.example.com is blocked if example.com is on the list too
            for (var h = host; h.IndexOf('.') > 0; h = h[(h.IndexOf('.') + 1)..])
                if (set.Contains(h)) { hit = true; break; }
        }
        if (hit) Interlocked.Increment(ref Blocked);
        return hit;
    }

    static HashSet<string> Domains()
    {
        if (domains != null) return domains;
        lock (gate)
        {
            if (domains != null) return domains;
            var set = new HashSet<string>(100_000);
            try
            {
                using var s = typeof(AdBlock).Assembly.GetManifestResourceStream("blocklist.hosts");
                if (s != null)
                {
                    using var r = new StreamReader(s);
                    string? line;
                    while ((line = r.ReadLine()) != null)
                    {
                        if (!line.StartsWith("0.0.0.0 ")) continue;
                        int end = line.IndexOf('#');
                        var host = (end < 0 ? line[8..] : line[8..end]).Trim();
                        if (host.Length > 0 && host != "0.0.0.0") set.Add(host.ToLowerInvariant());
                    }
                }
            }
            catch (Exception e) { Diag.Write("ad blocklist didnt load: " + e.Message); }
            return domains = set;
        }
    }
}
