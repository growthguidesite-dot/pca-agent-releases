// DostUpdater — chhota update system (bari companies wala tareeqa).
// Manifest mein har file ka SHA-256 hota hai. App apni files se mila kar
// sirf badli hui files download karti hai, poora 94 MB installer nahi.
// Lagane se pehle purani files ka backup banta hai; copy fail ho ya nayi
// app na khulay to purana version khud wapas aa jata hai (rollback).
// Manifest mein files na hon to purana rasta: poora installer.
using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace Itachi.Service;

public sealed record DeltaFile(string Path, string Sha256, long Size, string Asset);

public sealed record UpdateInfo(string Version, string Url, string Sha256, string Notes,
    List<DeltaFile>? Files = null, string? DeltaZip = null,
    string? DeltaZipSha256 = null, long DeltaZipSize = 0);

public static class DostUpdater
{
    public const string ManifestUrl =
        "https://github.com/growthguidesite-dot/pca-agent-releases/releases/download/dost-update/pc-agent-update.json";

    const string AssetBase =
        "https://github.com/growthguidesite-dot/pca-agent-releases/releases/download/dost-update/";

    public const string CurrentVersion = "0.9.0";

    const long MaxBytes = 300L * 1024 * 1024;

    public static string StageDir(string version) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PCAgent", "update", version);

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

    // Install jagah: app folder (BaseDirectory) ka parent.
    public static string InstallDir =>
        Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))?.FullName
        ?? AppContext.BaseDirectory;

    // Manifest wala rasta install jagah ke andar hi hona chahiye.
    static string? SafeLocalPath(string rel)
    {
        if (string.IsNullOrWhiteSpace(rel) || Path.IsPathRooted(rel)) return null;
        var full = Path.GetFullPath(Path.Combine(InstallDir,
            rel.Replace('/', Path.DirectorySeparatorChar)));
        var root = Path.GetFullPath(InstallDir).TrimEnd(Path.DirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    static async Task<string> HashOfAsync(string file, CancellationToken ct)
    {
        await using var fs = File.OpenRead(file);
        return Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
    }

    public static async Task<UpdateInfo?> CheckAsync(string currentVersion, CancellationToken ct = default)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PCAgent-Updater");
        http.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
        var json = await http.GetStringAsync(ManifestUrl + "?t=" + DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ct);
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        // Naya tareeqa: deltaFiles + ek deltaZip (333 alag upload se
        // GitHub secondary rate limit aata tha). Purana "files" bhi chalta
        // hai taake darmiyan wala version na rukay. Purani app deltaFiles
        // ko nahi samajhti, woh saaf poora installer le legi.
        var deltaZip = r.TryGetProperty("deltaZip", out var dz)
            ? dz.GetString() : null;
        var deltaZipSha = r.TryGetProperty("deltaZipSha256", out var dzs)
            ? (dzs.GetString() ?? "").ToLowerInvariant() : null;
        var deltaZipSize = r.TryGetProperty("deltaZipSize", out var dzsz)
            ? dzsz.GetInt64() : 0;
        // deltaZip naam bhi ho sakta hai aur poora github link bhi.
        if (deltaZip != null && deltaZip.StartsWith("https://"))
        {
            if (!SafeUrl(deltaZip)) return null;
            deltaZip = Path.GetFileName(new Uri(deltaZip).AbsolutePath);
        }
        if (deltaZip != null && (deltaZip.Length == 0
            || deltaZip.Contains('/') || deltaZip.Contains('\\')
            || deltaZipSha == null || deltaZipSha.Length != 64
            || deltaZipSize < 0 || deltaZipSize > MaxBytes))
            return null; // kharab manifest, update mat karo
        List<DeltaFile>? files = null;
        var filesProp = deltaZip != null ? "deltaFiles" : "files";
        if (r.TryGetProperty(filesProp, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            files = new List<DeltaFile>();
            foreach (var f in arr.EnumerateArray())
            {
                var p = f.GetProperty("path").GetString() ?? "";
                var h = (f.GetProperty("sha256").GetString() ?? "").ToLowerInvariant();
                var size = f.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
                var asset = f.TryGetProperty("asset", out var a) ? a.GetString() ?? "" : "";
                if (asset.Length == 0) asset = deltaZip != null ? p : "f-" + h;
                // Zip mein asset entry ka rasta hai (path jaisa); puranay
                // tareeqay mein asset alag file ka naam hai, slash nahi.
                var assetOk = deltaZip != null
                    ? asset == p && SafeLocalPath(asset) != null
                    : asset.Length > 0 && !asset.Contains('/') && !asset.Contains('\\');
                if (SafeLocalPath(p) == null || h.Length != 64 || size < 0 || size > MaxBytes
                    || !assetOk)
                    return null; // kharab manifest, update mat karo
                files.Add(new DeltaFile(p, h, size, asset));
            }
            if (files.Count == 0) files = null;
        }
        if (deltaZip != null && files == null) return null;
        var info = new UpdateInfo(
            r.GetProperty("version").GetString() ?? "",
            r.GetProperty("url").GetString() ?? "",
            (r.GetProperty("sha256").GetString() ?? "").ToLowerInvariant(),
            r.TryGetProperty("notes", out var n) ? n.GetString() ?? "" : "",
            files, deltaZip, deltaZipSha, deltaZipSize);
        if (!SafeUrl(info.Url) || info.Sha256.Length != 64) return null;
        return IsNewer(info.Version, currentVersion) ? info : null;
    }

    /// <summary>
    /// Chhota update: sirf badli hui files download karo, hash milao,
    /// backup bana kar lagao. Kamyab ho to app band hokar nayi khulti hai
    /// (ye function wapas nahi aata). Fail ho to false, purana version
    /// waisa hi chalta rehta hai.
    /// </summary>
    public static async Task<bool> TryDeltaAsync(UpdateInfo info, Action<string> notice,
        CancellationToken ct = default)
    {
        if (info.Files == null || info.Files.Count == 0) return false;
        var changed = new List<DeltaFile>();
        foreach (var f in info.Files)
        {
            var local = SafeLocalPath(f.Path)!;
            if (!File.Exists(local) || await HashOfAsync(local, ct) != f.Sha256)
                changed.Add(f);
        }
        long total = changed.Sum(f => f.Size);
        if (changed.Count == 0)
        {
            notice($"Update {info.Version} ki saari files pehle se hain, kuch download nahi karna para.");
            return false;
        }
        var sizeText = total < 1048576
            ? $"{Math.Max(1, total / 1024)} KB"
            : $"{total / 1048576.0:0.0} MB";
        notice($"Chhota update {CurrentVersion} se {info.Version}: sirf {changed.Count} badli files, kul {sizeText}. Poora installer nahi aayega.");

        var stage = Path.Combine(StageDir(info.Version), "files");
        if (Directory.Exists(stage)) Directory.Delete(stage, true);
        Directory.CreateDirectory(stage);
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PCAgent-Updater");
        if (info.DeltaZip != null)
        {
            // Ek hi zip download; andar se sirf badli files nikalo.
            var zipUrl = AssetBase + Uri.EscapeDataString(info.DeltaZip);
            if (!SafeUrl(zipUrl)) return false;
            var zipPath = Path.Combine(StageDir(info.Version), "delta.zip");
            notice($"Chhota update {info.Version} download ho raha hai, {sizeText}..."); using var resp = await http.GetAsync(zipUrl,
                HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return false;
            if (resp.Content.Headers.ContentLength is > MaxBytes) return false;
            await using (var src = await resp.Content.ReadAsStreamAsync(ct))
            await using (var outFile = File.Create(zipPath))
                await src.CopyToAsync(outFile, ct);
            if (await HashOfAsync(zipPath, ct) != info.DeltaZipSha256)
                return false; // kharab zip, ruk jao
            using var zip = ZipFile.OpenRead(zipPath);
            foreach (var f in changed)
            {
                // Sirf wohi entry jo manifest ke path se bilkul mile;
                // zip ke andar ke ajnabi raste kabhi bahir nahi nikaltay.
                var entry = zip.Entries.FirstOrDefault(e =>
                    e.FullName.Replace('\\', '/') == f.Path);
                if (entry == null || entry.Length != f.Size) return false;
                var dst = Path.Combine(stage,
                    f.Path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                await using (var src = entry.Open())
                await using (var outFile = File.Create(dst))
                    await src.CopyToAsync(outFile, ct);
                if (await HashOfAsync(dst, ct) != f.Sha256) return false;
            }
            notice($"Chhota update download ho gaya: {changed.Count} badli files ek zip se.");
        }
        else
        {
            long done = 0; var lastPct = -5;
            foreach (var f in changed)
            {
                var url = AssetBase + Uri.EscapeDataString(f.Asset);
                if (!SafeUrl(url)) return false;
                var dst = Path.Combine(stage, f.Path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode) return false;
                await using (var src = await resp.Content.ReadAsStreamAsync(ct))
                await using (var outFile = File.Create(dst))
                    await src.CopyToAsync(outFile, ct);
                if (await HashOfAsync(dst, ct) != f.Sha256) return false; // kharab file, ruk jao
                done += f.Size;
                if (total > 0)
                {
                    var pct = (int)(done * 100 / total);
                    if (pct >= lastPct + 10 || pct == 100)
                    {
                        lastPct = pct;
                        notice($"Chhota update download ho raha hai: {pct}% ({sizeText} mein se)");
                    }
                }
            }
        }

        // Apply helper: backup, copy, hash check, app kholo; kuch bhi
        // fail ho to backup se purana version wapas (rollback).
        var backup = Path.Combine(StageDir(info.Version), "backup");
        var log = Path.Combine(StageDir(info.Version), "delta.log");
        var spatial = Path.Combine(AppContext.BaseDirectory, "ItachiSpatial.exe");
        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine("Start-Sleep -Seconds 2");
        sb.AppendLine($"$log = '{Ps(log)}'; $stage = '{Ps(stage)}'; $backup = '{Ps(backup)}'; $install = '{Ps(InstallDir)}'");
        sb.AppendLine("$files = @(");
        foreach (var f in changed)
            sb.AppendLine($"  @{{ rel = '{Ps(f.Path.Replace('/', '\\'))}'; hash = '{f.Sha256}' }}");
        sb.AppendLine(")");
        sb.AppendLine(@"
function Restore {
  foreach ($f in $files) {
    $dst = Join-Path $install $f.rel
    $bak = Join-Path $backup $f.rel
    if (Test-Path $bak) {
      New-Item -ItemType Directory -Force (Split-Path $dst) | Out-Null
      Copy-Item $bak $dst -Force
    } elseif (Test-Path $dst) { Remove-Item $dst -Force }
  }
}
Get-Process ItachiSpatial, Itachi.Service, Itachi.Control, Itachi.Cli -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 1
try {
  foreach ($f in $files) {
    $dst = Join-Path $install $f.rel
    if (Test-Path $dst) {
      $bak = Join-Path $backup $f.rel
      New-Item -ItemType Directory -Force (Split-Path $bak) | Out-Null
      Copy-Item $dst $bak -Force
    }
  }
  foreach ($f in $files) {
    $dst = Join-Path $install $f.rel
    New-Item -ItemType Directory -Force (Split-Path $dst) | Out-Null
    Copy-Item (Join-Path $stage $f.rel) $dst -Force
    $h = (Get-FileHash $dst -Algorithm SHA256).Hash.ToLower()
    if ($h -ne $f.hash) { throw ""hash mismatch $($f.rel)"" }
  }
  ""delta lag gaya"" | Out-File -Append $log
} catch {
  ""delta fail, rollback: $_"" | Out-File -Append $log
  Restore
}");
        sb.AppendLine($"$spatial = '{Ps(spatial)}'");
        sb.AppendLine(@"
if (Test-Path $spatial) {
  $p = Start-Process $spatial -PassThru
  Start-Sleep -Seconds 8
  if ($p.HasExited) {
    ""nayi app na khuli, rollback"" | Out-File -Append $log
    Restore
    Start-Process $spatial
  }
}");
        var helper = Path.Combine(StageDir(info.Version), "apply-delta.ps1");
        await File.WriteAllTextAsync(helper, sb.ToString(), ct);
        notice($"Chhota update {info.Version} download ho gaya ({sizeText}). Ab lag raha hai, app band hokar dobara khulegi. Fail hua to purana version {CurrentVersion} khud wapas aa jayega.");
        await Task.Delay(TimeSpan.FromSeconds(3), ct);
        Process.Start(new ProcessStartInfo("powershell.exe",
            $"-ExecutionPolicy Bypass -WindowStyle Hidden -File \"{helper}\"")
        { UseShellExecute = false, CreateNoWindow = true });
        Environment.Exit(0);
        return true;
    }

    static string Ps(string s) => s.Replace("'", "''");

    /// <summary>Poora installer wala purana rasta (fallback).</summary>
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

        var hash = await HashOfAsync(tmp, ct);
        if (hash != info.Sha256) { File.Delete(tmp); return null; }

        File.Move(tmp, file, overwrite: true);
        await File.WriteAllTextAsync(Path.Combine(dir, "pending.json"),
            JsonSerializer.Serialize(new { info.Version, file, info.Sha256, info.Notes }), ct);
        return file;
    }
}

public static class DostUpdaterRun
{
    // Windows Apps list wali version (registry DisplayVersion) sirf
    // installer likhta tha; delta update installer chalata hi nahi, is
    // liye wahan purana version (0.9.14) atka rehta tha jabke app andar
    // naya chal raha tha. Ab app khultay hi wohi ek asal version
    // (CurrentVersion, package.json se stamp) wahan bhi likh deti hai.
    static void SyncDisplayVersion()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ITACHI", true);
            if (k != null && (k.GetValue("DisplayVersion") as string) != DostUpdater.CurrentVersion)
                k.SetValue("DisplayVersion", DostUpdater.CurrentVersion);
        }
        catch { }
    }

    public static async Task RunLoopAsync(Action<string> notice, CancellationToken ct = default)
    {
        SyncDisplayVersion();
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
        catch { }
        try { await Task.Delay(TimeSpan.FromSeconds(2), ct); } catch { return; }
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var info = await DostUpdater.CheckAsync(DostUpdater.CurrentVersion, ct);
                if (info != null)
                {
                    // Pehle chhota update; woh na ho sakay to poora installer.
                    var deltaOk = false;
                    try { deltaOk = await DostUpdater.TryDeltaAsync(info, notice, ct); }
                    catch (OperationCanceledException) { return; }
                    catch { deltaOk = false; }
                    if (!deltaOk)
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
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) { notice("Yaar update check nahi ho paya: " + e.Message + " Thodi der baad phir check karunga."); }
            try { await Task.Delay(TimeSpan.FromMinutes(5), ct); } catch { return; }
        }
    }

    static void Apply(string installer)
    {
        if (!installer.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return;
        var spatial = Path.Combine(AppContext.BaseDirectory, "ItachiSpatial.exe");
        var installDir = DostUpdater.InstallDir;
        var helper = Path.Combine(Path.GetDirectoryName(installer)!, "apply-update.cmd");
        var log = Path.Combine(Path.GetDirectoryName(installer)!, "update.log");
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
        Environment.Exit(0);
    }
}
