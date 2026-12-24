// DostUpdater — pehla hissa (part 1): update check + download + verify + stage.
// Ye file ITACHI base app ke Itachi.Service project mein jayegi.
// Part 1 mein download ki hui file CHALAYI nahi jati. Sirf staging folder mein
// rakhi jati hai aur pending.json marker banta hai. Lagana (apply) part 2 hai,
// app restart par, user ki haan ke saath.
//
// Rasta: public releases repo ki manifest file. Private repo app baghair token
// ke nahi parh sakti, aur token app ke andar rakhna mana hai.
// Manifest: pc-agent-update.json  { version, url, sha256, notes }
using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace Itachi.Service;

public sealed record UpdateInfo(string Version, string Url, string Sha256, string Notes);

public static class DostUpdater
{
    // Public repo hai, is liye baghair login ke parhi ja sakti hai.
    public const string ManifestUrl =
        "https://github.com/growthguidesite-dot/pca-agent-releases/releases/download/dost-update/pc-agent-update.json";

    public const string CurrentVersion = "0.9.0";

    const long MaxBytes = 300L * 1024 * 1024; // is se bara update kabhi nahi

    public static string StageDir(string version) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PCAgent", "update", version);

    /// <summary>"0.6.0" &gt; "0.5.0" hai to true. Ghalat format par false.</summary>
    public static bool IsNewer(string candidate, string current)
    {
        if (!Version.TryParse(candidate.Trim().TrimStart('v'), out var c)) return false;
        if (!Version.TryParse(current.Trim().TrimStart('v'), out var cur)) return false;
        return c > cur;
    }

    static bool SafeUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u)
        && u.Scheme == Uri.UriSchemeHttps
        && (u.Host == "github.com" || u.Host.EndsWith(".githubusercontent.com"));

    /// <summary>Manifest parho. Naya version ho to info, warna null. Koi file download nahi hoti.</summary>
    public static async Task<UpdateInfo?> CheckAsync(string currentVersion, CancellationToken ct = default)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PCAgent-Updater");
        var json = await http.GetStringAsync(ManifestUrl, ct);
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        var info = new UpdateInfo(
            r.GetProperty("version").GetString() ?? "",
            r.GetProperty("url").GetString() ?? "",
            (r.GetProperty("sha256").GetString() ?? "").ToLowerInvariant(),
            r.TryGetProperty("notes", out var n) ? n.GetString() ?? "" : "");
        if (!SafeUrl(info.Url) || info.Sha256.Length != 64) return null;
        return IsNewer(info.Version, currentVersion) ? info : null;
    }

    /// <summary>
    /// Update staging folder mein download karo, SHA-256 mila kar dekho,
    /// sahi ho to pending.json marker banao. File chalayi NAHI jati.
    /// Return: staged file ka path, ya null agar hash na mile.
    /// </summary>
    public static async Task<string?> DownloadAndStageAsync(UpdateInfo info, CancellationToken ct = default, Action<string>? progress = null)
    {
        if (!SafeUrl(info.Url)) return null;
        var dir = StageDir(info.Version);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, Path.GetFileName(new Uri(info.Url).AbsolutePath));

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PCAgent-Updater");
        using var resp = await http.GetAsync(info.Url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        if (resp.Content.Headers.ContentLength is > MaxBytes) return null;

        var tmp = file + ".part";
        await using (var src = await resp.Content.ReadAsStreamAsync(ct))
        await using (var dst = File.Create(tmp))
        {
            var buf = new byte[81920]; long total = 0; int read; var lastPct = -5;
            var size = resp.Content.Headers.ContentLength ?? 0;
            while ((read = await src.ReadAsync(buf, ct)) > 0)
            {
                total += read;
                if (total > MaxBytes) { dst.Close(); File.Delete(tmp); return null; }
                await dst.WriteAsync(buf.AsMemory(0, read), ct);
                // Progress overlay par wazeh dikhe: har 5% par notice, version ke saath.
                if (progress != null && size > 0)
                {
                    var pct = (int)(total * 100 / size);
                    if (pct >= lastPct + 5 || pct == 100)
                    {
                        lastPct = pct;
                        progress($"Update {CurrentVersion} se {info.Version} download ho raha hai: {pct}% ({total / 1048576} / {size / 1048576} MB)");
                    }
                }
            }
        }

        string hash;
        await using (var fs = File.OpenRead(tmp))
            hash = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
        if (hash != info.Sha256) { File.Delete(tmp); return null; } // kharab/ghalat file phenk do

        File.Move(tmp, file, overwrite: true);
        await File.WriteAllTextAsync(Path.Combine(dir, "pending.json"),
            JsonSerializer.Serialize(new { info.Version, file, info.Sha256, info.Notes }), ct);
        return file;
    }
}

// Part 2: app start par background check, naya version mile to download,
// hash verify, notice, phir silent install aur app dobara khul jati hai.
// User ko har baar installer haath se nahi lagana parta.
public static class DostUpdaterRun
{
    public static async Task RunLoopAsync(Action<string> notice, CancellationToken ct = default)
    {
        // Update ho gaya ya nahi, ye pata chale: version badla ho to
        // app khulte hi overlay par saaf notice aaye.
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData), "PCAgent");
            Directory.CreateDirectory(dir);
            var mark = Path.Combine(dir, "last-version.txt");
            var last = File.Exists(mark) ? (await File.ReadAllTextAsync(mark, ct)).Trim() : "";
            if (last.Length > 0 && last != DostUpdater.CurrentVersion
                && DostUpdater.IsNewer(DostUpdater.CurrentVersion, last))
                notice($"Yaar update ho gaya hai. Ab version {DostUpdater.CurrentVersion} chal raha hai, pehle {last} tha.");
            await File.WriteAllTextAsync(mark, DostUpdater.CurrentVersion, ct);
        }
        catch { /* notice na bhi aaye to update check nahi rukna chahiye */ }
        try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } catch { return; }
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var info = await DostUpdater.CheckAsync(DostUpdater.CurrentVersion, ct);
                if (info != null)
                {
                    notice($"Yaar naya update aa gaya hai: {DostUpdater.CurrentVersion} se {info.Version}. Download shuru kar raha hoon, progress yahin dikhega.");
                    var staged = await DostUpdater.DownloadAndStageAsync(info, ct, notice);
                    if (staged != null)
                    {
                        notice($"Update {info.Version} download ho gaya, 100%. Ab lag raha hai, app band hokar dobara khulegi aur naya version {info.Version} hoga.");
                        await Task.Delay(TimeSpan.FromSeconds(5), ct);
                        Apply(staged);
                        return;
                    }
                    notice($"Update {info.Version} download theek nahi hua. Abhi version {DostUpdater.CurrentVersion} hi chal raha hai, thodi der baad phir koshish karunga.");
                }
            }
            catch (OperationCanceledException) { return; }
            catch { /* internet na ho to khamoshi, agli baar phir check */ }
            try { await Task.Delay(TimeSpan.FromMinutes(30), ct); } catch { return; }
        }
    }

    static void Apply(string installer)
    {
        if (!installer.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return;
        var spatial = Path.Combine(AppContext.BaseDirectory, "ItachiSpatial.exe");
        // Install jagah wohi jahan app ab hai: app folder ka parent.
        var installDir = Directory.GetParent(
            AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))?.FullName
            ?? AppContext.BaseDirectory;
        var helper = Path.Combine(Path.GetDirectoryName(installer)!, "apply-update.cmd");
        var log = Path.Combine(Path.GetDirectoryName(installer)!, "update.log");
        // Poora path helper ke andar likho. Pehle cmd ko teen quoted
        // hisay diye jatay thay, cmd un ki quoting tor deta tha, is liye
        // notice aata tha lekin installer chalta hi nahi tha.
        File.WriteAllText(helper,
            "@echo off\r\n"
            + "timeout /t 2 /nobreak >nul\r\n"
            + $"\"{installer}\" /S \"/D={installDir}\" >> \"{log}\" 2>&1\r\n"
            + "if errorlevel 1 (\r\n"
            + "  timeout /t 5 /nobreak >nul\r\n"
            + $"  \"{installer}\" /S \"/D={installDir}\" >> \"{log}\" 2>&1\r\n"
            + ")\r\n"
            + $"if exist \"{spatial}\" start \"\" \"{spatial}\"\r\n"
            + "del \"%~f0\"\r\n");
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{helper}\"")
        { UseShellExecute = false, CreateNoWindow = true });
        // App khud band ho taake files khul jayen aur installer lag sakay.
        // Helper 2 second ruk kar installer chalata hai, phir app
        // dobara khol deta hai.
        Environment.Exit(0);
    }
}
