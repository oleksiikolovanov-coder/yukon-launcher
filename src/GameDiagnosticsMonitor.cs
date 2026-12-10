using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace YukonRPLauncher
{
    /// <summary>
    /// Watches the real game process, not just the launch call. It reports sustained Windows
    /// "not responding" states, abnormal exits, quick exits and new MTA crash dumps, while using
    /// consecutive samples to avoid false hang alerts during normal loading screens.
    /// </summary>
    public sealed class GameDiagnosticsMonitor : IDisposable
    {
        private readonly string _clientDir;
        private readonly HashSet<string> _knownDumps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _sessionDumps = new List<string>();
        private Process _process;
        private DateTime _sessionStartedUtc;
        private string _server = string.Empty;
        private int _notRespondingSamples;
        private bool _hangReported;
        private bool _sessionWasLaunched;
        private bool _wasRunning;

        public GameDiagnosticsMonitor(string clientDir)
        {
            _clientDir = clientDir;
            SnapshotDumps();
        }

        public void Started(Process process, string server)
        {
            DisposeProcess();
            _process = process;
            _server = server ?? string.Empty;
            _sessionStartedUtc = DateTime.UtcNow;
            _notRespondingSamples = 0;
            _hangReported = false;
            _sessionWasLaunched = true;
            _wasRunning = true;
            _sessionDumps.Clear();
            SnapshotDumps();
            DiagnosticReporter.Log("INFO", "game launch pid=" + SafePid(_process) + " server=" + _server);
        }

        public bool Poll()
        {
            Process live = FindLiveGameProcess();
            if (live != null)
            {
                if (_process == null || SafePid(_process) != SafePid(live))
                {
                    DisposeProcess();
                    _process = live;
                    if (_sessionStartedUtc == DateTime.MinValue) _sessionStartedUtc = DateTime.UtcNow;
                }
                else
                {
                    live.Dispose();
                }

                _wasRunning = true;
                PollHang();
                foreach (string dump in PollNewDumps(true)) _sessionDumps.Add(dump);
                return true;
            }

            if (_wasRunning)
            {
                int? exitCode = SafeExitCode(_process);
                TimeSpan duration = _sessionStartedUtc == DateTime.MinValue ? TimeSpan.Zero : DateTime.UtcNow - _sessionStartedUtc;
                List<string> newDumps = new List<string>(_sessionDumps);
                foreach (string dump in PollNewDumps(true)) newDumps.Add(dump);
                bool abnormal = (exitCode.HasValue && exitCode.Value != 0) || newDumps.Count > 0 || (_sessionWasLaunched && duration.TotalSeconds < 15);
                if (abnormal)
                {
                    var details = new StringBuilder();
                    details.AppendLine("Server: " + _server);
                    details.AppendLine("PID: " + SafePid(_process));
                    details.AppendLine("Runtime: " + duration);
                    details.AppendLine("Exit code: " + (exitCode.HasValue ? exitCode.Value.ToString() : "unavailable"));
                    details.AppendLine("New dumps: " + (newDumps.Count == 0 ? "none" : string.Join(" | ", newDumps.ToArray())));
                    details.AppendLine(BuildLogTail());
                    DiagnosticReporter.ReportAsync("client", "client_crash", "Краш клієнта", details.ToString(), CollectAttachments(newDumps));
                }
                else
                {
                    DiagnosticReporter.Log("INFO", "game closed normally runtime=" + duration + " exit=" + (exitCode.HasValue ? exitCode.Value.ToString() : "n/a"));
                }
            }

            _wasRunning = false;
            _sessionWasLaunched = false;
            _sessionStartedUtc = DateTime.MinValue;
            _notRespondingSamples = 0;
            _hangReported = false;
            _sessionDumps.Clear();
            DisposeProcess();
            return false;
        }

        private void PollHang()
        {
            try
            {
                if (_process == null || _process.HasExited || _process.MainWindowHandle == IntPtr.Zero) return;
                if (_process.Responding)
                {
                    _notRespondingSamples = 0;
                    return;
                }

                _notRespondingSamples++;
                // 10 samples x 2.5 seconds = 25 seconds of continuous non-response.
                if (_notRespondingSamples < 10 || _hangReported) return;
                _hangReported = true;
                string details = BuildProcessDetails(_process) + Environment.NewLine + BuildLogTail();
                DiagnosticReporter.ReportAsync("client", "client_hang", "Клієнт завис", details, CollectAttachments(null));
            }
            catch (Exception ex) { DiagnosticReporter.Log("WARN", "hang probe failed: " + DiagnosticReporter.DescribeException(ex)); }
        }

        private Process FindLiveGameProcess()
        {
            foreach (string name in new[] { "YukonRP", "gta_sa" })
            {
                try
                {
                    Process[] processes = Process.GetProcessesByName(name);
                    Process selected = null;
                    for (int i = 0; i < processes.Length; i++)
                    {
                        if (selected == null && !processes[i].HasExited) selected = processes[i];
                        else processes[i].Dispose();
                    }
                    if (selected != null) return selected;
                }
                catch { }
            }
            return null;
        }

        private List<string> PollNewDumps(bool includeNames)
        {
            var added = new List<string>();
            foreach (string path in EnumerateDumpFiles())
            {
                string signature;
                try
                {
                    var fi = new FileInfo(path);
                    signature = path + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks;
                }
                catch { continue; }
                if (_knownDumps.Add(signature) && includeNames) added.Add(path);
            }
            return added;
        }

        private void SnapshotDumps()
        {
            foreach (string path in EnumerateDumpFiles())
            {
                try
                {
                    var fi = new FileInfo(path);
                    _knownDumps.Add(path + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks);
                }
                catch { }
            }
        }

        private IEnumerable<string> EnumerateDumpFiles()
        {
            foreach (string rel in new[] { Path.Combine("MTA", "dumps"), Path.Combine("MTA", "MTA", "dumps") })
            {
                string dir = Path.Combine(_clientDir, rel);
                if (!Directory.Exists(dir)) continue;
                string[] paths;
                try { paths = Directory.GetFiles(dir, "*", SearchOption.AllDirectories); }
                catch { continue; }
                foreach (string path in paths)
                    if (!path.EndsWith("README.txt", StringComparison.OrdinalIgnoreCase)) yield return path;
            }
        }

        private string BuildProcessDetails(Process process)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Server: " + _server);
            sb.AppendLine("PID: " + SafePid(process));
            sb.AppendLine("Not responding for: ~" + (_notRespondingSamples * 2.5).ToString("0.0") + " seconds");
            try { sb.AppendLine("Process: " + process.ProcessName); } catch { }
            try { sb.AppendLine("Exe: " + process.MainModule.FileName); } catch { }
            try { sb.AppendLine("Working set MB: " + (process.WorkingSet64 / 1024 / 1024)); } catch { }
            try { sb.AppendLine("Private memory MB: " + (process.PrivateMemorySize64 / 1024 / 1024)); } catch { }
            try { sb.AppendLine("Threads: " + process.Threads.Count); } catch { }
            try { sb.AppendLine("Start UTC: " + process.StartTime.ToUniversalTime().ToString("o")); } catch { }
            return sb.ToString();
        }

        private string BuildLogTail()
        {
            var sb = new StringBuilder("Recent client logs:\n");
            string localLow = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow", "DefaultCompany", "YukonRP", "Player.log");
            string unityTail = ReadTail(localLow, 6000);
            if (!string.IsNullOrWhiteSpace(unityTail)) sb.AppendLine("\n--- Unity Player.log ---\n" + unityTail);

            foreach (string rel in new[]
            {
                Path.Combine("YukonRP_Data", "output_log.txt"),
                Path.Combine("MTA", "logs", "logfile.txt"),
                Path.Combine("MTA", "logs", "console.log"),
                "lcmods.log"
            })
            {
                string path = Path.Combine(_clientDir, rel);
                string tail = ReadTail(path, 6000);
                if (!string.IsNullOrWhiteSpace(tail)) sb.AppendLine("\n--- " + rel + " ---\n" + tail);
            }
            return sb.ToString();
        }

        private IEnumerable<string> CollectAttachments(IEnumerable<string> dumps)
        {
            var result = new List<string>();
            foreach (string rel in new[]
            {
                Path.Combine("MTA", "logs", "logfile.txt"),
                Path.Combine("MTA", "logs", "console.log"),
                Path.Combine("MTA", "MTA", "logs", "logfile.txt"),
                "lcmods.log"
            })
            {
                string path = Path.Combine(_clientDir, rel);
                if (File.Exists(path)) result.Add(path);
            }
            if (dumps != null)
                foreach (string path in dumps)
                    if (File.Exists(path) && new FileInfo(path).Length <= 900000) result.Add(path);
            return result;
        }

        private static string ReadTail(string path, int maxBytes)
        {
            try
            {
                if (!File.Exists(path)) return string.Empty;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long start = Math.Max(0, fs.Length - maxBytes);
                    fs.Seek(start, SeekOrigin.Begin);
                    using (var sr = new StreamReader(fs, Encoding.UTF8, true))
                    {
                        string text = sr.ReadToEnd();
                        if (start > 0)
                        {
                            int newline = text.IndexOf('\n');
                            if (newline >= 0) text = text.Substring(newline + 1);
                        }
                        return text;
                    }
                }
            }
            catch { return string.Empty; }
        }

        private static int SafePid(Process process)
        {
            try { return process == null ? -1 : process.Id; } catch { return -1; }
        }

        private static int? SafeExitCode(Process process)
        {
            try { return process != null && process.HasExited ? (int?)process.ExitCode : null; }
            catch { return null; }
        }

        private void DisposeProcess()
        {
            if (_process != null) try { _process.Dispose(); } catch { }
            _process = null;
        }

        public void Dispose()
        {
            DisposeProcess();
        }
    }
}
