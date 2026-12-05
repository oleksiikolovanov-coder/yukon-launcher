using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace YukonRPLauncher
{
    public sealed class DiagnosticEnvelope
    {
        public string source { get; set; }
        public string eventType { get; set; }
        public string title { get; set; }
        public string details { get; set; }
        public string occurredAtUtc { get; set; }
        public string reportId { get; set; }
        public string installationId { get; set; }
        public string launcherVersion { get; set; }
        public string os { get; set; }
        public bool is64BitOs { get; set; }
        public bool is64BitProcess { get; set; }
        public int processorCount { get; set; }
        public long memoryMb { get; set; }
        public List<DiagnosticFile> files { get; set; }
    }

    public sealed class DiagnosticFile
    {
        public string name { get; set; }
        public string contentBase64 { get; set; }
    }

    /// <summary>
    /// Durable, privacy-conscious diagnostics transport. The launcher never contains the Telegram
    /// bot token: it sends bounded JSON reports to a relay, which owns the secret and topic routing.
    /// Failed reports remain on disk and are retried on the next launcher start.
    /// </summary>
    public static class DiagnosticReporter
    {
        private const int MaxTextChars = 24000;
        private const int MaxAttachmentBytes = 900000;
        private const int MaxQueueFiles = 50;
        private static readonly object Gate = new object();
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
        private static string _endpoint;
        private static string _apiKey;
        private static string _root;
        private static string _queueDir;
        private static string _logPath;
        private static string _installationId;

        public static void Initialize(string endpoint, string apiKey)
        {
            lock (Gate)
            {
                string overrideRoot = Environment.GetEnvironmentVariable("YUKON_DIAGNOSTICS_DIR");
                _root = string.IsNullOrWhiteSpace(overrideRoot)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YukonRP", "Diagnostics")
                    : Path.GetFullPath(overrideRoot);
                _queueDir = Path.Combine(_root, "Queue");
                _logPath = Path.Combine(_root, "launcher.log");
                Directory.CreateDirectory(_queueDir);
                _endpoint = string.IsNullOrWhiteSpace(endpoint) ? null : endpoint.Trim();
                _apiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
                _installationId = LoadOrCreateInstallationId();
                RotateLogIfNeeded();
            }
            Log("INFO", "diagnostics initialized; remote=" + (!string.IsNullOrEmpty(_endpoint)));
            if (!string.IsNullOrEmpty(_endpoint)) Task.Run((Action)FlushQueue);
        }

        public static void Configure(string endpoint, string apiKey)
        {
            Initialize(endpoint, apiKey);
        }

        public static void Log(string level, string message)
        {
            try
            {
                EnsureInitialized();
                string safe = (message ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
                lock (Gate)
                {
                    File.AppendAllText(_logPath,
                        DateTime.UtcNow.ToString("o") + " [" + level + "] " + safe + Environment.NewLine,
                        new UTF8Encoding(false));
                }
            }
            catch { }
        }

        public static Task ReportAsync(string source, string eventType, string title, string details, IEnumerable<string> attachmentPaths)
        {
            return Task.Run(() => ReportInternal(source, eventType, title, details, attachmentPaths));
        }

        public static void Report(string source, string eventType, string title, string details, IEnumerable<string> attachmentPaths)
        {
            Task.Run(() => ReportInternal(source, eventType, title, details, attachmentPaths));
        }

        public static void ReportBlocking(string source, string eventType, string title, string details, IEnumerable<string> attachmentPaths)
        {
            ReportInternal(source, eventType, title, details, attachmentPaths);
        }

        private static void ReportInternal(string source, string eventType, string title, string details, IEnumerable<string> attachmentPaths)
        {
            EnsureInitialized();
            var env = BuildEnvelope(source, eventType, title, details, attachmentPaths);
            string json = Json.Serialize(env);
            string pending = Path.Combine(_queueDir, DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "_" + env.reportId + ".json");
            try
            {
                File.WriteAllText(pending, json, new UTF8Encoding(false));
                TrimQueue();
                Log("ERROR", env.source + "/" + env.eventType + " report=" + env.reportId + " " + env.title);
                if (TrySend(json)) File.Delete(pending);
            }
            catch (Exception ex)
            {
                Log("ERROR", "diagnostic delivery failed: " + DescribeException(ex));
            }
        }

        private static DiagnosticEnvelope BuildEnvelope(string source, string eventType, string title, string details, IEnumerable<string> paths)
        {
            var files = new List<DiagnosticFile>();
            long totalAttachmentBytes = 0;
            if (paths != null)
            {
                foreach (string path in paths)
                {
                    try
                    {
                        if (files.Count >= 3 || string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
                        var fi = new FileInfo(path);
                        if (fi.Length <= 0 || fi.Length > MaxAttachmentBytes || totalAttachmentBytes + fi.Length > 1500000) continue;
                        byte[] bytes;
                        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        {
                            bytes = new byte[fs.Length];
                            int offset = 0;
                            while (offset < bytes.Length)
                            {
                                int read = fs.Read(bytes, offset, bytes.Length - offset);
                                if (read <= 0) break;
                                offset += read;
                            }
                        }
                        files.Add(new DiagnosticFile { name = SanitizeFileName(fi.Name), contentBase64 = Convert.ToBase64String(bytes) });
                        totalAttachmentBytes += bytes.Length;
                    }
                    catch { }
                }
            }

            return new DiagnosticEnvelope
            {
                source = source == "launcher" ? "launcher" : "client",
                eventType = Limit(eventType, 80),
                title = Limit(title, 200),
                details = Limit(details, MaxTextChars),
                occurredAtUtc = DateTime.UtcNow.ToString("o"),
                reportId = Guid.NewGuid().ToString("N"),
                installationId = _installationId,
                launcherVersion = UpdaterEngine.CurrentLauncherVersion,
                os = Environment.OSVersion.VersionString,
                is64BitOs = Environment.Is64BitOperatingSystem,
                is64BitProcess = Environment.Is64BitProcess,
                processorCount = Environment.ProcessorCount,
                memoryMb = GetPhysicalMemoryMb(),
                files = files
            };
        }

        private static bool TrySend(string json)
        {
            if (string.IsNullOrEmpty(_endpoint)) return false;
            try
            {
                byte[] body = Encoding.UTF8.GetBytes(json);
                var req = (HttpWebRequest)WebRequest.Create(_endpoint);
                req.Method = "POST";
                req.ContentType = "application/json; charset=utf-8";
                req.UserAgent = "YukonRPLauncher/" + UpdaterEngine.CurrentLauncherVersion;
                req.Timeout = 12000;
                req.ReadWriteTimeout = 12000;
                req.ContentLength = body.Length;
                if (!string.IsNullOrEmpty(_apiKey)) req.Headers["X-Yukon-Key"] = _apiKey;
                using (var stream = req.GetRequestStream()) stream.Write(body, 0, body.Length);
                using (var response = (HttpWebResponse)req.GetResponse())
                    return (int)response.StatusCode >= 200 && (int)response.StatusCode < 300;
            }
            catch (Exception ex)
            {
                Log("WARN", "relay unavailable: " + DescribeException(ex));
                return false;
            }
        }

        private static void FlushQueue()
        {
            try
            {
                foreach (string path in Directory.GetFiles(_queueDir, "*.json"))
                {
                    string json = File.ReadAllText(path, Encoding.UTF8);
                    if (!TrySend(json)) break;
                    File.Delete(path);
                }
            }
            catch (Exception ex) { Log("WARN", "queue flush failed: " + DescribeException(ex)); }
        }

        public static string DescribeException(Exception ex)
        {
            if (ex == null) return "unknown";
            var sb = new StringBuilder();
            int depth = 0;
            while (ex != null && depth++ < 6)
            {
                if (sb.Length > 0) sb.Append(" -> ");
                sb.Append(ex.GetType().FullName).Append(": ").Append(ex.Message);
                var web = ex as WebException;
                if (web != null)
                {
                    sb.Append(" [status=").Append(web.Status).Append(']');
                    var resp = web.Response as HttpWebResponse;
                    if (resp != null) sb.Append(" [http=").Append((int)resp.StatusCode).Append(' ').Append(resp.StatusDescription).Append(']');
                }
                ex = ex.InnerException;
            }
            return sb.ToString();
        }

        private static void EnsureInitialized()
        {
            if (_root == null) Initialize(null, null);
        }

        private static string LoadOrCreateInstallationId()
        {
            string path = Path.Combine(_root, "installation.id");
            try
            {
                if (File.Exists(path))
                {
                    string existing = File.ReadAllText(path).Trim();
                    Guid parsed;
                    if (Guid.TryParse(existing, out parsed)) return parsed.ToString("N");
                }
                string id = Guid.NewGuid().ToString("N");
                File.WriteAllText(path, id, new UTF8Encoding(false));
                return id;
            }
            catch { return Guid.NewGuid().ToString("N"); }
        }

        private static void RotateLogIfNeeded()
        {
            try
            {
                if (!File.Exists(_logPath) || new FileInfo(_logPath).Length < 5 * 1024 * 1024) return;
                string old = _logPath + ".1";
                if (File.Exists(old)) File.Delete(old);
                File.Move(_logPath, old);
            }
            catch { }
        }

        private static void TrimQueue()
        {
            try
            {
                string[] files = Directory.GetFiles(_queueDir, "*.json");
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < files.Length - MaxQueueFiles; i++) File.Delete(files[i]);
            }
            catch { }
        }

        private static string Limit(string value, int max)
        {
            value = value ?? string.Empty;
            return value.Length <= max ? value : value.Substring(0, max) + "\n...[truncated]";
        }

        private static string SanitizeFileName(string value)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) value = value.Replace(c, '_');
            return Limit(value, 100);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private sealed class MemoryStatus
        {
            public uint length = (uint)Marshal.SizeOf(typeof(MemoryStatus));
            public uint memoryLoad;
            public ulong totalPhysical;
            public ulong availablePhysical;
            public ulong totalPageFile;
            public ulong availablePageFile;
            public ulong totalVirtual;
            public ulong availableVirtual;
            public ulong availableExtendedVirtual;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx([In, Out] MemoryStatus status);

        private static long GetPhysicalMemoryMb()
        {
            try
            {
                var status = new MemoryStatus();
                return GlobalMemoryStatusEx(status) ? (long)(status.totalPhysical / 1024UL / 1024UL) : 0;
            }
            catch { return 0; }
        }
    }
}
