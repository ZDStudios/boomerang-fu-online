using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

namespace BFSetup
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }

    internal sealed class MainForm : Form
    {
        private const string DefaultServer = "zdstudios37.duckdns.org:2846";
        private static readonly Color Teal = Color.FromArgb(46, 138, 145);
        private static readonly Color Ink = Color.FromArgb(74, 30, 74);
        private static readonly Color Cream = Color.FromArgb(250, 246, 239);

        private readonly ListBox _list = new ListBox();
        private readonly TextBox _server = new TextBox();
        private readonly Button _install = new Button(), _uninstall = new Button(), _browse = new Button(), _rescan = new Button();
        private readonly TextBox _log = new TextBox();
        private readonly Label _status = new Label();

        public MainForm()
        {
            Text = "Boomerang Fu Online Setup";
            ClientSize = new Size(620, 640);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false;
            BackColor = Cream; Font = new Font("Segoe UI", 10f);

            var header = new Panel { Dock = DockStyle.Top, Height = 104, BackColor = Teal };
            header.Controls.Add(new Label { Text = "Boomerang Fu Online", ForeColor = Color.White, Font = new Font("Segoe UI Black", 22f), AutoSize = true, Left = 24, Top = 16 });
            header.Controls.Add(new Label { Text = "Play with friends over the internet. This installs the mod in one click.", ForeColor = Color.FromArgb(230, 250, 250), AutoSize = true, Left = 27, Top = 66 });
            Controls.Add(header);

            Controls.Add(Lbl("Your game was found here (pick one):", 24, 120));
            _list.SetBounds(24, 146, 572, 96); _list.IntegralHeight = false; _list.BorderStyle = BorderStyle.FixedSingle;
            Controls.Add(_list);
            Style(_browse, "Browse...", 24, 248, 110, 32); _browse.Click += (s, e) => BrowseClicked();
            Style(_rescan, "Scan again", 142, 248, 110, 32); _rescan.Click += (s, e) => Scan();
            Controls.Add(_browse); Controls.Add(_rescan);

            Controls.Add(Lbl("Default server (you can change it later in the game):", 24, 296));
            _server.SetBounds(24, 322, 572, 28); _server.Text = DefaultServer; Controls.Add(_server);

            _install.SetBounds(24, 366, 572, 54);
            _install.Text = "Install"; _install.Font = new Font("Segoe UI Black", 16f); _install.FlatStyle = FlatStyle.Flat;
            _install.BackColor = Teal; _install.ForeColor = Color.White; _install.FlatAppearance.BorderSize = 0; _install.Cursor = Cursors.Hand;
            _install.Click += (s, e) => DoInstall();
            Controls.Add(_install);

            _status.SetBounds(24, 428, 572, 24); _status.ForeColor = Ink; _status.Font = new Font("Segoe UI", 10f, FontStyle.Bold); Controls.Add(_status);

            _log.SetBounds(24, 456, 572, 128); _log.Multiline = true; _log.ReadOnly = true; _log.ScrollBars = ScrollBars.Vertical; _log.BackColor = Color.White;
            Controls.Add(_log);

            Style(_uninstall, "Uninstall", 24, 594, 110, 32); _uninstall.Click += (s, e) => DoUninstall();
            Controls.Add(_uninstall);
            var ver = Lbl("v" + Assembly.GetExecutingAssembly().GetName().Version.ToString(3), 520, 600); ver.ForeColor = Color.Gray; Controls.Add(ver);

            Shown += (s, e) => Scan();
        }

        private static Label Lbl(string t, int x, int y) { return new Label { Text = t, Left = x, Top = y, AutoSize = true, ForeColor = Ink }; }
        private static void Style(Button b, string t, int x, int y, int w, int h)
        {
            b.Text = t; b.SetBounds(x, y, w, h); b.FlatStyle = FlatStyle.Flat; b.BackColor = Color.White; b.ForeColor = Ink;
            b.FlatAppearance.BorderColor = Color.FromArgb(200, 190, 205); b.Cursor = Cursors.Hand;
        }

        private void Log(string line)
        {
            if (InvokeRequired) { BeginInvoke(new Action<string>(Log), line); return; }
            _log.AppendText(line + Environment.NewLine);
        }

        private void SetStatus(string t, bool error = false)
        {
            if (InvokeRequired) { BeginInvoke(new Action<string, bool>(SetStatus), t, error); return; }
            _status.Text = t; _status.ForeColor = error ? Color.FromArgb(160, 30, 40) : Ink;
        }

        // ------------------------------------------------------------ finding the game

        private void Scan()
        {
            _list.Items.Clear(); _install.Enabled = _uninstall.Enabled = false;
            SetStatus("Looking for Boomerang Fu...");
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var found = Finder.FindAll(Log);
                BeginInvoke(new Action(() =>
                {
                    foreach (var f in found) _list.Items.Add(f);
                    if (_list.Items.Count > 0) { _list.SelectedIndex = 0; SetStatus(found.Count == 1 ? "Found your game. Ready to install." : "Found " + found.Count + " installs. Pick one."); }
                    else SetStatus("Couldn't find the game automatically. Click Browse and pick its folder.", true);
                    _install.Enabled = _uninstall.Enabled = _list.Items.Count > 0;
                }));
            });
        }

        private void BrowseClicked()
        {
            using (var d = new FolderBrowserDialog { Description = "Pick the folder that contains \"Boomerang Fu.exe\"", ShowNewFolderButton = false })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                if (!Finder.IsGameFolder(d.SelectedPath)) { MessageBox.Show(this, "That folder doesn't contain Boomerang Fu.exe and Boomerang Fu_Data.", "Not the game folder", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                if (!_list.Items.Contains(d.SelectedPath)) _list.Items.Add(d.SelectedPath);
                _list.SelectedItem = d.SelectedPath; _install.Enabled = _uninstall.Enabled = true;
                SetStatus("Ready to install.");
            }
        }

        private string Target()
        {
            var t = _list.SelectedItem as string;
            if (t == null) { SetStatus("Pick your game folder first.", true); return null; }
            if (Process.GetProcessesByName("Boomerang Fu").Length > 0)
            {
                MessageBox.Show(this, "Boomerang Fu is running. Close it, then press the button again.", "Close the game first", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return null;
            }
            return t;
        }

        // ------------------------------------------------------------ install / uninstall

        private void DoInstall()
        {
            var dir = Target(); if (dir == null) return;
            try
            {
                _install.Enabled = false; Log("Installing into " + dir);
                if (!Directory.Exists(Path.Combine(dir, "MonoBleedingEdge")))
                    if (MessageBox.Show(this, "This copy of the game doesn't look like the normal PC (Mono) version, so the mod may not load. Install anyway?", "Unusual game version", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) { _install.Enabled = true; return; }

                int n = 0;
                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"))
                using (var zip = new ZipArchive(s, ZipArchiveMode.Read))
                    foreach (var e in zip.Entries)
                    {
                        if (string.IsNullOrEmpty(e.Name) || e.FullName.EndsWith("/") || e.FullName.EndsWith("\\")) continue;   // directory entry
                        var dest = Path.GetFullPath(Path.Combine(dir, e.FullName.Replace('/', '\\')));
                        if (!dest.StartsWith(dir, StringComparison.OrdinalIgnoreCase)) continue;   // never write outside the game folder
                        Directory.CreateDirectory(Path.GetDirectoryName(dest));
                        using (var o = File.Create(dest)) using (var i = e.Open()) i.CopyTo(o);
                        n++;
                    }
                Log("Copied " + n + " files.");

                var cfgDir = Path.Combine(dir, "BepInEx", "config"); Directory.CreateDirectory(cfgDir);
                var cfg = Path.Combine(cfgDir, "com.bfonline.relay.cfg");
                var server = _server.Text.Trim();
                if (!File.Exists(cfg) && server.Length > 0)
                {
                    File.WriteAllText(cfg, "[Network]\r\n\r\nServer = " + server + "\r\n");
                    Log("Wrote default server: " + server);
                }
                else Log(File.Exists(cfg) ? "Kept your existing settings." : "No server set; you can type one in the game.");

                SetStatus("Installed!  Launch the game, then Start > Online Multiplayer.");
                MessageBox.Show(this, "All done!\r\n\r\nStart Boomerang Fu as usual. On the main menu press Start, then choose Online Multiplayer.\r\nYou'll need the server PIN from whoever runs your server.", "Installed", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (UnauthorizedAccessException)
            {
                SetStatus("Windows blocked writing there.", true);
                Log("Permission denied. Right-click this setup and choose \"Run as administrator\", then try again.");
            }
            catch (Exception ex) { SetStatus("Install failed: " + ex.Message, true); Log(ex.ToString()); }
            finally { _install.Enabled = _list.Items.Count > 0; }
        }

        private void DoUninstall()
        {
            var dir = Target(); if (dir == null) return;
            if (MessageBox.Show(this, "Remove the mod (and BepInEx) from this game?\r\n" + dir, "Uninstall", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            try
            {
                foreach (var f in new[] { "winhttp.dll", "doorstop_config.ini", ".doorstop_version", "changelog.txt" }) { var p = Path.Combine(dir, f); if (File.Exists(p)) File.Delete(p); }
                var bep = Path.Combine(dir, "BepInEx");
                foreach (var sub in new[] { "core", Path.Combine("plugins", "BoomerangFuOnline") }) { var p = Path.Combine(bep, sub); if (Directory.Exists(p)) Directory.Delete(p, true); }
                var cfg = Path.Combine(bep, "config", "com.bfonline.relay.cfg"); if (File.Exists(cfg)) File.Delete(cfg);
                foreach (var f in new[] { "LogOutput.log", "ui-dump.txt" }) { var p = Path.Combine(bep, f); if (File.Exists(p)) File.Delete(p); }
                // Remove BepInEx entirely if all that is left is stuff it generates itself (cache, logs, its default config).
                if (Directory.Exists(bep))
                {
                    bool onlyGenerated = Directory.GetFiles(bep, "*", SearchOption.AllDirectories).All(f =>
                    {
                        var rel = f.Substring(bep.Length).TrimStart('\\');
                        return rel.StartsWith("cache\\", StringComparison.OrdinalIgnoreCase) || rel.IndexOf(".log", StringComparison.OrdinalIgnoreCase) >= 0
                            || rel.Equals("config\\BepInEx.cfg", StringComparison.OrdinalIgnoreCase);
                    });
                    if (onlyGenerated) Directory.Delete(bep, true);
                    else Log("Kept BepInEx\\ because it contains other mods.");
                }
                Log("Removed."); SetStatus("Uninstalled. The game is back to normal.");
            }
            catch (Exception ex) { SetStatus("Uninstall failed: " + ex.Message, true); Log(ex.ToString()); }
        }
    }
}
