using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace YukonRPSetup
{
    static class SetupProgram
    {
        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new SetupForm());
        }
    }

    sealed class SetupForm : Form
    {
        private readonly TextBox _pathBox;
        private readonly Button _browseBtn;
        private readonly CheckBox _desktopShortcut;
        private readonly CheckBox _launchAfter;
        private readonly ProgressBar _progress;
        private readonly Label _statusLabel;
        private readonly Button _installBtn;

        public SetupForm()
        {
            Text = "Встановлення YukonRP Launcher";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(480, 270);
            BackColor = Color.FromArgb(18, 19, 26);
            ForeColor = Color.FromArgb(240, 244, 255);
            Font = new Font("Segoe UI", 9.5f);

            var title = new Label
            {
                Text = "YukonRP Launcher — Встановлення",
                Font = new Font("Segoe UI", 14f, FontStyle.Bold),
                ForeColor = Color.White,
                Location = new Point(22, 18),
                AutoSize = true
            };
            Controls.Add(title);

            var sub = new Label
            {
                Text = "Папка встановлення (тут також створиться папка Yukon для гри):",
                ForeColor = Color.FromArgb(170, 180, 200),
                Location = new Point(22, 54),
                AutoSize = true
            };
            Controls.Add(sub);

            string defaultDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "YukonRPLauncher");

            _pathBox = new TextBox
            {
                Text = defaultDir,
                Location = new Point(22, 78),
                Size = new Size(344, 26),
                BackColor = Color.FromArgb(28, 30, 42),
                ForeColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };
            Controls.Add(_pathBox);

            _browseBtn = new Button
            {
                Text = "Огляд...",
                Location = new Point(374, 77),
                Size = new Size(84, 26),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(40, 43, 58),
                ForeColor = Color.White
            };
            _browseBtn.FlatAppearance.BorderSize = 0;
            _browseBtn.Click += (s, e) =>
            {
                using (var dlg = new FolderBrowserDialog { SelectedPath = _pathBox.Text })
                {
                    if (dlg.ShowDialog(this) == DialogResult.OK)
                        _pathBox.Text = dlg.SelectedPath;
                }
            };
            Controls.Add(_browseBtn);

            _desktopShortcut = new CheckBox
            {
                Text = "Створити ярлик на робочому столі",
                Checked = true,
                Location = new Point(22, 118),
                AutoSize = true,
                ForeColor = Color.FromArgb(220, 226, 240)
            };
            Controls.Add(_desktopShortcut);

            _launchAfter = new CheckBox
            {
                Text = "Запустити YukonRP Launcher після встановлення",
                Checked = true,
                Location = new Point(22, 144),
                AutoSize = true,
                ForeColor = Color.FromArgb(220, 226, 240)
            };
            Controls.Add(_launchAfter);

            _progress = new ProgressBar
            {
                Location = new Point(22, 180),
                Size = new Size(436, 16),
                Style = ProgressBarStyle.Continuous
            };
            Controls.Add(_progress);

            _statusLabel = new Label
            {
                Text = "Готово до встановлення.",
                Location = new Point(22, 204),
                Size = new Size(290, 22),
                ForeColor = Color.FromArgb(165, 175, 195)
            };
            Controls.Add(_statusLabel);

            _installBtn = new Button
            {
                Text = "Встановити",
                Location = new Point(332, 212),
                Size = new Size(126, 36),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(124, 107, 242),
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 10f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            _installBtn.FlatAppearance.BorderSize = 0;
            _installBtn.Click += OnInstallClick;
            Controls.Add(_installBtn);
        }

        private async void OnInstallClick(object sender, EventArgs e)
        {
            string targetDir = _pathBox.Text.Trim();
            if (string.IsNullOrEmpty(targetDir)) return;

            _installBtn.Enabled = false;
            _browseBtn.Enabled = false;
            _pathBox.Enabled = false;
            _statusLabel.Text = "Розпаковка файлів лаунчера...";

            try
            {
                await Task.Run(() => ExtractPayload(targetDir));
                string exePath = Path.Combine(targetDir, "YukonRPLauncher.exe");
                string icoPath = Path.Combine(targetDir, "launcher.ico");

                if (_desktopShortcut.Checked)
                {
                    string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                    CreateShortcut(Path.Combine(desktop, "YukonRP Launcher.lnk"), exePath, targetDir, icoPath);
                }

                string startMenu = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                    "YukonRP Launcher");
                Directory.CreateDirectory(startMenu);
                CreateShortcut(Path.Combine(startMenu, "YukonRP Launcher.lnk"), exePath, targetDir, icoPath);

                _progress.Value = 100;
                _statusLabel.Text = "Встановлення завершено!";

                if (_launchAfter.Checked && File.Exists(exePath))
                {
                    Process.Start(new ProcessStartInfo(exePath) { WorkingDirectory = targetDir, UseShellExecute = true });
                }
                Close();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Помилка встановлення:\n" + ex.Message, "YukonRP Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
                _installBtn.Enabled = true;
                _browseBtn.Enabled = true;
                _pathBox.Enabled = true;
            }
        }

        private void ExtractPayload(string targetDir)
        {
            Directory.CreateDirectory(targetDir);
            Directory.CreateDirectory(Path.Combine(targetDir, "Yukon"));

            var asm = Assembly.GetExecutingAssembly();
            using (Stream stream = asm.GetManifestResourceStream("launcher_payload.zip"))
            {
                if (stream == null)
                    throw new InvalidOperationException("Вбудований архів launcher_payload.zip не знайдено!");

                using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
                {
                    int total = Math.Max(1, archive.Entries.Count);
                    int idx = 0;
                    foreach (var entry in archive.Entries)
                    {
                        idx++;
                        if (string.IsNullOrEmpty(entry.Name)) continue;
                        string dest = Path.Combine(targetDir, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
                        string dir = Path.GetDirectoryName(dest);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        entry.ExtractToFile(dest, true);

                        int pct = Math.Min(98, (idx * 98) / total);
                        try { BeginInvoke((Action)(() => _progress.Value = pct)); } catch { }
                    }
                }
            }
        }

        private static void CreateShortcut(string lnkPath, string targetExe, string workDir, string iconPath)
        {
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                dynamic shell = Activator.CreateInstance(t);
                dynamic sc = shell.CreateShortcut(lnkPath);
                sc.TargetPath = targetExe;
                sc.WorkingDirectory = workDir;
                if (File.Exists(iconPath)) sc.IconLocation = iconPath;
                sc.Description = "YukonRP Launcher";
                sc.Save();
            }
            catch { }
        }
    }
}
