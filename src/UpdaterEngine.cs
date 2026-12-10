using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace YukonRPLauncher
{
    public sealed class ServerConfigEntry
    {
        public string id { get; set; }
        public string name { get; set; }
        public string ip { get; set; }
        public int port { get; set; }
        public bool open { get; set; }
    }

    public sealed class ServersConfigRoot
    {
        public string launcherRepo { get; set; }
        public string clientRepo { get; set; }
        public string clientBranch { get; set; }
        public string diagnosticEndpoint { get; set; }
        public string diagnosticApiKey { get; set; }
        public List<ServerConfigEntry> servers { get; set; }
    }

    public sealed class LauncherVersionInfo
    {
        public string version { get; set; }
        public string exeUrl { get; set; }
        public string setupUrl { get; set; }
        public string notes { get; set; }
    }

    public sealed class ClientFileEntry
    {
        public string path { get; set; }
        public long size { get; set; }
        public string sha256 { get; set; }
        public string url { get; set; }
        public List<string> urls { get; set; }
    }

    public sealed class ClientPackEntry
    {
        public string id { get; set; }
        public string targetDir { get; set; }
        public long size { get; set; }
        public string sha256 { get; set; }
        public string url { get; set; }
        public List<string> urls { get; set; }
    }

    public sealed class ClientManifest
    {
        public string engine { get; set; }
        public string version { get; set; }
        public string updatedAt { get; set; }
        public List<ClientPackEntry> packs { get; set; }
        public List<ClientFileEntry> files { get; set; }
    }

    public sealed class LocalCacheEntry
    {
        public long size { get; set; }
        public long ticks { get; set; }
        public string sha256 { get; set; }
    }

    public sealed class SyncProgress
    {
        public string Stage;        // "checking", "downloading", "cleaning", "ready", "error"
        public string Message;      // Short Ukrainian status shown in top status pill
        public float Progress01;    // 0..1 progress bar fill
    }

    /// <summary>
    /// Handles both Launcher self-updates from GitHub and incremental delta-sync of the
    /// YukonRP MTA client into &lt;LauncherDir&gt;\Yukon\:
    /// - Downloads only added or modified files (supports multi-part chunks for &gt;1.5 GB .IMG files)
    /// - Verifies SHA-256 integrity with atomic temp-file swap (never leaves corrupted half-files)
    /// - Deletes local files removed from manifest while protecting player settings &amp; resource cache
    /// </summary>
    public sealed class UpdaterEngine
    {
        public const string CurrentLauncherVersion = "1.0.10";
        private const string DefaultLauncherRepo = "oleksiikolovanov-coder/yukon-launcher";
        private const string DefaultClientRepo = "oleksiikolovanov-coder/yukon-client";
        private const string DefaultClientBranch = "main";

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024 };

        // Protected player-local paths inside Yukon\ that delta-delete must NEVER remove
        private static readonly string[] ProtectedPrefixes = new[]
        {
            "yukonrp_data/streamingassets/",
            "screenshots/",
            "player.log",
            ".yukon_sync_cache.json",
            ".yukon_packs_cache.json",
            ".yukon_unity_migrated"
        };

        // Legacy MTA files & directories automatically deleted during MTA -> Unity migration
        private static readonly string[] LegacyMtaDirs = new[]
        {
            "MTA", "mods", "models", "audio", "anim", "data", "enbseries",
            "ImVehFt", "lcmods", "movies", "skins", "text", "server", "lib"
        };

        private static readonly string[] LegacyMtaFiles = new[]
        {
            "gta_sa.exe", "gta_sa.set", "mtasa.dll", "d3d9.dll", "d3dx9_25.dll", "d3dx9_40.dll",
            "eax.dll", "ogg.dll", "vorbis.dll", "vorbisFile.dll", "vorbisHooked.dll",
            "enblocal.ini", "enbseries.ini", "fix.black_roads.asi", "flickr.asi",
            "FramerateVigilante.ini", "lcmods.ini", "lcmods.log", "NormalMapFix.asi",
            "SilentPatchSA.asi", "SilentPatchSA.ini", "stream.ini"
        };

        private readonly string _launcherDir;
        public string ClientDir { get { return Path.Combine(_launcherDir, "Yukon"); } }

        static UpdaterEngine()
        {
            try
            {
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)3072;
                ServicePointManager.DefaultConnectionLimit = 16;
            }
            catch { }
        }

        public UpdaterEngine(string launcherDir)
        {
            _launcherDir = launcherDir;
            string updateFailureMarker = Path.Combine(_launcherDir, ".yukon_launcher_update_failed.txt");
            if (File.Exists(updateFailureMarker))
            {
                try
                {
                    string details = File.ReadAllText(updateFailureMarker, Encoding.UTF8);
                    DiagnosticReporter.ReportAsync("launcher", "launcher_update_swap_failed", "Лаунчер не встановив оновлення", details, null);
                    File.Delete(updateFailureMarker);
                }
                catch { }
            }
        }

        public ServersConfigRoot LoadLocalServersConfig()
        {
            string localPath = Path.Combine(_launcherDir, "servers.json");
            if (File.Exists(localPath))
            {
                try
                {
                    var cfg = Json.Deserialize<ServersConfigRoot>(File.ReadAllText(localPath, Encoding.UTF8));
                    if (cfg != null && cfg.servers != null && cfg.servers.Count > 0)
                        return cfg;
                }
                catch { }
            }
            return new ServersConfigRoot
            {
                launcherRepo = DefaultLauncherRepo,
                clientRepo = DefaultClientRepo,
                clientBranch = DefaultClientBranch,
                servers = new List<ServerConfigEntry>
                {
                    new ServerConfigEntry { id = "test", name = "YukonRP TEST", ip = "79.108.160.222", port = 22003, open = true },
                    new ServerConfigEntry { id = "s1", name = "Server 01", ip = "", port = 22003, open = false },
                    new ServerConfigEntry { id = "s2", name = "Server 02", ip = "", port = 22003, open = false },
                    new ServerConfigEntry { id = "s3", name = "Server 03", ip = "", port = 22003, open = false },
                    new ServerConfigEntry { id = "s4", name = "Server 04", ip = "", port = 22003, open = false },
                    new ServerConfigEntry { id = "s5", name = "Server 05", ip = "", port = 22003, open = false }
                }
            };
        }

        /// <summary>
        /// Downloads a small JSON file from GitHub with ZERO Fastly CDN lag by preferring the
        /// GitHub Contents API (Accept: application/vnd.github.raw), falling back to raw.githubusercontent.com.
        /// </summary>
        private static string DownloadGitHubRawFile(string repo, string branch, string filePath, int timeoutMs)
        {
            string apiUrl = string.Format("https://api.github.com/repos/{0}/contents/{1}?ref={2}", repo, filePath, branch);
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(apiUrl);
                req.UserAgent = "YukonRPLauncher/" + CurrentLauncherVersion;
                req.Accept = "application/vnd.github.raw";
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.AllowAutoRedirect = true;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    return sr.ReadToEnd();
                }
            }
            catch
            {
                string rawUrl = string.Format("https://raw.githubusercontent.com/{0}/{1}/{2}?t={3}", repo, branch, filePath, DateTime.UtcNow.Ticks);
                return DownloadString(rawUrl, timeoutMs);
            }
        }

        /// <summary>
        /// Refreshes servers.json from GitHub so server IP/port/status edits apply immediately without rebuilding the client.
        /// </summary>
        public Task<ServersConfigRoot> RefreshServersConfigAsync(ServersConfigRoot current)
        {
            return Task.Run(() =>
            {
                string repo = (current != null && !string.IsNullOrWhiteSpace(current.launcherRepo))
                    ? current.launcherRepo : DefaultLauncherRepo;
                try
                {
                    string body = DownloadGitHubRawFile(repo, "main", "servers.json", 8000);
                    var remote = Json.Deserialize<ServersConfigRoot>(body);
                    if (remote != null && remote.servers != null && remote.servers.Count > 0)
                    {
                        try { File.WriteAllText(Path.Combine(_launcherDir, "servers.json"), body, Encoding.UTF8); } catch { }
                        return remote;
                    }
                }
                catch { }
                return current;
            });
        }

        /// <summary>
        /// Checks GitHub version.json; if a newer launcher version exists, downloads YukonRPLauncher.exe
        /// and performs a clean self-swap restart. Returns true if an update restart was triggered.
        /// </summary>
        public Task<bool> CheckAndSelfUpdateLauncherAsync(ServersConfigRoot cfg, Action<SyncProgress> onProgress)
        {
            return Task.Run(() =>
            {
                // Motivation: Guard against infinite self-update loops — if this process was just
                // restarted by the self-updater (--no-self-update), never trigger another swap.
                string[] cmdArgs = Environment.GetCommandLineArgs();
                for (int i = 0; i < cmdArgs.Length; i++)
                {
                    if (string.Equals(cmdArgs[i], "--no-self-update", StringComparison.OrdinalIgnoreCase))
                        return false;
                }

                string repo = (cfg != null && !string.IsNullOrWhiteSpace(cfg.launcherRepo))
                    ? cfg.launcherRepo : DefaultLauncherRepo;

                try
                {
                    Report(onProgress, "checking", "Перевірка оновлень|Зачекайте...", 0.08f);
                    string json = DownloadGitHubRawFile(repo, "main", "version.json", 8000);
                    var info = Json.Deserialize<LauncherVersionInfo>(json);
                    if (info == null || string.IsNullOrWhiteSpace(info.version) || string.IsNullOrWhiteSpace(info.exeUrl))
                    {
                        DiagnosticReporter.ReportAsync("launcher", "launcher_manifest_invalid", "Лаунчер не завантажив оновлення",
                            "Repository: " + repo + "\nversion.json is missing version or exeUrl", null);
                        return false;
                    }

                    Version curV, remV;
                    if (!Version.TryParse(CurrentLauncherVersion, out curV) || !Version.TryParse(info.version, out remV))
                    {
                        DiagnosticReporter.ReportAsync("launcher", "launcher_version_invalid", "Лаунчер не завантажив оновлення",
                            "Current version: " + CurrentLauncherVersion + "\nRemote version: " + info.version, null);
                        return false;
                    }

                    if (remV <= curV)
                        return false;

                    Report(onProgress, "downloading", "Оновлення лаунчера|v" + info.version, 0.35f);
                    string curExe = Process.GetCurrentProcess().MainModule.FileName;
                    string newExe = curExe + ".new";
                    DownloadFileWithRetries(info.exeUrl, newExe, null, CancellationToken.None);

                    if (!File.Exists(newExe) || new FileInfo(newExe).Length < 10000)
                    {
                        DiagnosticReporter.ReportAsync("launcher", "launcher_download_invalid", "Лаунчер не завантажив оновлення",
                            "URL: " + info.exeUrl + "\nDownloaded bytes: " + (File.Exists(newExe) ? new FileInfo(newExe).Length.ToString() : "file missing"), null);
                        return false;
                    }

                    // Motivation: If the downloaded binary is byte-identical to the running exe
                    // (e.g. a stale CDN/release pointer), abort cleanly instead of looping forever.
                    string curSha = ComputeSha256(curExe);
                    string newSha = ComputeSha256(newExe);
                    if (string.Equals(curSha, newSha, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(newExe); } catch { }
                        return false;
                    }

                    Report(onProgress, "downloading", "Оновлення лаунчера|Перезапуск...", 1.0f);
                    string batPath = Path.Combine(Path.GetTempPath(), "yukon_launcher_update.cmd");
                    string failureMarker = Path.Combine(_launcherDir, ".yukon_launcher_update_failed.txt");
                    int pid = Process.GetCurrentProcess().Id;
                    string bat =
                        "@echo off\r\n" +
                        "chcp 65001 >NUL\r\n" +
                        "set /a tries=0\r\n" +
                        ":wait\r\n" +
                        "tasklist /FI \"PID eq " + pid + "\" 2>NUL | find /I \"" + pid + "\" >NUL\r\n" +
                        "if not errorlevel 1 (\r\n" +
                        "  set /a tries+=1\r\n" +
                        "  if %tries% GEQ 20 goto swap\r\n" +
                        "  timeout /t 1 /nobreak >NUL\r\n" +
                        "  goto wait\r\n" +
                        ")\r\n" +
                        ":swap\r\n" +
                        "set /a mtry=0\r\n" +
                        ":moveloop\r\n" +
                        "move /Y \"" + newExe + "\" \"" + curExe + "\" >NUL 2>&1\r\n" +
                        "if errorlevel 1 (\r\n" +
                        "  set /a mtry+=1\r\n" +
                        "  if %mtry% LSS 10 (\r\n" +
                        "    timeout /t 1 /nobreak >NUL\r\n" +
                        "    goto moveloop\r\n" +
                        "  )\r\n" +
                        ")\r\n" +
                        "if exist \"" + newExe + "\" (\r\n" +
                        "  >\"" + failureMarker + "\" echo Launcher self-update swap failed after 10 attempts. New=\"" + newExe + "\" Current=\"" + curExe + "\"\r\n" +
                        "  start \"\" \"" + curExe + "\" --no-self-update\r\n" +
                        "  del \"%~f0\"\r\n" +
                        "  exit /b 1\r\n" +
                        ")\r\n" +
                        "start \"\" \"" + curExe + "\" --no-self-update\r\n" +
                        "del \"%~f0\"\r\n";
                    File.WriteAllText(batPath, bat, new UTF8Encoding(false));

                    Process.Start(new ProcessStartInfo("cmd.exe", "/C \"" + batPath + "\"")
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        WindowStyle = ProcessWindowStyle.Hidden
                    });
                    return true;
                }
                catch (Exception ex)
                {
                    DiagnosticReporter.ReportAsync("launcher", "launcher_update_failed", "Лаунчер не завантажив оновлення",
                        "Stage: check/download/swap\nRepository: " + repo + "\nCurrent version: " + CurrentLauncherVersion +
                        "\nError: " + DiagnosticReporter.DescribeException(ex), null);
                    return false;
                }
            });
        }

        /// <summary>
        /// Synchronizes &lt;LauncherDir&gt;\Yukon\ with the GitHub client manifest.json.
        /// Downloads only missing/changed files, removes deleted files, and verifies SHA-256.
        /// </summary>
        public Task<bool> SyncClientAsync(ServersConfigRoot cfg, Action<SyncProgress> onProgress, CancellationToken ct)
        {
            return Task.Run(() =>
            {
                string repo = (cfg != null && !string.IsNullOrWhiteSpace(cfg.clientRepo)) ? cfg.clientRepo : DefaultClientRepo;
                string branch = (cfg != null && !string.IsNullOrWhiteSpace(cfg.clientBranch)) ? cfg.clientBranch : DefaultClientBranch;

                Directory.CreateDirectory(ClientDir);
                Report(onProgress, "checking", "Перевірка оновлень|Зачекайте...", 0.02f);

                ClientManifest manifest;
                try
                {
                    string mJson = DownloadGitHubRawFile(repo, branch, "manifest.json", 20000);
                    manifest = Json.Deserialize<ClientManifest>(mJson);
                }
                catch (Exception ex)
                {
                    DiagnosticReporter.ReportAsync("launcher", "client_manifest_failed", "Лаунчер не завантажив файл клієнта",
                        "Stage: manifest\nRepository: " + repo + "\nBranch: " + branch +
                        "\nError: " + DiagnosticReporter.DescribeException(ex), null);
                    Report(onProgress, "error", "Помилка оновлення|Немає зв'язку", 0f);
                    return false;
                }

                if (manifest == null || manifest.files == null || manifest.files.Count == 0)
                {
                    DiagnosticReporter.ReportAsync("launcher", "client_manifest_invalid", "Лаунчер отримав порожній manifest клієнта",
                        "Repository: " + repo + "\nBranch: " + branch, null);
                    Report(onProgress, "error", "Помилка оновлення|Спробуйте ще раз", 0f);
                    return false;
                }

                // 0. Automatic MTA -> Unity migration: cleanly remove legacy MTA/GTA SA files before installing Unity build
                bool isUnityManifest = string.Equals(manifest.engine, "unity", StringComparison.OrdinalIgnoreCase);
                if (!isUnityManifest)
                {
                    for (int i = 0; i < manifest.files.Count; i++)
                    {
                        if (string.Equals(NormalizeRel(manifest.files[i].path), "UnityPlayer.dll", StringComparison.OrdinalIgnoreCase))
                        {
                            isUnityManifest = true;
                            break;
                        }
                    }
                }
                if (isUnityManifest)
                {
                    MigrateFromLegacyMtaIfNeeded(onProgress, ct);
                }

                // 0.5. Sync compressed asset packs (e.g. StreamingAssets/YukonResources) with SHA-256 verification
                if (manifest.packs != null && manifest.packs.Count > 0)
                {
                    if (!SyncAssetPacks(manifest.packs, onProgress, ct))
                        return false;
                }

                // 1. Load fast local hash cache so unchanged files verify instantaneously
                string cachePath = Path.Combine(ClientDir, ".yukon_sync_cache.json");
                var cache = LoadLocalCache(cachePath);
                var manifestSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var toDownload = new List<ClientFileEntry>();
                long totalBytesToDownload = 0;

                int totalFiles = manifest.files.Count;
                for (int i = 0; i < totalFiles; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var entry = manifest.files[i];
                    string normRel = NormalizeRel(entry.path);
                    manifestSet.Add(normRel);

                    if ((i % 40) == 0 || i == totalFiles - 1)
                    {
                        float p = 0.05f + 0.15f * ((float)(i + 1) / totalFiles);
                        int checkPct = (int)(100f * (i + 1) / totalFiles);
                        Report(onProgress, "checking", string.Format("Перевірка файлів|{0}%", checkPct), p);
                    }

                    string fullPath = Path.Combine(ClientDir, normRel.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(fullPath))
                    {
                        toDownload.Add(entry);
                        totalBytesToDownload += Math.Max(0, entry.size);
                        continue;
                    }

                    var fi = new FileInfo(fullPath);
                    if (fi.Length != entry.size)
                    {
                        toDownload.Add(entry);
                        totalBytesToDownload += Math.Max(0, entry.size);
                        continue;
                    }

                    LocalCacheEntry cached;
                    if (cache.TryGetValue(normRel, out cached) &&
                        cached.size == fi.Length &&
                        cached.ticks == fi.LastWriteTimeUtc.Ticks &&
                        string.Equals(cached.sha256, entry.sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        continue; // Verified instantaneously via cache
                    }

                    string actualSha = ComputeSha256(fullPath);
                    if (string.Equals(actualSha, entry.sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        cache[normRel] = new LocalCacheEntry { size = fi.Length, ticks = fi.LastWriteTimeUtc.Ticks, sha256 = actualSha };
                    }
                    else
                    {
                        toDownload.Add(entry);
                        totalBytesToDownload += Math.Max(0, entry.size);
                    }
                }

                // 2. Delete local files that were removed from the GitHub repository (protecting user settings/resources)
                Report(onProgress, "cleaning", "Перевірка файлів|Оптимізація...", 0.21f);
                int deletedCount = 0;
                foreach (string existingFull in Directory.GetFiles(ClientDir, "*", SearchOption.AllDirectories))
                {
                    ct.ThrowIfCancellationRequested();
                    string rel = NormalizeRel(existingFull.Substring(ClientDir.Length).TrimStart('\\', '/'));
                    if (rel.EndsWith(".yukon_tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(existingFull); } catch { }
                        continue;
                    }
                    if (IsProtectedPath(rel))
                        continue;
                    if (!manifestSet.Contains(rel))
                    {
                        try
                        {
                            File.Delete(existingFull);
                            cache.Remove(rel);
                            deletedCount++;
                        }
                        catch { }
                    }
                }

                // 3. Download ONLY missing / modified files (single file or multi-part chunks)
                long downloadedSoFar = 0;
                var sw = Stopwatch.StartNew();
                for (int i = 0; i < toDownload.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var entry = toDownload[i];
                    string normRel = NormalizeRel(entry.path);
                    string fullPath = Path.Combine(ClientDir, normRel.Replace('/', Path.DirectorySeparatorChar));
                    string dir = Path.GetDirectoryName(fullPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                    string tmpPath = fullPath + ".yukon_tmp";
                    string shortName = Path.GetFileName(normRel);
                    long fileBaseOffset = downloadedSoFar;

                    List<string> partUrls = (entry.urls != null && entry.urls.Count > 0)
                        ? entry.urls
                        : new List<string> { entry.url };

                    try
                    {
                        DownloadMultipartWithRetries(partUrls, tmpPath, (fileBytes) =>
                        {
                            long curTotal = fileBaseOffset + fileBytes;
                            float frac = totalBytesToDownload > 0 ? Math.Min(1f, (float)curTotal / totalBytesToDownload) : 1f;
                            double mbps = sw.Elapsed.TotalSeconds > 0.25 ? (curTotal / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds : 0.0;
                            float overall = 0.22f + 0.76f * frac;
                            string msg = string.Format("Оновлення клієнта|{0}% • {1:0.0} MB/s", (int)(overall * 100f), mbps);
                            Report(onProgress, "downloading", msg, overall);
                        }, ct);

                        // Verify SHA-256 before swapping into place; on mismatch retry once with cache-bust query
                        if (!string.IsNullOrEmpty(entry.sha256))
                        {
                            string gotSha = ComputeSha256(tmpPath);
                            if (!string.Equals(gotSha, entry.sha256, StringComparison.OrdinalIgnoreCase))
                            {
                                var bustedUrls = new List<string>(partUrls.Count);
                                long bust = DateTime.UtcNow.Ticks;
                                for (int u = 0; u < partUrls.Count; u++)
                                    bustedUrls.Add(partUrls[u] + (partUrls[u].Contains("?") ? "&t=" : "?t=") + bust);

                                DownloadMultipartWithRetries(bustedUrls, tmpPath, (fileBytes) =>
                                {
                                    long curTotal = fileBaseOffset + fileBytes;
                                    float frac = totalBytesToDownload > 0 ? Math.Min(1f, (float)curTotal / totalBytesToDownload) : 1f;
                                    double mbps = sw.Elapsed.TotalSeconds > 0.25 ? (curTotal / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds : 0.0;
                                    float overall = 0.22f + 0.76f * frac;
                                    string msg = string.Format("Оновлення клієнта|{0}% • {1:0.0} MB/s", (int)(overall * 100f), mbps);
                                    Report(onProgress, "downloading", msg, overall);
                                }, ct);

                                gotSha = ComputeSha256(tmpPath);
                                if (!string.Equals(gotSha, entry.sha256, StringComparison.OrdinalIgnoreCase))
                                {
                                    try { File.Delete(tmpPath); } catch { }
                                    DiagnosticReporter.ReportAsync("launcher", "client_hash_mismatch", "Лаунчер не завантажив файл клієнта",
                                        "Stage: sha256 verification\nFile: " + normRel + "\nExpected size: " + entry.size +
                                        "\nExpected SHA-256: " + entry.sha256 + "\nActual SHA-256: " + gotSha +
                                        "\nURLs: " + string.Join(" | ", partUrls.ToArray()), null);
                                    Report(onProgress, "error", "Помилка оновлення|Спробуйте ще раз", 0f);
                                    return false;
                                }
                            }
                        }

                        if (File.Exists(fullPath))
                        {
                            try { File.SetAttributes(fullPath, FileAttributes.Normal); } catch { }
                            File.Delete(fullPath);
                        }
                        File.Move(tmpPath, fullPath);

                        var fiNew = new FileInfo(fullPath);
                        cache[normRel] = new LocalCacheEntry
                        {
                            size = fiNew.Length,
                            ticks = fiNew.LastWriteTimeUtc.Ticks,
                            sha256 = entry.sha256
                        };
                        downloadedSoFar += Math.Max(0, entry.size);
                    }
                    catch (Exception ex)
                    {
                        try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                        DiagnosticReporter.ReportAsync("launcher", "client_file_download_failed", "Лаунчер не завантажив файл клієнта",
                            "Stage: download/write\nFile: " + normRel + "\nFile index: " + (i + 1) + "/" + toDownload.Count +
                            "\nExpected size: " + entry.size + "\nExpected SHA-256: " + entry.sha256 +
                            "\nURLs: " + string.Join(" | ", partUrls.ToArray()) +
                            "\nFree disk bytes: " + GetFreeDiskBytes(ClientDir) +
                            "\nError: " + DiagnosticReporter.DescribeException(ex), null);
                        Report(onProgress, "error", "Помилка оновлення|Спробуйте ще раз", 0f);
                        return false;
                    }
                }

                SaveLocalCache(cachePath, cache);
                string doneMsg = (toDownload.Count == 0 && deletedCount == 0)
                    ? "Клієнт готовий|Усі файли актуальні"
                    : "Клієнт готовий|Оновлення завершено";
                Report(onProgress, "ready", doneMsg, 1.0f);
                return true;
            }, ct);
        }

        private void MigrateFromLegacyMtaIfNeeded(Action<SyncProgress> onProgress, CancellationToken ct)
        {
            string markerPath = Path.Combine(ClientDir, ".yukon_unity_migrated");
            bool hasLegacy = File.Exists(Path.Combine(ClientDir, "gta_sa.exe"))
                || File.Exists(Path.Combine(ClientDir, "mtasa.dll"))
                || Directory.Exists(Path.Combine(ClientDir, "MTA"))
                || Directory.Exists(Path.Combine(ClientDir, "mods"))
                || Directory.Exists(Path.Combine(ClientDir, "models"));

            if (!hasLegacy)
            {
                if (!File.Exists(markerPath))
                {
                    try { File.WriteAllText(markerPath, "unity-migrated " + DateTime.UtcNow.ToString("o"), Encoding.UTF8); } catch { }
                }
                return;
            }

            Report(onProgress, "cleaning", "Перехід на Unity|Видалення старого MTA...", 0.04f);
            DiagnosticReporter.Log("INFO", "Legacy MTA client detected in " + ClientDir + " — starting automatic cleanup for Unity migration");

            // Close any running legacy gta_sa process so files are not locked
            try
            {
                foreach (Process p in Process.GetProcessesByName("gta_sa"))
                {
                    try { if (!p.HasExited) { p.Kill(); p.WaitForExit(3000); } } catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }

            for (int i = 0; i < LegacyMtaDirs.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                string dirPath = Path.Combine(ClientDir, LegacyMtaDirs[i]);
                if (Directory.Exists(dirPath))
                {
                    try { ForceDeleteDirectory(dirPath); } catch { }
                }
            }

            for (int i = 0; i < LegacyMtaFiles.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                string filePath = Path.Combine(ClientDir, LegacyMtaFiles[i]);
                if (File.Exists(filePath))
                {
                    try
                    {
                        File.SetAttributes(filePath, FileAttributes.Normal);
                        File.Delete(filePath);
                    }
                    catch { }
                }
            }

            // Remove old MTA YukonRP.exe (<= 650 KB without UnityPlayer.dll) & old sync cache so Unity exe is downloaded fresh
            if (!File.Exists(Path.Combine(ClientDir, "UnityPlayer.dll")))
            {
                string oldExe = Path.Combine(ClientDir, "YukonRP.exe");
                if (File.Exists(oldExe))
                {
                    try { File.SetAttributes(oldExe, FileAttributes.Normal); File.Delete(oldExe); } catch { }
                }
            }
            string oldCache = Path.Combine(ClientDir, ".yukon_sync_cache.json");
            if (File.Exists(oldCache)) { try { File.Delete(oldCache); } catch { } }

            try { File.WriteAllText(markerPath, "unity-migrated " + DateTime.UtcNow.ToString("o"), Encoding.UTF8); } catch { }
            DiagnosticReporter.Log("INFO", "Legacy MTA cleanup completed cleanly.");
        }

        private static void ForceDeleteDirectory(string path)
        {
            foreach (string file in Directory.GetFiles(path, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
            }
            Directory.Delete(path, true);
        }

        private bool SyncAssetPacks(List<ClientPackEntry> packs, Action<SyncProgress> onProgress, CancellationToken ct)
        {
            string packCachePath = Path.Combine(ClientDir, ".yukon_packs_cache.json");
            var installed = LoadPackCache(packCachePath);
            var toInstall = new List<ClientPackEntry>();
            long totalPackBytes = 0;

            for (int i = 0; i < packs.Count; i++)
            {
                var pk = packs[i];
                if (pk == null || string.IsNullOrWhiteSpace(pk.id)) continue;
                string prevSha;
                string targetFull = string.IsNullOrWhiteSpace(pk.targetDir)
                    ? ClientDir
                    : Path.Combine(ClientDir, NormalizeRel(pk.targetDir).Replace('/', Path.DirectorySeparatorChar));

                bool hasFiles = Directory.Exists(targetFull) && Directory.GetFiles(targetFull, "*", SearchOption.AllDirectories).Length > 0;
                if (installed.TryGetValue(pk.id, out prevSha) &&
                    string.Equals(prevSha, pk.sha256, StringComparison.OrdinalIgnoreCase) &&
                    hasFiles)
                {
                    continue;
                }
                toInstall.Add(pk);
                totalPackBytes += Math.Max(0, pk.size);
            }

            if (toInstall.Count == 0)
                return true;

            long downloadedSoFar = 0;
            var sw = Stopwatch.StartNew();

            for (int i = 0; i < toInstall.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var pk = toInstall[i];
                List<string> partUrls = (pk.urls != null && pk.urls.Count > 0)
                    ? pk.urls
                    : new List<string> { pk.url };

                string tmpZip = Path.Combine(ClientDir, ".yukon_pack_" + pk.id + ".zip.yukon_tmp");
                long baseOffset = downloadedSoFar;

                try
                {
                    DownloadMultipartWithRetries(partUrls, tmpZip, (fileBytes) =>
                    {
                        long curTotal = baseOffset + fileBytes;
                        float frac = totalPackBytes > 0 ? Math.Min(1f, (float)curTotal / totalPackBytes) : 1f;
                        double mbps = sw.Elapsed.TotalSeconds > 0.25 ? (curTotal / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds : 0.0;
                        float overall = 0.06f + 0.50f * frac;
                        string msg = string.Format("Завантаження Unity|{0}% • {1:0.0} MB/s", (int)(frac * 100f), mbps);
                        Report(onProgress, "downloading", msg, overall);
                    }, ct);

                    if (!string.IsNullOrEmpty(pk.sha256))
                    {
                        Report(onProgress, "checking", "Перевірка пакету|" + pk.id, 0.57f);
                        string gotSha = ComputeSha256(tmpZip);
                        if (!string.Equals(gotSha, pk.sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            try { File.Delete(tmpZip); } catch { }
                            DiagnosticReporter.ReportAsync("launcher", "client_pack_hash_mismatch", "Лаунчер не завантажив пакет ресурсів",
                                "Pack: " + pk.id + "\nExpected SHA-256: " + pk.sha256 + "\nActual SHA-256: " + gotSha, null);
                            Report(onProgress, "error", "Помилка оновлення|Спробуйте ще раз", 0f);
                            return false;
                        }
                    }

                    Report(onProgress, "cleaning", "Розпакування ресурсів|" + (i + 1) + "/" + toInstall.Count, 0.58f);
                    string targetFull = string.IsNullOrWhiteSpace(pk.targetDir)
                        ? ClientDir
                        : Path.Combine(ClientDir, NormalizeRel(pk.targetDir).Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(targetFull);

                    using (var archive = ZipFile.OpenRead(tmpZip))
                    {
                        int count = archive.Entries.Count;
                        for (int e = 0; e < count; e++)
                        {
                            ct.ThrowIfCancellationRequested();
                            var entry = archive.Entries[e];
                            if (string.IsNullOrEmpty(entry.Name)) continue; // directory entry
                            string destPath = Path.Combine(targetFull, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
                            string destDir = Path.GetDirectoryName(destPath);
                            if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);
                            if (File.Exists(destPath))
                            {
                                try { File.SetAttributes(destPath, FileAttributes.Normal); } catch { }
                            }
                            entry.ExtractToFile(destPath, true);
                        }
                    }

                    try { File.Delete(tmpZip); } catch { }
                    installed[pk.id] = pk.sha256 ?? string.Empty;
                    SavePackCache(packCachePath, installed);
                    downloadedSoFar += Math.Max(0, pk.size);
                }
                catch (Exception ex)
                {
                    try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
                    DiagnosticReporter.ReportAsync("launcher", "client_pack_failed", "Помилка розпакування пакету Unity",
                        "Pack: " + pk.id + "\nFree disk bytes: " + GetFreeDiskBytes(ClientDir) +
                        "\nError: " + DiagnosticReporter.DescribeException(ex), null);
                    Report(onProgress, "error", "Помилка оновлення|Спробуйте ще раз", 0f);
                    return false;
                }
            }
            return true;
        }

        private static Dictionary<string, string> LoadPackCache(string path)
        {
            if (File.Exists(path))
            {
                try
                {
                    var d = Json.Deserialize<Dictionary<string, string>>(File.ReadAllText(path, Encoding.UTF8));
                    if (d != null) return new Dictionary<string, string>(d, StringComparer.OrdinalIgnoreCase);
                }
                catch { }
            }
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        private static void SavePackCache(string path, Dictionary<string, string> cache)
        {
            try { File.WriteAllText(path, Json.Serialize(cache), Encoding.UTF8); } catch { }
        }

        private static bool IsProtectedPath(string normRel)
        {
            string lower = normRel.ToLowerInvariant();
            for (int i = 0; i < ProtectedPrefixes.Length; i++)
            {
                string p = ProtectedPrefixes[i];
                if (p.EndsWith("/"))
                {
                    if (lower.StartsWith(p, StringComparison.Ordinal)) return true;
                }
                else
                {
                    if (lower == p) return true;
                }
            }
            return false;
        }

        private static string NormalizeRel(string path)
        {
            return (path ?? string.Empty).Replace('\\', '/').TrimStart('/');
        }

        private static long GetFreeDiskBytes(string path)
        {
            try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))).AvailableFreeSpace; }
            catch { return -1; }
        }

        private static void Report(Action<SyncProgress> cb, string stage, string msg, float p)
        {
            if (cb != null)
                cb(new SyncProgress { Stage = stage, Message = msg, Progress01 = Math.Max(0f, Math.Min(1f, p)) });
        }

        private static string DownloadString(string url, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "YukonRPLauncher/" + CurrentLauncherVersion;
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.AllowAutoRedirect = true;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                return sr.ReadToEnd();
            }
        }

        private static void DownloadFileWithRetries(string url, string destPath, Action<long> onBytes, CancellationToken ct)
        {
            DownloadMultipartWithRetries(new List<string> { url }, destPath, onBytes, ct);
        }

        private static void DownloadMultipartWithRetries(List<string> partUrls, string destPath, Action<long> onBytes, CancellationToken ct)
        {
            const int maxRetries = 3;
            Exception lastEx = null;

            for (int attempt = 1; attempt <= maxRetries; attempt++)
            {
                try
                {
                    long totalWritten = 0;
                    using (var outFs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 262144))
                    {
                        byte[] buf = new byte[262144];
                        long lastReportTick = Environment.TickCount;

                        for (int p = 0; p < partUrls.Count; p++)
                        {
                            ct.ThrowIfCancellationRequested();
                            var req = (HttpWebRequest)WebRequest.Create(partUrls[p]);
                            req.UserAgent = "YukonRPLauncher/" + CurrentLauncherVersion;
                            req.Timeout = 30000;
                            req.ReadWriteTimeout = 60000;
                            req.AllowAutoRedirect = true;

                            using (var resp = (HttpWebResponse)req.GetResponse())
                            using (var stream = resp.GetResponseStream())
                            {
                                int read;
                                while ((read = stream.Read(buf, 0, buf.Length)) > 0)
                                {
                                    ct.ThrowIfCancellationRequested();
                                    outFs.Write(buf, 0, read);
                                    totalWritten += read;
                                    long now = Environment.TickCount;
                                    if (onBytes != null && (now - lastReportTick >= 80))
                                    {
                                        lastReportTick = now;
                                        onBytes(totalWritten);
                                    }
                                }
                            }
                        }
                    }
                    if (onBytes != null) onBytes(totalWritten);
                    return;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    lastEx = ex;
                    if (attempt < maxRetries) Thread.Sleep(1200 * attempt);
                }
            }
            throw lastEx ?? new IOException("Download failed");
        }

        private static string ComputeSha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 262144))
            {
                byte[] hash = sha.ComputeHash(fs);
                var sb = new StringBuilder(64);
                for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        private static Dictionary<string, LocalCacheEntry> LoadLocalCache(string path)
        {
            if (File.Exists(path))
            {
                try
                {
                    var d = Json.Deserialize<Dictionary<string, LocalCacheEntry>>(File.ReadAllText(path, Encoding.UTF8));
                    if (d != null) return new Dictionary<string, LocalCacheEntry>(d, StringComparer.OrdinalIgnoreCase);
                }
                catch { }
            }
            return new Dictionary<string, LocalCacheEntry>(StringComparer.OrdinalIgnoreCase);
        }

        private static void SaveLocalCache(string path, Dictionary<string, LocalCacheEntry> cache)
        {
            try { File.WriteAllText(path, Json.Serialize(cache), Encoding.UTF8); } catch { }
        }
    }
}
