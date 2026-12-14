using System.IO.Compression;
using Microsoft.Web.WebView2.Core;

namespace Mutual;

// uBlock Origin Lite in the watch window. the hosts list only knew ad domains, ubol has the real filter
// lists (easylist, ublock's own) and hides ad boxes on the page too. ships inside mutual, gets unpacked
// next to the watch browser's data the first time and again when mutual brings a newer one
static class UBlock
{
    public static string? Problem { get; private set; }
    public static bool On { get; private set; }

    public static async Task Load(CoreWebView2Profile profile)
    {
        try
        {
            using var zipStream = typeof(UBlock).Assembly.GetManifestResourceStream("ubol.zip");
            if (zipStream == null) { Problem = "not bundled"; return; }
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mutual", "ubol");
            var stamp = zipStream.Length.ToString();
            var dir = Path.Combine(root, stamp);
            if (!File.Exists(Path.Combine(dir, "manifest.json")))
            {
                // own temp folder per process, two mutuals starting at once (test profiles) cant trip on each other
                var tmp = dir + "." + Environment.ProcessId + ".part";
                if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
                ZipFile.ExtractToDirectory(zipStream, tmp);
                try { Directory.Move(tmp, dir); }
                catch (IOException) when (File.Exists(Path.Combine(dir, "manifest.json"))) { Directory.Delete(tmp, true); }
            }
            // the profile remembers extensions. same copy as last time = nothing to do, a newer one swaps it out
            var mark = Path.Combine(root, "loaded.txt");
            bool same = File.Exists(mark) && File.ReadAllText(mark) == stamp;
            var have = (await profile.GetBrowserExtensionsAsync()).Where(x => x.Name.Contains("uBO Lite") || x.Name.Contains("uBlock")).ToList();
            if (same && have.Count == 1) On = have[0].IsEnabled;
            else
            {
                foreach (var x in have) try { await x.RemoveAsync(); } catch { }
                var added = await profile.AddBrowserExtensionAsync(dir);
                On = added.IsEnabled;
                File.WriteAllText(mark, stamp);
                Diag.Write("watch: added " + added.Name + " (" + added.Id + ")");
            }
            foreach (var old in Directory.GetDirectories(root))
                if (old != dir && !old.EndsWith(".part")) try { Directory.Delete(old, true); } catch { }
        }
        catch (Exception e)
        {
            // the old blocklist still runs, so the window works without it
            Problem = e.Message;
            Diag.Write("watch: ublock didnt load: " + e);
        }
    }
}
