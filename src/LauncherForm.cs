using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace YukonRPLauncher
{
    public sealed class ServerInfo
    {
        public string Id;
        public string Name;
        public string Ip;
        public int Port;
        public bool Open;
    }

    public sealed class LauncherForm : Form
    {
        private const int WinWidth = 1160;
        private const int WinHeight = 680;
        private const int SidebarWidth = 74;
        private const float CornerRadius = 16f;
        private const int CornerBox = 18;
        private const string SerialNumber = "A4F8-91C2-E7B0-3D51";

        // Win32 Interop — persistent DIBSection + UpdateLayeredWindow (zero per-frame allocations!)
        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int x; public int y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE { public int cx; public int cy; }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public uint bmiColors;
        }

        private const int WS_EX_LAYERED = 0x80000;
        private const int WM_NCLBUTTONDOWN = 0xA1;
        private const int HT_CAPTION = 0x2;
        private const int ULW_ALPHA = 0x02;
        private const byte AC_SRC_OVER = 0x00;
        private const byte AC_SRC_ALPHA = 0x01;

        // Persistent DIBSection backbuffer (zero allocations per frame!)
        private IntPtr _memDc = IntPtr.Zero;
        private IntPtr _dibBitmap = IntPtr.Zero;
        private IntPtr _oldBitmap = IntPtr.Zero;
        private IntPtr _dibBits = IntPtr.Zero;
        private Bitmap _backBitmap;
        private Graphics _backGraphics;

        // Pre-baked static background (sidebar + bg_miami + nav capsule + online pill)
        private Bitmap _staticBg;

        // Precomputed SDF corner alpha table (only 18x18 = 324 pixels per corner!)
        private readonly float[,] _cornerMask = new float[CornerBox, CornerBox];

        // Reusable GDI+ objects (zero per-frame allocations!)
        private readonly ImageAttributes _alphaAttr = new ImageAttributes();
        private readonly ColorMatrix _alphaMatrix = new ColorMatrix();
        private readonly StringFormat _toastFormat = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter
        };

        // Pre-downsampled 1:1 Format32bppPArgb asset cache (fast native GDI+ blitting!)
        private readonly Dictionary<string, Bitmap> _assets = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        private readonly PrivateFontCollection _privateFonts = new PrivateFontCollection();
        private readonly Font _fontToast;
        private readonly Font _fontSmallMuted;
        private readonly Font _fontPillValue;
        private readonly Font _fontStatus;
        private readonly string _pngDir;
        private readonly string _launcherDir;
        private readonly UpdaterEngine _updater;
        private readonly GameDiagnosticsMonitor _gameDiagnostics;
        private ServersConfigRoot _serversConfig;

        // Live server online & sync status
        private bool _onlineQueryDone;
        private bool _testServerOnline;
        private int _onlinePlayers;
        private int _maxPlayers = 32;
        private string _liveStatusText = "Клієнт готовий|Усі файли актуальні";
        private float _liveProgress01;
        private bool _isBusy;
        private CancellationTokenSource _syncCts;

        // Servers (populated from servers.json, auto-refreshed from GitHub)
        private ServerInfo[] _servers = new[]
        {
            new ServerInfo { Id = "test", Name = "YukonRP TEST", Ip = "79.108.160.222", Port = 22003, Open = true },
            new ServerInfo { Id = "s1", Name = "Server 01", Ip = "", Port = 22003, Open = false },
            new ServerInfo { Id = "s2", Name = "Server 02", Ip = "", Port = 22003, Open = false },
            new ServerInfo { Id = "s3", Name = "Server 03", Ip = "", Port = 22003, Open = false },
            new ServerInfo { Id = "s4", Name = "Server 04", Ip = "", Port = 22003, Open = false },
            new ServerInfo { Id = "s5", Name = "Server 05", Ip = "", Port = 22003, Open = false }
        };

        // Launcher State
        private string _activeBranch = "miami";
        private string _selectedServerId = "test";
        private string _statusKey = "ready";
        private bool _isConnecting;
        private bool _isGameRunning;
        private bool _serialCopied;

        // Animation State (flat array for zero-allocation iteration)
        private static readonly string[] AnimKeys = new[]
        {
            "logo", "side-miami", "side-gta4", "side-gta5", "serial",
            "win-min", "win-close", "play", "footer-tg", "footer-ds", "footer-site",
            "srv-test", "srv-s1", "srv-s2", "srv-s3", "srv-s4", "srv-s5"
        };
        private readonly Dictionary<string, int> _keyIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly float[] _hoverT = new float[AnimKeys.Length];

        private string _hoveredId;
        private string _pressedId;
        private float _serversPanelAlpha = 1f;
        private float _heroFadeAlpha = 1f;
        private float _spinnerAngle;
        private bool _needsRender = true;

        private string _toastMessage = string.Empty;
        private float _toastAlpha;
        private DateTime _toastHideAt = DateTime.MinValue;

        private readonly ToolTip _toolTip;
        private string _lastTooltipId;

        // Hitboxes
        private readonly Rectangle _rcLogo = new Rectangle(13, 18, 48, 48);
        private readonly Rectangle _rcSideMiami = new Rectangle(17, 274, 40, 40);
        private readonly Rectangle _rcSideGta4 = new Rectangle(17, 320, 40, 40);
        private readonly Rectangle _rcSideGta5 = new Rectangle(17, 366, 40, 40);
        private readonly Rectangle _rcSerial = new Rectangle(17, 616, 40, 40);

        private readonly Rectangle _rcWinMin = new Rectangle(1100, 12, 24, 24);
        private readonly Rectangle _rcWinClose = new Rectangle(1126, 12, 24, 24);

        private Rectangle _rcPlayBtn = new Rectangle(114, 432, 138, 44);
        private readonly Rectangle[] _rcServers = new Rectangle[6];

        private readonly Rectangle _rcFooterTg = new Rectangle(980, 616, 40, 40);
        private readonly Rectangle _rcFooterDs = new Rectangle(1030, 616, 40, 40);
        private readonly Rectangle _rcFooterSite = new Rectangle(1080, 616, 40, 40);

        private readonly System.Windows.Forms.Timer _animTimer;
        private readonly System.Windows.Forms.Timer _onlineTimer;
        private readonly System.Windows.Forms.Timer _gameWatchTimer;
        private readonly System.Windows.Forms.Timer _serialTimer;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED;
                return cp;
            }
        }

        public LauncherForm()
        {
            Text = "YukonRP Launcher";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(WinWidth, WinHeight);
            BackColor = Color.FromArgb(17, 17, 22);

            for (int i = 0; i < AnimKeys.Length; i++) _keyIndex[AnimKeys[i]] = i;

            BuildCornerSdfMask();
            InitPersistentBackBuffer();

            string baseDir = Path.GetDirectoryName(typeof(LauncherForm).Assembly.Location);
            if (string.IsNullOrEmpty(baseDir)) baseDir = AppDomain.CurrentDomain.BaseDirectory;
            _launcherDir = baseDir;
            _updater = new UpdaterEngine(_launcherDir);
            _serversConfig = _updater.LoadLocalServersConfig();
            DiagnosticReporter.Configure(_serversConfig.diagnosticEndpoint, _serversConfig.diagnosticApiKey);
            _gameDiagnostics = new GameDiagnosticsMonitor(_updater.ClientDir);
            ApplyServersConfig(_serversConfig);

            string icoPath = ResolvePath(baseDir, "launcher.ico");
            if (File.Exists(icoPath))
            {
                try { Icon = new Icon(icoPath); } catch { }
            }

            _pngDir = ResolveDir(baseDir, Path.Combine("assets", "png"));
            LoadAndBakeAssets();
            BakeStaticBackground();

            string fontPath = ResolvePath(baseDir, Path.Combine("assets", "fonts", "Inter-500.ttf"));
            if (File.Exists(fontPath))
            {
                try { _privateFonts.AddFontFile(fontPath); } catch { }
            }
            string fontBoldPath = ResolvePath(baseDir, Path.Combine("assets", "fonts", "Inter-700.ttf"));
            if (File.Exists(fontBoldPath))
            {
                try { _privateFonts.AddFontFile(fontBoldPath); } catch { }
            }
            FontFamily ff = _privateFonts.Families.Length > 0 ? _privateFonts.Families[0] : new FontFamily("Segoe UI");
            _fontToast = new Font(ff, 9.2f, FontStyle.Regular, GraphicsUnit.Point);
            _fontSmallMuted = new Font(ff, 8.2f, FontStyle.Regular, GraphicsUnit.Point);
            _fontPillValue = new Font(ff, 11.2f, FontStyle.Bold, GraphicsUnit.Point);
            _fontStatus = new Font(ff, 9.0f, FontStyle.Bold, GraphicsUnit.Point);

            int panelX = 825;
            int panelY = 182;
            int rowX = panelX + 10;
            int rowY = panelY + 38;
            for (int i = 0; i < 6; i++)
            {
                if (i == 1) rowY += 9;
                _rcServers[i] = new Rectangle(rowX, rowY, 275, 40);
                rowY += 42;
            }

            _toolTip = new ToolTip { InitialDelay = 250, ReshowDelay = 100, AutoPopDelay = 4000 };

            _animTimer = new System.Windows.Forms.Timer { Interval = 16 };
            _animTimer.Tick += OnAnimTick;

            _onlineTimer = new System.Windows.Forms.Timer { Interval = 12000 };
            _onlineTimer.Tick += (s, e) => RefreshOnlineCountAsync();

            // Motivation: Poll whether YukonRP.exe / gta_sa.exe is running so the Play button
            // turns into a non-clickable "У грі" state while the game is open and restores automatically on exit.
            _gameWatchTimer = new System.Windows.Forms.Timer { Interval = 2500 };
            _gameWatchTimer.Tick += (s, e) => PollGameRunningState();

            _serialTimer = new System.Windows.Forms.Timer { Interval = 1800 };
            _serialTimer.Tick += (s, e) =>
            {
                _serialTimer.Stop();
                _serialCopied = false;
                WakeAnimation();
            };

            UpdatePlayButtonBounds();
        }

        private void ApplyServersConfig(ServersConfigRoot cfg)
        {
            if (cfg == null || cfg.servers == null || cfg.servers.Count == 0) return;
            var list = new List<ServerInfo>();
            for (int i = 0; i < cfg.servers.Count && i < 6; i++)
            {
                var c = cfg.servers[i];
                list.Add(new ServerInfo
                {
                    Id = c.id ?? ("s" + i),
                    Name = c.name ?? c.id,
                    Ip = c.ip ?? string.Empty,
                    Port = c.port > 0 ? c.port : 22003,
                    Open = c.open
                });
            }
            if (list.Count > 0) _servers = list.ToArray();
        }

        private void InitPersistentBackBuffer()
        {
            IntPtr screenDc = GetDC(IntPtr.Zero);
            try
            {
                _memDc = CreateCompatibleDC(screenDc);
                var bmi = new BITMAPINFO();
                bmi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
                bmi.bmiHeader.biWidth = WinWidth;
                bmi.bmiHeader.biHeight = -WinHeight; // top-down DIB!
                bmi.bmiHeader.biPlanes = 1;
                bmi.bmiHeader.biBitCount = 32;
                bmi.bmiHeader.biCompression = 0; // BI_RGB

                _dibBitmap = CreateDIBSection(_memDc, ref bmi, 0, out _dibBits, IntPtr.Zero, 0);
                _oldBitmap = SelectObject(_memDc, _dibBitmap);

                // Wrap the exact DIB memory in a GDI+ Bitmap (zero copy!)
                _backBitmap = new Bitmap(WinWidth, WinHeight, WinWidth * 4, PixelFormat.Format32bppPArgb, _dibBits);
                _backGraphics = Graphics.FromImage(_backBitmap);
                _backGraphics.SmoothingMode = SmoothingMode.None;
                _backGraphics.InterpolationMode = InterpolationMode.NearestNeighbor;
                _backGraphics.PixelOffsetMode = PixelOffsetMode.None;
                _backGraphics.CompositingQuality = CompositingQuality.HighSpeed;
                _backGraphics.TextRenderingHint = TextRenderingHint.AntiAlias;
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        private void BuildCornerSdfMask()
        {
            float cx = CornerRadius;
            float cy = CornerRadius;
            for (int y = 0; y < CornerBox; y++)
            {
                for (int x = 0; x < CornerBox; x++)
                {
                    float dx = Math.Max(0f, cx - (x + 0.5f));
                    float dy = Math.Max(0f, cy - (y + 0.5f));
                    float dist = (float)Math.Sqrt(dx * dx + dy * dy);
                    _cornerMask[x, y] = Math.Max(0f, Math.Min(1f, CornerRadius - dist + 0.5f));
                }
            }
        }

        private void LoadAndBakeAssets()
        {
            if (!Directory.Exists(_pngDir)) return;
            foreach (string file in Directory.GetFiles(_pngDir, "*.png"))
            {
                string key = Path.GetFileNameWithoutExtension(file);
                try
                {
                    using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var src = (Bitmap)Image.FromStream(fs))
                    {
                        bool is1x = key.Equals("bg_miami", StringComparison.OrdinalIgnoreCase);
                        int tw = is1x ? src.Width : Math.Max(1, src.Width / 2);
                        int th = is1x ? src.Height : Math.Max(1, src.Height / 2);

                        // Pre-downsample 2x Retina -> 1:1 Format32bppPArgb ONCE with HighQualityBicubic!
                        var baked = new Bitmap(tw, th, PixelFormat.Format32bppPArgb);
                        using (var g = Graphics.FromImage(baked))
                        {
                            g.CompositingMode = CompositingMode.SourceCopy;
                            g.InterpolationMode = is1x ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
                            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.DrawImage(src, new Rectangle(0, 0, tw, th), new Rectangle(0, 0, src.Width, src.Height), GraphicsUnit.Pixel);
                        }
                        _assets[key] = baked;
                    }
                }
                catch { }
            }

            // Motivation: Force-load embedded Unity sidebar icons + ui_btn_play_running.png so
            // existing players who auto-update only YukonRPLauncher.exe immediately get the new Unity
            // icon instead of the old GTA SA icon stored on disk.
            string[] embeddedAssets = new[]
            {
                "ui_btn_play_running",
                "ui_side_miami_active",
                "ui_side_miami_hover",
                "ui_side_miami_idle"
            };
            var asm = System.Reflection.Assembly.GetExecutingAssembly();
            for (int e = 0; e < embeddedAssets.Length; e++)
            {
                string key = embeddedAssets[e];
                bool forceOverride = key.StartsWith("ui_side_miami_", StringComparison.OrdinalIgnoreCase);
                if (!forceOverride && _assets.ContainsKey(key)) continue;
                try
                {
                    using (var s = asm.GetManifestResourceStream(key + ".png"))
                    {
                        if (s == null) continue;
                        // Refresh on-disk PNG copy as well if writable
                        if (forceOverride && Directory.Exists(_pngDir))
                        {
                            try
                            {
                                using (var fsOut = new FileStream(Path.Combine(_pngDir, key + ".png"), FileMode.Create, FileAccess.Write, FileShare.Read))
                                    s.CopyTo(fsOut);
                                s.Position = 0;
                            }
                            catch { try { s.Position = 0; } catch { } }
                        }
                        using (var src = (Bitmap)Image.FromStream(s))
                        {
                            int tw = Math.Max(1, src.Width / 2);
                            int th = Math.Max(1, src.Height / 2);
                            var baked = new Bitmap(tw, th, PixelFormat.Format32bppPArgb);
                            using (var g = Graphics.FromImage(baked))
                            {
                                g.CompositingMode = CompositingMode.SourceCopy;
                                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                                g.DrawImage(src, new Rectangle(0, 0, tw, th), new Rectangle(0, 0, src.Width, src.Height), GraphicsUnit.Pixel);
                            }
                            Bitmap old;
                            if (_assets.TryGetValue(key, out old) && old != null) old.Dispose();
                            _assets[key] = baked;
                        }
                    }
                }
                catch { }
            }
        }

        private void BakeStaticBackground()
        {
            // Pre-composite everything that never moves into ONE fast 1160x680 Format32bppPArgb buffer!
            _staticBg = new Bitmap(WinWidth, WinHeight, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(_staticBg))
            {
                g.Clear(Color.FromArgb(255, 18, 18, 22));
                DrawFast(g, "bg_miami", SidebarWidth, 0);
                using (var sbBrush = new SolidBrush(Color.FromArgb(255, 18, 18, 22)))
                {
                    g.FillRectangle(sbBrush, 0, 0, SidebarWidth, WinHeight);
                }
                DrawFast(g, "sidebar_nav_capsule", 11, 268);
                // Online pill is now rendered dynamically in RenderToGraphics() with live MTA player count
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            RenderAndPresent();
            PollGameRunningState();
            _onlineTimer.Start();
            _gameWatchTimer.Start();
            StartBackgroundInitAsync();
        }

        private async void StartBackgroundInitAsync()
        {
            // 1. Refresh servers.json from GitHub so IP/port changes apply immediately
            try
            {
                var updated = await _updater.RefreshServersConfigAsync(_serversConfig);
                if (updated != null)
                {
                    _serversConfig = updated;
                    DiagnosticReporter.Configure(updated.diagnosticEndpoint, updated.diagnosticApiKey);
                    ApplyServersConfig(updated);
                }
            }
            catch { }

            // 2. Query live MTA server online player count
            RefreshOnlineCountAsync();

            // 3. Check for launcher self-update from GitHub
            try
            {
                _isBusy = true;
                WakeAnimation();
                bool restarting = await _updater.CheckAndSelfUpdateLauncherAsync(_serversConfig, OnSyncProgress);
                if (restarting)
                {
                    Close();
                    return;
                }
            }
            catch { }
            finally
            {
                _isBusy = false;
                _liveProgress01 = 0f;
                string clientExe = Path.Combine(_updater.ClientDir, "YukonRP.exe");
                _liveStatusText = File.Exists(clientExe)
                    ? "Клієнт готовий|Версія " + UpdaterEngine.CurrentLauncherVersion
                    : "Потрібне оновлення|Натисніть «Грати»";
                WakeAnimation();
            }
        }

        private async void RefreshOnlineCountAsync()
        {
            ServerInfo target = null;
            for (int i = 0; i < _servers.Length; i++)
            {
                if (_servers[i].Open && !string.IsNullOrWhiteSpace(_servers[i].Ip))
                {
                    target = _servers[i];
                    break;
                }
            }
            if (target == null) return;

            var res = await MtaServerQuery.QueryAsync(target.Ip, target.Port, 2500);
            if (IsDisposed) return;

            _onlineQueryDone = true;
            _testServerOnline = res.Online;
            if (res.Online)
            {
                _onlinePlayers = res.Players;
                _maxPlayers = res.MaxPlayers > 0 ? res.MaxPlayers : 32;
            }
            WakeAnimation();
        }

        private void OnSyncProgress(SyncProgress p)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke((Action<SyncProgress>)OnSyncProgress, p); } catch { }
                return;
            }
            _liveStatusText = p.Message ?? string.Empty;
            _liveProgress01 = p.Progress01;
            WakeAnimation();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            RenderToGraphics(e.Graphics);
        }

        private void WakeAnimation()
        {
            _needsRender = true;
            if (!_animTimer.Enabled) _animTimer.Start();
        }

        private static string ResolvePath(string baseDir, string relPath)
        {
            string p1 = Path.Combine(baseDir, relPath);
            if (File.Exists(p1)) return p1;
            string p2 = Path.GetFullPath(Path.Combine(baseDir, "..", relPath));
            if (File.Exists(p2)) return p2;
            return p1;
        }

        private static string ResolveDir(string baseDir, string relDir)
        {
            string d1 = Path.Combine(baseDir, relDir);
            if (Directory.Exists(d1)) return d1;
            string d2 = Path.GetFullPath(Path.Combine(baseDir, "..", relDir));
            if (Directory.Exists(d2)) return d2;
            return d1;
        }

        private Bitmap GetAsset(string name)
        {
            Bitmap bmp;
            return _assets.TryGetValue(name, out bmp) ? bmp : null;
        }

        private void DrawFast(Graphics g, string name, int x, int y)
        {
            var bmp = GetAsset(name);
            if (bmp != null) g.DrawImageUnscaled(bmp, x, y);
        }

        private void DrawAlpha(Graphics g, string name, int x, int y, float alpha)
        {
            if (alpha <= 0.005f) return;
            var bmp = GetAsset(name);
            if (bmp == null) return;
            if (alpha >= 0.995f)
            {
                g.DrawImageUnscaled(bmp, x, y);
                return;
            }
            _alphaMatrix.Matrix33 = alpha;
            _alphaAttr.SetColorMatrix(_alphaMatrix, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
            g.DrawImage(bmp, new Rectangle(x, y, bmp.Width, bmp.Height), 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, _alphaAttr);
        }

        private float GetHover(string key)
        {
            int idx;
            return _keyIndex.TryGetValue(key, out idx) ? _hoverT[idx] : 0f;
        }

        private ServerInfo CurrentServer
        {
            get
            {
                for (int i = 0; i < _servers.Length; i++)
                {
                    if (_servers[i].Id == _selectedServerId) return _servers[i];
                }
                return _servers[0];
            }
        }

        private void UpdatePlayButtonBounds()
        {
            int w;
            if (_activeBranch != "miami") w = 174;
            else if (!CurrentServer.Open) w = 158;
            else if (_isConnecting) w = 194;
            else w = 138;
            _rcPlayBtn = new Rectangle(114, 432, w, 44);
        }

        private void OnAnimTick(object sender, EventArgs e)
        {
            bool dirty = _needsRender;
            bool stillAnimating = false;
            _needsRender = false;

            for (int i = 0; i < AnimKeys.Length; i++)
            {
                float target = (_hoveredId == AnimKeys[i]) ? 1f : 0f;
                float cur = _hoverT[i];
                if (Math.Abs(target - cur) > 0.008f)
                {
                    float next = cur + (target - cur) * 0.30f;
                    if (Math.Abs(target - next) < 0.015f) next = target;
                    else stillAnimating = true;
                    _hoverT[i] = next;
                    dirty = true;
                }
            }

            float panelTarget = (_activeBranch == "miami") ? 1f : 0f;
            if (Math.Abs(panelTarget - _serversPanelAlpha) > 0.008f)
            {
                _serversPanelAlpha += (panelTarget - _serversPanelAlpha) * 0.25f;
                if (Math.Abs(panelTarget - _serversPanelAlpha) < 0.015f) _serversPanelAlpha = panelTarget;
                else stillAnimating = true;
                dirty = true;
            }

            if (_heroFadeAlpha < 1f)
            {
                _heroFadeAlpha = Math.Min(1f, _heroFadeAlpha + 0.16f);
                if (_heroFadeAlpha < 1f) stillAnimating = true;
                dirty = true;
            }

            if (_isConnecting || _isBusy)
            {
                _spinnerAngle = (_spinnerAngle + 5.45f) % 360f;
                stillAnimating = true;
                dirty = true;
            }

            if (_toastHideAt > DateTime.Now)
            {
                stillAnimating = true;
                if (_toastAlpha < 1f)
                {
                    _toastAlpha = Math.Min(1f, _toastAlpha + 0.16f);
                    dirty = true;
                }
            }
            else if (_toastAlpha > 0f)
            {
                _toastAlpha = Math.Max(0f, _toastAlpha - 0.11f);
                if (_toastAlpha > 0f) stillAnimating = true;
                dirty = true;
            }

            if (dirty && IsHandleCreated && Visible && WindowState != FormWindowState.Minimized)
            {
                RenderAndPresent();
            }

            // Stop timer completely when idle -> 0% CPU usage!
            if (!stillAnimating && !_needsRender)
            {
                _animTimer.Stop();
            }
        }

        private void PollGameRunningState()
        {
            bool running = _gameDiagnostics.Poll();
            if (running == _isGameRunning)
                return;

            _isGameRunning = running;
            if (!_isBusy && !_isConnecting)
            {
                if (_isGameRunning)
                {
                    _statusKey = "running";
                    _liveProgress01 = 0f;
                    _liveStatusText = "У грі|" + CurrentServer.Name;
                }
                else
                {
                    _statusKey = "ready";
                    _liveProgress01 = 0f;
                    _liveStatusText = "Клієнт готовий|Версія " + UpdaterEngine.CurrentLauncherVersion;
                }
            }
            UpdatePlayButtonBounds();
            WakeAnimation();
        }

        private async void OnPlayClick()
        {
            if (_activeBranch != "miami")
            {
                ShowToast("Цей розділ наразі у розробці");
                return;
            }
            if (!CurrentServer.Open)
            {
                ShowToast("Сервер закритий. Оберіть YukonRP TEST зверху");
                return;
            }
            if (_isConnecting || _isBusy || _isGameRunning) return;

            _isConnecting = true;
            _isBusy = true;
            _statusKey = "connecting";
            _liveProgress01 = 0.02f;
            _liveStatusText = "Перевірка файлів|Зачекайте...";
            UpdatePlayButtonBounds();
            ShowToast("Синхронізація клієнта YukonRP...");
            WakeAnimation();

            _syncCts = new CancellationTokenSource();
            bool ok = false;
            try
            {
                ok = await _updater.SyncClientAsync(_serversConfig, OnSyncProgress, _syncCts.Token);
            }
            catch (OperationCanceledException)
            {
                ok = false;
            }
            catch (Exception ex)
            {
                _liveStatusText = "Помилка оновлення|Спробуйте ще раз";
                DiagnosticReporter.Report("launcher", "client_update_unhandled", "Лаунчер не завантажив файл клієнта",
                    DiagnosticReporter.DescribeException(ex), null);
                ok = false;
            }

            if (IsDisposed) return;

            _isConnecting = false;
            _isBusy = false;
            UpdatePlayButtonBounds();

            if (!ok)
            {
                _statusKey = "error";
                ShowToast("Помилка оновлення клієнта. Спробуйте ще раз.");
                WakeAnimation();
                return;
            }

            string clientExe = Path.Combine(_updater.ClientDir, "YukonRP.exe");
            if (!File.Exists(clientExe))
            {
                _statusKey = "error";
                _liveStatusText = "Клієнт не знайдено|Перезапустіть оновлення";
                ShowToast("Файл клієнта не знайдено!");
                DiagnosticReporter.Report("launcher", "client_executable_missing", "Лаунчер не завантажив файл клієнта",
                    "Missing file after successful sync: " + clientExe, null);
                WakeAnimation();
                return;
            }

            // Launch YukonRP Unity client with server IP/port arguments read dynamically from servers.json
            var srv = CurrentServer;
            string connectArgs = !string.IsNullOrWhiteSpace(srv.Ip)
                ? string.Format("--server {0} --port {1}", srv.Ip, srv.Port)
                : string.Empty;

            _isGameRunning = true;
            _statusKey = "running";
            _liveProgress01 = 0f;
            _liveStatusText = "У грі|" + srv.Name;
            ShowToast("Запуск " + srv.Name + " (" + srv.Ip + ":" + srv.Port + ")");
            WakeAnimation();

            try
            {
                Process gameProcess = Process.Start(new ProcessStartInfo
                {
                    FileName = clientExe,
                    Arguments = connectArgs,
                    WorkingDirectory = _updater.ClientDir,
                    UseShellExecute = true
                });
                _gameDiagnostics.Started(gameProcess, srv.Name + " " + srv.Ip + ":" + srv.Port);
            }
            catch (Exception ex)
            {
                _isGameRunning = false;
                _statusKey = "error";
                _liveStatusText = "Помилка запуску|Спробуйте ще раз";
                ShowToast("Помилка запуску: " + ex.Message);
                DiagnosticReporter.Report("client", "client_launch_failed", "Клієнт не запустився",
                    "Exe: " + clientExe + "\nArguments: " + connectArgs + "\nError: " + DiagnosticReporter.DescribeException(ex), null);
                WakeAnimation();
            }
        }

        public void ShowToast(string message)
        {
            _toastMessage = message;
            _toastHideAt = DateTime.Now.AddMilliseconds(2400);
            WakeAnimation();
        }

        // ==================== HIT TESTING ====================
        private string HitTest(Point pt)
        {
            if (_rcWinClose.Contains(pt)) return "win-close";
            if (_rcWinMin.Contains(pt)) return "win-min";
            if (_rcLogo.Contains(pt)) return "logo";
            if (_rcSideMiami.Contains(pt)) return "side-miami";
            if (_rcSideGta4.Contains(pt)) return "side-gta4";
            if (_rcSideGta5.Contains(pt)) return "side-gta5";
            if (_rcSerial.Contains(pt)) return "serial";
            if (_rcPlayBtn.Contains(pt)) return "play";
            if (_rcFooterTg.Contains(pt)) return "footer-tg";
            if (_rcFooterDs.Contains(pt)) return "footer-ds";
            if (_rcFooterSite.Contains(pt)) return "footer-site";

            if (_activeBranch == "miami")
            {
                for (int i = 0; i < _rcServers.Length; i++)
                {
                    if (_rcServers[i].Contains(pt)) return "srv-" + _servers[i].Id;
                }
            }
            return null;
        }

        private static string GetTooltipText(string id)
        {
            switch (id)
            {
                case "logo": return "YukonRP";
                case "side-miami": return "YukonRP Unity — Сервери";
                case "side-gta4": return "GTA IV (У розробці)";
                case "side-gta5": return "GTA V (У розробці)";
                case "serial": return "Скопіювати серійний номер (" + SerialNumber + ")";
                case "footer-tg": return "Телеграм";
                case "footer-ds": return "Діскорд";
                case "footer-site": return "Наш сайт";
                case "win-min": return "Згорнути";
                case "win-close": return "Закрити";
                default: return null;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            string hit = HitTest(e.Location);
            if (hit != _hoveredId)
            {
                _hoveredId = hit;

                if (hit == "play" && (_activeBranch != "miami" || !CurrentServer.Open || _isGameRunning))
                    Cursor = Cursors.No;
                else if (hit != null)
                    Cursor = Cursors.Hand;
                else
                    Cursor = Cursors.Default;

                if (hit != _lastTooltipId)
                {
                    _lastTooltipId = hit;
                    string tip = GetTooltipText(hit);
                    _toolTip.SetToolTip(this, tip ?? string.Empty);
                }

                WakeAnimation();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoveredId != null || _pressedId != null)
            {
                _hoveredId = null;
                _pressedId = null;
                Cursor = Cursors.Default;
                WakeAnimation();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;

            string hit = HitTest(e.Location);
            if (hit != null)
            {
                _pressedId = hit;
                WakeAnimation();
            }
            else
            {
                ReleaseCapture();
                SendMessage(Handle, WM_NCLBUTTONDOWN, HT_CAPTION, 0);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;

            string hit = HitTest(e.Location);
            string wasPressed = _pressedId;
            _pressedId = null;

            if (hit != null && hit == wasPressed) HandleAction(hit);
            WakeAnimation();
        }

        private void HandleAction(string id)
        {
            if (id == "win-close") { Close(); return; }
            if (id == "win-min") { WindowState = FormWindowState.Minimized; return; }
            if (id == "logo" || id == "side-miami")
            {
                if (_activeBranch != "miami") _heroFadeAlpha = 0.25f;
                _activeBranch = "miami";
                UpdatePlayButtonBounds();
                return;
            }
            if (id == "side-gta4" || id == "side-gta5")
            {
                string nextBranch = id == "side-gta4" ? "gta4" : "gta5";
                if (_activeBranch != nextBranch) _heroFadeAlpha = 0.25f;
                _activeBranch = nextBranch;
                UpdatePlayButtonBounds();
                return;
            }
            if (id == "serial")
            {
                try { Clipboard.SetText(SerialNumber); } catch { }
                _serialCopied = true;
                _serialTimer.Stop();
                _serialTimer.Start();
                ShowToast("Серійний номер скопійовано: " + SerialNumber);
                return;
            }
            if (id == "play")
            {
                OnPlayClick();
                return;
            }
            if (id == "footer-tg")
            {
                ShowToast("Відкриваємо Телеграм YukonRP");
                OpenUrl("https://t.me/yukonrp");
                return;
            }
            if (id == "footer-ds")
            {
                ShowToast("Відкриваємо Діскорд YukonRP");
                OpenUrl("https://discord.gg/yukonrp");
                return;
            }
            if (id == "footer-site")
            {
                ShowToast("Відкриваємо yukonrp.ua");
                OpenUrl("https://yukonrp.ua");
                return;
            }
            if (id.StartsWith("srv-"))
            {
                string newId = id.Substring(4);
                if (_selectedServerId != newId) _heroFadeAlpha = 0.35f;
                _selectedServerId = newId;
                UpdatePlayButtonBounds();
            }
        }

        private static void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }

        // ==================== ULTRA-FAST ZERO-ALLOCATION PRESENT ====================
        public Bitmap RenderSnapshot(string toastPreview = null)
        {
            string prevMsg = _toastMessage;
            float prevAlpha = _toastAlpha;
            if (toastPreview != null)
            {
                _toastMessage = toastPreview;
                _toastAlpha = 1f;
            }

            RenderToGraphics(_backGraphics);
            ApplyCornerSdfInPlace();

            var copy = new Bitmap(WinWidth, WinHeight, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(copy))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.DrawImageUnscaled(_backBitmap, 0, 0);
            }

            _toastMessage = prevMsg;
            _toastAlpha = prevAlpha;
            return copy;
        }

        private void RenderAndPresent()
        {
            RenderToGraphics(_backGraphics);
            ApplyCornerSdfInPlace();

            IntPtr screenDc = GetDC(IntPtr.Zero);
            try
            {
                var size = new SIZE { cx = WinWidth, cy = WinHeight };
                var srcPt = new POINT { x = 0, y = 0 };
                var dstPt = new POINT { x = Left, y = Top };
                var blend = new BLENDFUNCTION
                {
                    BlendOp = AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = AC_SRC_ALPHA
                };

                UpdateLayeredWindow(Handle, screenDc, ref dstPt, ref size, _memDc, ref srcPt, 0, ref blend, ULW_ALPHA);
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        private void ApplyCornerSdfInPlace()
        {
            // Directly touches ONLY the 4 tiny 18x18 corners in the DIBSection (< 0.05 ms, 0 bytes allocated!)
            int stride = WinWidth * 4;
            for (int y = 0; y < CornerBox; y++)
            {
                for (int x = 0; x < CornerBox; x++)
                {
                    float m = _cornerMask[x, y];
                    if (m >= 0.999f) continue;

                    ScaleDibPixel(_dibBits, stride, x, y, m);
                    ScaleDibPixel(_dibBits, stride, WinWidth - 1 - x, y, m);
                    ScaleDibPixel(_dibBits, stride, x, WinHeight - 1 - y, m);
                    ScaleDibPixel(_dibBits, stride, WinWidth - 1 - x, WinHeight - 1 - y, m);
                }
            }
        }

        private static void ScaleDibPixel(IntPtr basePtr, int stride, int x, int y, float m)
        {
            int offset = y * stride + x * 4;
            if (m <= 0.001f)
            {
                Marshal.WriteInt32(basePtr, offset, 0);
                return;
            }
            int px = Marshal.ReadInt32(basePtr, offset);
            int b = (int)((px & 0xFF) * m);
            int g = (int)(((px >> 8) & 0xFF) * m);
            int r = (int)(((px >> 16) & 0xFF) * m);
            int a = (int)(((px >> 24) & 0xFF) * m);
            Marshal.WriteInt32(basePtr, offset, b | (g << 8) | (r << 16) | (a << 24));
        }

        // ==================== FAST 1:1 PArgb UI DRAWING ====================
        private void RenderToGraphics(Graphics g)
        {
            // 1. Instant single blit of pre-baked static background (sidebar + bg_miami + nav capsule + online pill)
            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImageUnscaled(_staticBg, 0, 0);
            g.CompositingMode = CompositingMode.SourceOver;

            // 2. Sidebar interactive elements
            DrawSidebar(g);

            // 3. Top-right Window Controls
            float minT = GetHover("win-min");
            DrawAlpha(g, "win_min_idle", _rcWinMin.X, _rcWinMin.Y, 1f - minT);
            DrawAlpha(g, "win_min_hover", _rcWinMin.X, _rcWinMin.Y, minT);

            float closeT = GetHover("win-close");
            DrawAlpha(g, "win_close_idle", _rcWinClose.X, _rcWinClose.Y, 1f - closeT);
            DrawAlpha(g, "win_close_hover", _rcWinClose.X, _rcWinClose.Y, closeT);

            // 4. Top Live Online Pill + Dynamic Process/Progress Pill
            DrawOnlinePill(g);
            DrawStatusPill(g);

            // 5. Left Hero Block + Primary Button
            DrawHero(g);

            // 6. Right Matte Server List Panel
            if (_serversPanelAlpha > 0.01f)
            {
                DrawServerList(g, _serversPanelAlpha);
            }

            // 7. Footer Social Buttons
            DrawFooter(g);

            // 8. Toast Notification — centered at bottom
            if (_toastAlpha > 0.01f && !string.IsNullOrEmpty(_toastMessage))
            {
                DrawToast(g);
            }
        }

        private static GraphicsPath CreateRoundedRect(int x, int y, int w, int h, int radius)
        {
            var gp = new GraphicsPath();
            int d = radius * 2;
            gp.AddArc(x, y, d, d, 180, 90);
            gp.AddArc(x + w - d, y, d, d, 270, 90);
            gp.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            gp.AddArc(x, y + h - d, d, d, 90, 90);
            gp.CloseFigure();
            return gp;
        }

        private void DrawOnlinePill(Graphics g)
        {
            // Motivation: Align pill_online's solid body (132x48 inside 164x80 PNG at offset x=16, y=12)
            // pixel-exact to [px..px+pw] x [py..py+ph] so text, icon_users, and live dot sit dead-center.
            const int px = 114;
            const int py = 28;
            const int pw = 132;
            const int ph = 48;

            var oldSmooth = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            var pillBmp = GetAsset("pill_online");
            if (pillBmp != null)
            {
                g.DrawImageUnscaled(pillBmp, px - 16, py - 12);
            }
            else
            {
                using (var path = CreateRoundedRect(px, py, pw, ph, 24))
                using (var fill = new SolidBrush(Color.FromArgb(232, 18, 20, 28)))
                using (var border = new Pen(Color.FromArgb(40, 255, 255, 255), 1f))
                {
                    g.FillPath(fill, path);
                    g.DrawPath(border, path);
                }
            }

            // Subtle live status dot aligned with the top label inside the right margin
            Color dotCol = !_onlineQueryDone ? Color.FromArgb(250, 204, 21) : (_testServerOnline ? Color.FromArgb(52, 211, 153) : Color.FromArgb(148, 163, 184));
            using (var dotBrush = new SolidBrush(dotCol))
                g.FillEllipse(dotBrush, px + pw - 22, py + 11, 6, 6);

            using (var fmt = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Near, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                using (var lblBrush = new SolidBrush(Color.FromArgb(162, 170, 188)))
                    g.DrawString("Зараз грають:", _fontSmallMuted, lblBrush, new RectangleF(px + 18, py + 7, pw - 42, 15), fmt);

                string onlineTxt = !_onlineQueryDone ? "..." : (_testServerOnline ? (_onlinePlayers + "/" + _maxPlayers) : "Offline");
                // icon_users visual center is at y=6.75 inside 14x14 -> py+25 aligns dead-center with 11.2pt bold text at py+22
                DrawFast(g, "icon_users", px + 18, py + 25);
                using (var valBrush = new SolidBrush(Color.White))
                    g.DrawString(onlineTxt, _fontPillValue, valBrush, new RectangleF(px + 37, py + 22, pw - 48, 20), fmt);
            }

            g.SmoothingMode = oldSmooth;
        }

        private void DrawStatusPill(Graphics g)
        {
            // Motivation: Center the status pill horizontally in the main content area [SidebarWidth..WinWidth]
            // and align pill_status's solid body (228x48 inside 260x80 PNG at offset x=16, y=12) pixel-exact.
            const int sw = 228;
            const int sh = 48;
            const int sx = SidebarWidth + (WinWidth - SidebarWidth - sw) / 2;
            const int sy = 28;

            var oldSmooth = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            var pillBmp = GetAsset("pill_status");
            if (pillBmp != null)
            {
                g.DrawImageUnscaled(pillBmp, sx - 16, sy - 12);
            }
            else
            {
                using (var path = CreateRoundedRect(sx, sy, sw, sh, 24))
                using (var fill = new SolidBrush(Color.FromArgb(232, 18, 20, 28)))
                using (var border = new Pen(Color.FromArgb(42, 255, 255, 255), 1f))
                {
                    g.FillPath(fill, path);
                    g.DrawPath(border, path);
                }
            }

            // Smooth clipped progress bar along the bottom edge ONLY while actively checking/downloading
            if (_isBusy && _liveProgress01 > 0.005f)
            {
                using (var clipPath = CreateRoundedRect(sx, sy, sw, sh, 24))
                {
                    var state = g.Save();
                    g.SetClip(clipPath);
                    int barW = Math.Max(8, (int)(sw * Math.Min(1f, _liveProgress01)));
                    using (var barBrush = new LinearGradientBrush(
                        new Rectangle(sx, sy + sh - 3, sw, 3),
                        Color.FromArgb(124, 107, 242),
                        Color.FromArgb(192, 132, 252),
                        LinearGradientMode.Horizontal))
                    {
                        g.FillRectangle(barBrush, sx, sy + sh - 3, barW, 3);
                    }
                    g.Restore(state);
                }
            }

            // Left cloud icon centered vertically in the 48px pill body
            DrawFast(g, "icon_cloud_dl", sx + 18, sy + 17);

            // Split "Title|Subtitle" cleanly so text always stays concise and never overflows
            string raw = _liveStatusText ?? "Клієнт готовий|Усі файли актуальні";
            string title = raw;
            string subtitle = string.Empty;
            int sep = raw.IndexOf('|');
            if (sep >= 0)
            {
                title = raw.Substring(0, sep).Trim();
                subtitle = raw.Substring(sep + 1).Trim();
            }
            else if (_isBusy && _liveProgress01 > 0.01f)
            {
                subtitle = string.Format("{0}%", (int)(_liveProgress01 * 100f));
            }

            const int textX = sx + 42;
            const int textW = sw - 78;
            using (var fmt = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Near, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                if (string.IsNullOrEmpty(subtitle))
                {
                    fmt.LineAlignment = StringAlignment.Center;
                    using (var titleBrush = new SolidBrush(Color.FromArgb(244, 246, 255)))
                        g.DrawString(title, _fontStatus, titleBrush, new RectangleF(textX, sy, textW, sh), fmt);
                }
                else
                {
                    using (var titleBrush = new SolidBrush(Color.FromArgb(244, 246, 255)))
                        g.DrawString(title, _fontStatus, titleBrush, new RectangleF(textX, sy + 8, textW, 17), fmt);
                    using (var subBrush = new SolidBrush(Color.FromArgb(156, 164, 184)))
                        g.DrawString(subtitle, _fontSmallMuted, subBrush, new RectangleF(textX, sy + 26, textW, 15), fmt);
                }
            }

            // Right status indicator: centered at y = sy + 24 (icon_check_emerald visual center is y=10 -> sy+14)
            if (_isBusy || _isConnecting)
            {
                var spinBmp = GetAsset("spinner_arc");
                if (spinBmp != null)
                {
                    var state = g.Save();
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.TranslateTransform(sx + sw - 24, sy + 24);
                    g.RotateTransform(_spinnerAngle);
                    g.DrawImageUnscaled(spinBmp, -spinBmp.Width / 2, -spinBmp.Height / 2);
                    g.Restore(state);
                }
            }
            else if (_statusKey == "error")
            {
                using (var errBrush = new SolidBrush(Color.FromArgb(248, 113, 113)))
                    g.FillEllipse(errBrush, sx + sw - 28, sy + 20, 8, 8);
            }
            else
            {
                DrawFast(g, "icon_check_emerald", sx + sw - 34, sy + 14);
            }

            g.SmoothingMode = oldSmooth;
        }

        private void DrawSidebar(Graphics g)
        {
            // Top Logo YR (64x64 logical)
            float logoT = GetHover("logo");
            int logoPress = _pressedId == "logo" ? 1 : 0;
            DrawAlpha(g, "logo_yr", _rcLogo.X - 8, _rcLogo.Y - 8 + logoPress, 1f - logoT);
            DrawAlpha(g, "logo_yr_hover", _rcLogo.X - 8, _rcLogo.Y - 8 + logoPress, logoT);

            // Branch 1: YukonRP Servers (YR emblem)
            if (_activeBranch == "miami")
            {
                DrawFast(g, "ui_side_miami_active", _rcSideMiami.X, _rcSideMiami.Y);
            }
            else
            {
                float t = GetHover("side-miami");
                DrawAlpha(g, "ui_side_miami_idle", _rcSideMiami.X, _rcSideMiami.Y, 1f - t);
                DrawAlpha(g, "ui_side_miami_hover", _rcSideMiami.X, _rcSideMiami.Y, t);
            }

            // Branch 2: GTA IV
            if (_activeBranch == "gta4")
            {
                DrawFast(g, "ui_side_gta4_active", _rcSideGta4.X, _rcSideGta4.Y);
            }
            else
            {
                float t = GetHover("side-gta4");
                DrawAlpha(g, "ui_side_gta4_idle", _rcSideGta4.X, _rcSideGta4.Y, 1f - t);
                DrawAlpha(g, "ui_side_gta4_hover", _rcSideGta4.X, _rcSideGta4.Y, t);
            }

            // Branch 3: GTA V
            if (_activeBranch == "gta5")
            {
                DrawFast(g, "ui_side_gta5_active", _rcSideGta5.X, _rcSideGta5.Y);
            }
            else
            {
                float t = GetHover("side-gta5");
                DrawAlpha(g, "ui_side_gta5_idle", _rcSideGta5.X, _rcSideGta5.Y, 1f - t);
                DrawAlpha(g, "ui_side_gta5_hover", _rcSideGta5.X, _rcSideGta5.Y, t);
            }

            // Bottom Serial Copy Button
            float serialT = GetHover("serial");
            int pressOff = _pressedId == "serial" ? 1 : 0;
            if (_serialCopied)
            {
                DrawFast(g, "side_serial_copied_bg", _rcSerial.X, _rcSerial.Y + pressOff);
                DrawFast(g, "icon_check_emerald", _rcSerial.X + 10, _rcSerial.Y + 10 + pressOff);
            }
            else
            {
                DrawAlpha(g, "side_serial_bg", _rcSerial.X, _rcSerial.Y + pressOff, 1f - serialT);
                DrawAlpha(g, "side_serial_hover_bg", _rcSerial.X, _rcSerial.Y + pressOff, serialT);
                DrawAlpha(g, "icon_copy_idle", _rcSerial.X + 11, _rcSerial.Y + 11 + pressOff, 1f - serialT);
                DrawAlpha(g, "icon_copy_hover", _rcSerial.X + 11, _rcSerial.Y + 11 + pressOff, serialT);
            }
        }

        private void DrawHero(Graphics g)
        {
            string heroKey = _activeBranch == "miami" ? _selectedServerId : _activeBranch;
            DrawAlpha(g, "ui_hero_" + heroKey, 114 - 36, 194 - 32, _heroFadeAlpha);

            int bx = _rcPlayBtn.X - 56;
            int by = _rcPlayBtn.Y - 56;
            float playT = GetHover("play");

            if (_activeBranch == "miami" && CurrentServer.Open)
            {
                if (_isGameRunning)
                {
                    // Motivation: Render the pre-baked 2x HiDPI "У ГРІ" emerald-glow button matching
                    // ui_btn_play_normal and ui_btn_closed identically in shadow, typography, and polish.
                    DrawFast(g, "ui_btn_play_running", bx, by);
                }
                else if (_isConnecting)
                {
                    DrawFast(g, "ui_btn_play_connecting", bx, by);
                }
                else
                {
                    int pressOff = _pressedId == "play" ? 1 : (int)Math.Round(-playT);
                    DrawAlpha(g, "ui_btn_play_normal", bx, by + pressOff, 1f - playT);
                    DrawAlpha(g, "ui_btn_play_hover", bx, by + pressOff, playT);
                }
            }
            else if (_activeBranch == "miami")
            {
                DrawFast(g, "ui_btn_closed", bx, by);
            }
            else
            {
                DrawFast(g, "ui_btn_dev", bx, by);
            }
        }

        private void DrawServerList(Graphics g, float alpha)
        {
            DrawAlpha(g, "ui_servers_panel", 825 - 68, 182 - 68, alpha);

            for (int i = 0; i < _servers.Length; i++)
            {
                var s = _servers[i];
                var rc = _rcServers[i];
                if (s.Id == _selectedServerId)
                {
                    DrawAlpha(g, "ui_srv_" + s.Id + "_active", rc.X, rc.Y, alpha);
                }
                else
                {
                    float t = GetHover("srv-" + s.Id);
                    DrawAlpha(g, "ui_srv_" + s.Id + "_idle", rc.X, rc.Y, alpha * (1f - t));
                    DrawAlpha(g, "ui_srv_" + s.Id + "_hover", rc.X, rc.Y, alpha * t);
                }

                // Draw live MTA online count on the right side of the open TEST server row
                if (s.Open)
                {
                    string srvOnline = !_onlineQueryDone ? "..." : (_testServerOnline ? (_onlinePlayers + "/" + _maxPlayers) : "Offline");
                    int a = (int)(alpha * 225);
                    using (var b = new SolidBrush(Color.FromArgb(a, _testServerOnline ? 215 : 150, _testServerOnline ? 225 : 160, _testServerOnline ? 245 : 180)))
                    using (var fmt = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
                    {
                        g.DrawString(srvOnline, _fontSmallMuted, b, new RectangleF(rc.X + 160, rc.Y, rc.Width - 172, rc.Height), fmt);
                    }
                }
            }
        }

        private void DrawFooter(Graphics g)
        {
            DrawFooterBtn(g, _rcFooterTg, "footer-tg", "footer_tg_normal", "footer_tg_hover");
            DrawFooterBtn(g, _rcFooterDs, "footer-ds", "footer_ds_normal", "footer_ds_hover");
            DrawFooterBtn(g, _rcFooterSite, "footer-site", "footer_site_normal", "footer_site_hover");
        }

        private void DrawFooterBtn(Graphics g, Rectangle rc, string id, string normalPng, string hoverPng)
        {
            float t = GetHover(id);
            int liftY = (int)Math.Round(-t * 1.5f) + (_pressedId == id ? 1 : 0);
            DrawAlpha(g, normalPng, rc.X - 28, rc.Y - 24 + liftY, 1f - t);
            DrawAlpha(g, hoverPng, rc.X - 28, rc.Y - 24 + liftY, t);
        }

        private void DrawToast(Graphics g)
        {
            const int toastW = 360;
            const int toastH = 40;
            int slideY = (int)Math.Round((1f - _toastAlpha) * 10f);
            int toastX = SidebarWidth + (WinWidth - SidebarWidth - toastW) / 2;
            int toastY = WinHeight - toastH - 24 + slideY;

            DrawAlpha(g, "toast_bg", toastX - 40, toastY - 36, _toastAlpha);

            int textAlpha = (int)(_toastAlpha * 255);
            using (var brush = new SolidBrush(Color.FromArgb(textAlpha, 255, 255, 255)))
            {
                g.DrawString(_toastMessage, _fontToast, brush, new RectangleF(toastX + 12, toastY, toastW - 24, toastH), _toastFormat);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_syncCts != null) { try { _syncCts.Cancel(); _syncCts.Dispose(); } catch { } }
                _animTimer.Dispose();
                _onlineTimer.Dispose();
                _gameWatchTimer.Dispose();
                _serialTimer.Dispose();
                _gameDiagnostics.Dispose();
                _toolTip.Dispose();
                _fontToast.Dispose();
                _fontSmallMuted.Dispose();
                _fontPillValue.Dispose();
                _fontStatus.Dispose();
                _privateFonts.Dispose();
                _alphaAttr.Dispose();
                _toastFormat.Dispose();

                if (_backGraphics != null) _backGraphics.Dispose();
                if (_backBitmap != null) _backBitmap.Dispose();
                if (_staticBg != null) _staticBg.Dispose();
                foreach (var bmp in _assets.Values) bmp.Dispose();
                _assets.Clear();

                if (_memDc != IntPtr.Zero)
                {
                    if (_dibBitmap != IntPtr.Zero)
                    {
                        SelectObject(_memDc, _oldBitmap);
                        DeleteObject(_dibBitmap);
                    }
                    DeleteDC(_memDc);
                    _memDc = IntPtr.Zero;
                }
            }
            base.Dispose(disposing);
        }
    }
}
