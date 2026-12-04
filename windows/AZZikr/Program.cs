using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace AZZikr
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            using (var mutex = new Mutex(true, "AZZikr.SingleInstance", out bool first))
            {
                if (!first) return;   // already running in the tray
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp(args.Contains("--startup")));
            }
        }
    }

    /// Lives in the system tray: listens for clicks, shows bubbles, opens settings on demand.
    sealed class TrayApp : ApplicationContext, ISettingsHost
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "AZ Zikr";
        const string UpdateUrl = "https://api.github.com/repos/mohseenjamall/az-zikr/releases/latest";
        const string ReleasesUrl = "https://github.com/mohseenjamall/az-zikr/releases/latest";

        readonly NotifyIcon tray;
        readonly MouseHook hook;
        readonly BubbleManager bubbles = new BubbleManager();
        readonly SynchronizationContext ui;
        readonly Random rnd = new Random();
        readonly System.Threading.Timer updateTimer;
        SettingsForm settingsForm;
        int clicks, seq;
        DateTime lastShown = DateTime.MinValue;
        string latestVersion;
        bool updatesOn;

        public Icon AppIcon { get; }

        public TrayApp(bool fromStartup)
        {
            ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            Store.Load();
            AppIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            var trayIconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tray.ico");

            tray = new NotifyIcon
            {
                Icon = File.Exists(trayIconPath) ? new Icon(trayIconPath, SystemInformation.SmallIconSize) : AppIcon,
                Text = "AZ Zikr",
                Visible = true,
                ContextMenuStrip = new ContextMenuStrip { RightToLeft = RightToLeft.Yes, ShowImageMargin = false }
            };
            tray.ContextMenuStrip.Opening += (s, e) => BuildMenu();
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) OpenSettings(); };
            BuildMenu();

            // The hook callback returns immediately; the bubble is drawn right after, on the UI thread.
            hook = new MouseHook(pt => ui.Post(_ => OnClick(pt), null));

            VerifyVersionComparison();
            updatesOn = Store.Settings.checkUpdates;

            // Check for updates at launch, then every 24h
            updateTimer = new System.Threading.Timer(_ => CheckForUpdates(), null, TimeSpan.Zero, TimeSpan.FromHours(24));

            if (Store.IsFirstRun && !fromStartup) OpenSettings();
        }

        // ---------- clicks ----------
        void OnClick(Point pt)
        {
            var s = Store.Settings;
            if (!s.enabled) return;
            clicks++;
            if (s.mode == "nth" && clicks % Math.Max(2, s.nth) != 0) return;
            if (s.mode == "sec" && (DateTime.UtcNow - lastShown).TotalSeconds < Math.Max(1, s.sec)) return;
            lastShown = DateTime.UtcNow;
            bubbles.Show(pt, NextZikr(), s);
            Store.Increment();
            settingsForm?.PushCount(Store.Count);
        }

        string NextZikr()
        {
            var list = Store.Settings.azkar.Where(z => z.on).Select(z => z.t).ToList();
            if (list.Count == 0) return "أستغفر الله";
            if (Store.Settings.order == "rand") return list[rnd.Next(list.Count)];
            return list[(seq++) % list.Count];
        }

        // ---------- ISettingsHost ----------
        public void SettingsChanged()
        {
            clicks = 0; lastShown = DateTime.MinValue;
            // check again only when the toggle is switched back on, not on every settings save
            if (Store.Settings.checkUpdates && !updatesOn) updateTimer.Change(TimeSpan.Zero, TimeSpan.FromHours(24));
            updatesOn = Store.Settings.checkUpdates;
        }

        public void TestBubble()
        {
            var p = Cursor.Position;
            bubbles.Show(new Point(p.X, p.Y - (int)(24 * Native.ScaleAt(p))), NextZikr(), Store.Settings);
        }

        public void ResetCount() => Store.ResetCount();

        public bool LaunchAtLogin
        {
            get
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k?.GetValue(RunName) != null;
            }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (value) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\" --startup");
                    else k.DeleteValue(RunName, false);
                }
            }
        }

        // ---------- tray ----------
        static string Arabic(int n) => string.Concat(n.ToString().Select(c => char.IsDigit(c) ? (char)('٠' + (c - '0')) : c));

        void BuildMenu()
        {
            var m = tray.ContextMenuStrip;
            m.Items.Clear();
            m.Items.Add(new ToolStripMenuItem("ذكرت الله النهارده: " + Arabic(Store.Count)) { Enabled = false });
            m.Items.Add(new ToolStripSeparator());

            // Update notice (right under header area)
            if (latestVersion != null && Store.Settings.checkUpdates) {
                var updateItem = new ToolStripMenuItem("فيه تحديث " + latestVersion, null, (s, e) => OpenReleasesPage());
                m.Items.Add(updateItem);
                m.Items.Add(new ToolStripSeparator());
            }

            m.Items.Add(Store.Settings.enabled ? "إيقاف مؤقت" : "تشغيل", null, (s, e) => ToggleEnabled());
            m.Items.Add("الإعدادات…", null, (s, e) => OpenSettings());
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("خروج", null, (s, e) => ExitThread());
        }

        // ---------- update check ----------
        void CheckForUpdates()
        {
            if (!Store.Settings.checkUpdates) return;

            try {
                using (var client = new WebClient()) {
                    client.Headers["User-Agent"] = "AZZikr";
                    var json = client.DownloadString(UpdateUrl);
                    // Simple JSON parsing for tag_name without extra dependencies
                    var tagName = ExtractTagName(json);
                    if (string.IsNullOrEmpty(tagName)) return;

                    var latest = tagName.StartsWith("v") ? tagName.Substring(1) : tagName;
                    var current = CurrentAppVersion();
                    if (IsVersionNewer(latest, current)) {
                        ui.Post(_ => {
                            latestVersion = latest;
                        }, null);
                    }
                }
            } catch (Exception ex) {
                // Log and ignore - never crash, never block UI
                System.Diagnostics.Debug.WriteLine("AZZikr: update check failed: " + ex.Message);
            }
        }

        string CurrentAppVersion() {
            try {
                var asm = Assembly.GetExecutingAssembly();
                var ver = asm.GetName().Version;
                return ver != null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "1.0.0";
            } catch {
                return "1.0.0";
            }
        }

        bool IsVersionNewer(string latest, string current) {
            var l = latest.Split('.');
            var c = current.Split('.');
            int maxLen = Math.Max(l.Length, c.Length);
            for (int i = 0; i < maxLen; i++) {
                int lv = i < l.Length && int.TryParse(l[i], out var v) ? v : 0;
                int cv = i < c.Length && int.TryParse(c[i], out v) ? v : 0;
                if (lv != cv) return lv > cv;
            }
            return false;
        }

        void VerifyVersionComparison() {
#if DEBUG
            var tests = new (string a, string b, bool expect)[] {
                ("1.0.10", "1.0.9", true),    // 1.0.10 > 1.0.9
                ("1.0.2", "1.0.2", false),    // equal = no notice
                ("1.0.2", "1.0.2.0", false),  // 1.0.2 == 1.0.2.0
                ("2.0.0", "1.9.9", true),     // major bump
                ("1.1.0", "1.0.9", true),     // minor bump
                ("1.0.0", "1.0.1", false),    // older
            };
            foreach (var t in tests) {
                var result = IsVersionNewer(t.a, t.b);
                System.Diagnostics.Debug.Assert(result == t.expect, $"Version check failed: {t.a} > {t.b} expected {t.expect} got {result}");
            }
            System.Diagnostics.Debug.WriteLine("AZZikr: version comparison self-check passed");
#endif
        }

        string ExtractTagName(string json) {
            // Minimal extraction for "tag_name":"v1.2.3"
            const string key = "\"tag_name\"";
            int idx = json.IndexOf(key);
            if (idx < 0) return null;
            idx = json.IndexOf(':', idx);
            if (idx < 0) return null;
            idx = json.IndexOf('"', idx + 1);
            if (idx < 0) return null;
            int end = json.IndexOf('"', idx + 1);
            if (end < 0) return null;
            return json.Substring(idx + 1, end - idx - 1);
        }

        void OpenReleasesPage() {
            try { Process.Start(new ProcessStartInfo(ReleasesUrl) { UseShellExecute = true }); } catch { }
        }

        void ToggleEnabled()
        {
            var s = Store.Settings;
            s.enabled = !s.enabled;
            Store.Save(s);
            SettingsChanged();
            settingsForm?.PushEnabled(s.enabled);
        }

        void OpenSettings()
        {
            if (settingsForm == null || settingsForm.IsDisposed)
            {
                settingsForm = new SettingsForm(this);
                settingsForm.FormClosed += (s, e) => { settingsForm = null; GC.Collect(); };
                settingsForm.Show();
            }
            if (settingsForm.WindowState == FormWindowState.Minimized) settingsForm.WindowState = FormWindowState.Normal;
            settingsForm.Activate();
        }

        protected override void ExitThreadCore()
        {
            updateTimer?.Dispose();
            hook.Dispose();
            tray.Visible = false;
            tray.Dispose();
            settingsForm?.Close();
            base.ExitThreadCore();
        }
    }
}
