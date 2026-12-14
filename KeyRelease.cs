using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyVersion("1.1.0.0")]
namespace KeyRelease
{
    internal static class Native
    {
        [StructLayout(LayoutKind.Sequential)] internal struct INPUT { internal uint type; internal UNION data; }
        [StructLayout(LayoutKind.Explicit)] internal struct UNION
        {
            [FieldOffset(0)] internal MOUSEINPUT mouse;
            [FieldOffset(0)] internal KEYBDINPUT keyboard;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct MOUSEINPUT
        {
            internal int x, y;
            internal uint mouseData, flags, time;
            internal UIntPtr extraInfo;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct KEYBDINPUT
        {
            internal ushort key, scan;
            internal uint flags, time;
            internal UIntPtr extraInfo;
        }
        [DllImport("user32.dll")] internal static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll", SetLastError = true)] internal static extern uint SendInput(uint count, INPUT[] inputs, int size);
        [DllImport("user32.dll")] internal static extern uint MapVirtualKey(uint code, uint type);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int GetKeyNameText(int param, StringBuilder text, int size);
        [DllImport("user32.dll")] internal static extern bool DestroyIcon(IntPtr icon);
        [DllImport("user32.dll")] internal static extern bool ReleaseCapture();
        [DllImport("user32.dll")] internal static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    }

    internal static class KeyCatalog
    {
        internal static readonly ushort[] Modifiers = { 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C };
        internal static readonly ushort[] All = BuildAll();
        private static readonly uint[] Scans = BuildScans();

        private static ushort[] BuildAll()
        {
            var keys = new List<ushort>();
            for (ushort key = 8; key < 255; key++)
            {
                // Generic modifiers duplicate the left/right keys; IME process and
                // Unicode packet values are transport events, not independent keys.
                if (key == 16 || key == 17 || key == 18 || key == 229 || key == 231) continue;
                if (Enum.IsDefined(typeof(Keys), (Keys)key)) keys.Add(key);
            }
            return keys.ToArray();
        }

        private static uint[] BuildScans()
        {
            var scans = new uint[256];
            foreach (ushort key in All)
            {
                scans[key] = Native.MapVirtualKey(key, 4);
                // Layouts can map navigation VKs to the numpad scan without E0.
                // These VKs name the separate extended navigation keys.
                if ((key >= 0x21 && key <= 0x28) || (key >= 0x2C && key <= 0x2E) ||
                    key == 0x6F || key == 0x90 || key == 0xA3 || key == 0xA5 ||
                    (key >= 0x5B && key <= 0x5D)) scans[key] |= 0xE000;
            }
            return scans;
        }

        internal static bool IsDown(ushort key) { return (Native.GetAsyncKeyState(key) & 0x8000) != 0; }

        internal static string Name(ushort key)
        {
            if (key >= 0x60 && key <= 0x69) return "小键盘 " + (key - 0x60);
            if (key == 0x6E) return "小键盘 .";
            string[] modifiers = { "左 Shift", "右 Shift", "左 Ctrl", "右 Ctrl", "左 Alt", "右 Alt", "左 Win", "右 Win" };
            for (int i = 0; i < Modifiers.Length; i++) if (key == Modifiers[i]) return modifiers[i];
            uint scan = Scans[key];
            var text = new StringBuilder(64);
            int param = (int)((scan & 255) << 16);
            if ((scan & 0xFF00) == 0xE000) param |= 1 << 24;
            return scan != 0 && Native.GetKeyNameText(param, text, text.Capacity) != 0 ? text.ToString() : ((Keys)key).ToString();
        }

        internal static Native.INPUT[] KeyUps(ushort[] keys)
        {
            var inputs = new Native.INPUT[keys.Length];
            for (int i = 0; i < inputs.Length; i++)
            {
                inputs[i].type = 1;
                inputs[i].data.keyboard.key = keys[i];
                inputs[i].data.keyboard.scan = (ushort)(Scans[keys[i]] & 255);
                inputs[i].data.keyboard.flags = 2u | ((Scans[keys[i]] & 0xFF00) == 0xE000 ? 1u : 0u);
            }
            return inputs;
        }
    }

    internal sealed class TimedKey
    {
        internal readonly ushort Key;
        internal readonly double Seconds;
        internal TimedKey(ushort key, double seconds) { Key = key; Seconds = seconds; }
    }

    internal sealed class KeyRule
    {
        internal readonly ushort Key;
        internal readonly int Seconds;
        internal KeyRule(ushort key, int seconds) { Key = key; Seconds = seconds; }
    }

    // Sampled logical state cannot identify the source or distinguish an intended
    // hold from a stuck key. Only the explicit timeout decides when to release it.
    internal sealed class HoldTracker
    {
        private readonly KeyRule[] rules;
        private readonly double[] started;
        internal HoldTracker(KeyRule[] monitoredKeys)
        {
            rules = monitoredKeys; started = new double[rules.Length]; Reset();
        }
        internal void Reset() { for (int i = 0; i < started.Length; i++) started[i] = double.NaN; }

        internal TimedKey[] Sample(double now, Func<ushort, bool> isDown)
        {
            List<TimedKey> due = null;
            for (int i = 0; i < rules.Length; i++)
            {
                if (!isDown(rules[i].Key)) { started[i] = double.NaN; continue; }
                if (double.IsNaN(started[i])) started[i] = now;
                double age = now - started[i];
                if (age < rules[i].Seconds) continue;
                if (due == null) due = new List<TimedKey>();
                due.Add(new TimedKey(rules[i].Key, age));
                // Reasserted keys get a fresh timeout rather than a release every tick.
                started[i] = double.NaN;
            }
            return due == null ? null : due.ToArray();
        }
    }

    internal sealed class ReleaseResult
    {
        internal string Summary;
        internal bool Success;
    }

    internal static class ReleaseEngine
    {
        internal static string DataPath { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KeyRelease"); } }

        private static string HeldNames(ushort[] keys)
        {
            var names = new List<string>();
            foreach (ushort key in keys) if (KeyCatalog.IsDown(key)) names.Add(KeyCatalog.Name(key));
            return names.Count == 0 ? "无" : string.Join("、", names.ToArray());
        }

        internal static ReleaseResult Manual(string source)
        {
            var keys = new List<ushort>(KeyCatalog.Modifiers);
            foreach (ushort key in KeyCatalog.All)
                if (KeyCatalog.IsDown(key) && !keys.Contains(key)) keys.Add(key);
            return Release(source, keys.ToArray(), "手动释放");
        }

        internal static ReleaseResult Release(string source, ushort[] keys, string detail)
        {
            string before = HeldNames(keys);
            var inputs = KeyCatalog.KeyUps(keys);
            uint sent = Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(Native.INPUT)));
            int error = sent == inputs.Length ? 0 : Marshal.GetLastWin32Error();
            string after = HeldNames(keys);
            bool success = sent == inputs.Length && after == "无";
            string summary;
            if (sent != inputs.Length) summary = "释放未完成。请切到桌面后点击托盘图标重试。";
            else if (after != "无") summary = "仍按下：" + after + "。键盘或软件可能仍在发送按下。";
            else summary = before == "无" ? "已发送释放信号；当前没有按下的键。" : "已释放：" + before;
            try
            {
                Directory.CreateDirectory(DataPath);
                File.WriteAllText(Path.Combine(DataPath, "last-release.txt"),
                    DateTimeOffset.Now.ToString("o") + "\n入口：" + source + "\n说明：" + detail +
                    "\n释放前按下：" + before + "\n发送后即时状态：" + after +
                    "\n已接受释放事件：" + sent + "/" + inputs.Length + "\nWin32Error：" + error + "\n结果：" + summary);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return new ReleaseResult { Summary = summary, Success = success };
        }
    }

    internal sealed class MonitorSettings
    {
        private const string RegistryPath = "Software\\KeyRelease\\Monitor";
        internal bool Enabled = true, AllKeys = true, FloatingButton;
        internal int Seconds = 15;
        // Missing entry follows the default range and timeout; zero excludes the key.
        internal readonly Dictionary<ushort, int> KeySeconds = new Dictionary<ushort, int>();

        internal int TimeoutFor(ushort key)
        {
            int value;
            if (KeySeconds.TryGetValue(key, out value)) return value;
            return AllKeys || Array.IndexOf(KeyCatalog.Modifiers, key) >= 0 ? Seconds : 0;
        }

        internal KeyRule[] Rules()
        {
            var rules = new List<KeyRule>();
            foreach (ushort key in KeyCatalog.All)
            {
                int seconds = TimeoutFor(key);
                if (seconds > 0) rules.Add(new KeyRule(key, seconds));
            }
            return rules.ToArray();
        }

        internal static MonitorSettings Load()
        {
            var settings = new MonitorSettings();
            using (var key = Registry.CurrentUser.OpenSubKey(RegistryPath))
            {
                if (key == null) return settings;
                settings.Enabled = Convert.ToInt32(key.GetValue("Enabled", 1)) != 0;
                settings.AllKeys = Convert.ToInt32(key.GetValue("AllKeys", 1)) != 0;
                settings.FloatingButton = Convert.ToInt32(key.GetValue("FloatingButton", 0)) != 0;
                settings.Seconds = Math.Max(1, Math.Min(3600, Convert.ToInt32(key.GetValue("Seconds", 15))));
                using (var perKey = key.OpenSubKey("PerKey"))
                {
                    if (perKey != null)
                        foreach (string name in perKey.GetValueNames())
                        {
                            ushort code;
                            int seconds;
                            if (ushort.TryParse(name, out code) && Array.IndexOf(KeyCatalog.All, code) >= 0 &&
                                int.TryParse(Convert.ToString(perKey.GetValue(name)), out seconds) && seconds >= 0 && seconds <= 3600)
                                settings.KeySeconds[code] = seconds;
                        }
                }
            }
            return settings;
        }

        internal void Save()
        {
            using (var key = Registry.CurrentUser.CreateSubKey(RegistryPath))
            {
                key.SetValue("Enabled", Enabled ? 1 : 0); key.SetValue("AllKeys", AllKeys ? 1 : 0);
                key.SetValue("FloatingButton", FloatingButton ? 1 : 0); key.SetValue("Seconds", Seconds);
                using (var perKey = key.CreateSubKey("PerKey"))
                {
                    foreach (string name in perKey.GetValueNames())
                    {
                        ushort code;
                        if (!ushort.TryParse(name, out code) || !KeySeconds.ContainsKey(code)) perKey.DeleteValue(name, false);
                    }
                    foreach (var rule in KeySeconds) perKey.SetValue(rule.Key.ToString(), rule.Value, RegistryValueKind.DWord);
                }
            }
        }
    }

    internal sealed class SettingsDialog : Form
    {
        private readonly NumericUpDown seconds;
        private readonly ComboBox scope;
        private readonly CheckBox enabled;
        private readonly DataGridView rules;
        private readonly TextBox search;
        private const string FollowDefault = "跟随默认", Excluded = "不自动释放", Custom = "单独时限";
        internal readonly Dictionary<ushort, int> KeySeconds = new Dictionary<ushort, int>();
        internal int Seconds { get { return (int)seconds.Value; } }
        internal bool AllKeys { get { return scope.SelectedIndex == 0; } }
        internal bool Monitoring { get { return enabled.Checked; } }

        internal SettingsDialog(MonitorSettings settings)
        {
            Text = "释放卡键设置"; Font = new Font("Microsoft YaHei UI", 9); AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen; ClientSize = new Size(650, 520);
            enabled = new CheckBox { Text = "启用超时自动释放", Checked = settings.Enabled, Location = new Point(20, 16), AutoSize = true };
            Controls.Add(enabled);
            Controls.Add(new Label { Text = "默认时限", Location = new Point(20, 56), AutoSize = true });
            seconds = new NumericUpDown { Minimum = 1, Maximum = 3600, Value = settings.Seconds, Location = new Point(125, 52), Width = 80 };
            Controls.Add(seconds);
            Controls.Add(new Label { Text = "秒后释放", Location = new Point(218, 56), AutoSize = true });
            Controls.Add(new Label { Text = "默认范围", Location = new Point(20, 96), AutoSize = true });
            scope = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(125, 91), Width = 250 };
            scope.Items.AddRange(new object[] { "所有键盘按键", "仅 Ctrl、Alt、Shift、Win" });
            scope.SelectedIndex = settings.AllKeys ? 0 : 1; Controls.Add(scope);
            Controls.Add(new Label { Text = "逐键规则优先于默认范围。游戏中需要长按的键可设为“不自动释放”。",
                Location = new Point(20, 130), Size = new Size(610, 24) });
            Controls.Add(new Label { Text = "查找按键", Location = new Point(20, 165), AutoSize = true });
            search = new TextBox { Name = "KeySearch", Location = new Point(125, 160), Width = 250 };
            Controls.Add(search);
            var excludeGameKeys = new Button { Text = "Ctrl / Shift 不自动释放", Location = new Point(391, 157), Size = new Size(239, 30) };
            Controls.Add(excludeGameKeys);
            rules = new DataGridView { Name = "KeyRules", Location = new Point(20, 198), Size = new Size(610, 234),
                AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
                RowHeadersVisible = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                SelectionMode = DataGridViewSelectionMode.CellSelect, MultiSelect = false,
                BackgroundColor = SystemColors.Window, BorderStyle = BorderStyle.FixedSingle,
                EditMode = DataGridViewEditMode.EditOnEnter };
            rules.Columns.Add(new DataGridViewTextBoxColumn { Name = "Key", HeaderText = "按键", ReadOnly = true, FillWeight = 34 });
            var ruleColumn = new DataGridViewComboBoxColumn { Name = "Rule", HeaderText = "自动释放规则", FillWeight = 40,
                FlatStyle = FlatStyle.Flat };
            ruleColumn.Items.AddRange(FollowDefault, Excluded, Custom);
            rules.Columns.Add(ruleColumn);
            rules.Columns.Add(new DataGridViewTextBoxColumn { Name = "Seconds", HeaderText = "时限（秒）", FillWeight = 26 });
            var order = new List<ushort>(KeyCatalog.Modifiers);
            foreach (ushort code in KeyCatalog.All) if (!order.Contains(code)) order.Add(code);
            foreach (ushort code in order)
            {
                int timeout;
                bool custom = settings.KeySeconds.TryGetValue(code, out timeout);
                int index = rules.Rows.Add(KeyCatalog.Name(code), custom ? (timeout == 0 ? Excluded : Custom) : FollowDefault,
                    custom && timeout != 0 ? (object)timeout : null);
                rules.Rows[index].Tag = code;
                UpdateRow(rules.Rows[index]);
            }
            rules.CurrentCellDirtyStateChanged += delegate {
                if (rules.IsCurrentCellDirty && rules.CurrentCell.ColumnIndex == 1)
                    rules.CommitEdit(DataGridViewDataErrorContexts.Commit);
            };
            rules.CellValueChanged += delegate(object sender, DataGridViewCellEventArgs e) {
                if (e.RowIndex >= 0 && e.ColumnIndex == 1) UpdateRow(rules.Rows[e.RowIndex]);
            };
            rules.CellValidating += delegate(object sender, DataGridViewCellValidatingEventArgs e) {
                if (e.ColumnIndex != 2 || Convert.ToString(rules.Rows[e.RowIndex].Cells[1].Value) != Custom) return;
                int value;
                if (!int.TryParse(Convert.ToString(e.FormattedValue), out value) || value < 1 || value > 3600)
                {
                    rules.Rows[e.RowIndex].ErrorText = "单独时限请输入 1～3600 秒。"; e.Cancel = true;
                }
                else rules.Rows[e.RowIndex].ErrorText = "";
            };
            rules.DataError += delegate(object sender, DataGridViewDataErrorEventArgs e) { e.ThrowException = false; e.Cancel = true; };
            seconds.ValueChanged += delegate {
                foreach (DataGridViewRow row in rules.Rows) if (Convert.ToString(row.Cells[1].Value) == FollowDefault) UpdateRow(row);
            };
            scope.SelectedIndexChanged += delegate {
                foreach (DataGridViewRow row in rules.Rows) if (Convert.ToString(row.Cells[1].Value) == FollowDefault) UpdateRow(row);
            };
            search.TextChanged += delegate {
                rules.CurrentCell = null;
                foreach (DataGridViewRow row in rules.Rows)
                {
                    string name = Convert.ToString(row.Cells[0].Value) + " " + ((Keys)(ushort)row.Tag).ToString();
                    row.Visible = name.IndexOf(search.Text.Trim(), StringComparison.OrdinalIgnoreCase) >= 0;
                }
            };
            excludeGameKeys.Click += delegate {
                foreach (DataGridViewRow row in rules.Rows)
                {
                    ushort code = (ushort)row.Tag;
                    if (code >= 0xA0 && code <= 0xA3) row.Cells[1].Value = Excluded;
                }
            };
            Controls.Add(rules);
            Controls.Add(new Label { Text = "正常长按达到时限也会触发；“不自动释放”仅排除自动处理，仍可手动释放。",
                Location = new Point(20, 441), Size = new Size(610, 30) });
            var save = new Button { Name = "SaveRules", Text = "保存", Location = new Point(458, 478), Size = new Size(80, 30) };
            save.Click += delegate {
                if (!ValidateChildren() || !rules.EndEdit()) return;
                KeySeconds.Clear();
                foreach (DataGridViewRow row in rules.Rows)
                {
                    string mode = Convert.ToString(row.Cells[1].Value);
                    if (mode == FollowDefault) continue;
                    int timeout = 0;
                    if (mode == Custom && (!int.TryParse(Convert.ToString(row.Cells[2].Value), out timeout) || timeout < 1 || timeout > 3600))
                    {
                        search.Clear(); rules.CurrentCell = row.Cells[2];
                        row.ErrorText = "单独时限请输入 1～3600 秒。"; return;
                    }
                    KeySeconds[(ushort)row.Tag] = timeout;
                }
                DialogResult = DialogResult.OK;
            };
            var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, CausesValidation = false,
                Location = new Point(548, 478), Size = new Size(80, 30) };
            Controls.Add(save); Controls.Add(cancel); AcceptButton = save; CancelButton = cancel;
        }

        private void UpdateRow(DataGridViewRow row)
        {
            string mode = Convert.ToString(row.Cells[1].Value);
            var cell = row.Cells[2];
            cell.ReadOnly = mode != Custom;
            cell.Style.ForeColor = mode == Custom ? SystemColors.ControlText : SystemColors.GrayText;
            row.ErrorText = "";
            if (mode == Excluded) cell.Value = null;
            else if (mode == FollowDefault)
                cell.Value = scope.SelectedIndex == 0 || Array.IndexOf(KeyCatalog.Modifiers, (ushort)row.Tag) >= 0
                    ? (object)(int)seconds.Value : "不在默认范围";
            else
            {
                int value;
                if (!int.TryParse(Convert.ToString(cell.Value), out value)) cell.Value = (int)seconds.Value;
            }
        }
    }

    internal sealed class RescueButton : Form
    {
        private readonly Button release;
        private readonly ToolTip tip = new ToolTip();
        private readonly System.Windows.Forms.Timer feedback = new System.Windows.Forms.Timer { Interval = 1800 };
        internal Func<ReleaseResult> OnRescue;

        internal RescueButton()
        {
            Text = "释放卡键"; FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false; TopMost = true; AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(142, 64); StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(32, 38, 43);
            var area = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(area.Right - Width - 22, area.Bottom - Height - 24);
            var drag = new Label { Text = "拖动移动 · 右键", ForeColor = Color.Gainsboro, Dock = DockStyle.Top,
                Height = 21, TextAlign = ContentAlignment.MiddleCenter, Cursor = Cursors.SizeAll };
            drag.MouseDown += delegate(object sender, MouseEventArgs e) {
                if (e.Button == MouseButtons.Left)
                {
                    Native.ReleaseCapture(); Native.SendMessage(Handle, 0x00A1, new IntPtr(2), IntPtr.Zero);
                }
            };
            release = new Button { Text = "释放卡键", Dock = DockStyle.Fill, FlatStyle = FlatStyle.Flat,
                ForeColor = Color.White, BackColor = Color.FromArgb(30, 130, 80),
                Font = new Font("Microsoft YaHei UI", 12, FontStyle.Bold), Cursor = Cursors.Hand };
            release.FlatAppearance.BorderSize = 0;
            release.Click += delegate {
                ReleaseResult result = OnRescue == null ? ReleaseEngine.Manual("button") : OnRescue();
                release.Text = result.Success ? "已释放 ✓" : "未完成，查看提示";
                tip.SetToolTip(release, result.Summary); feedback.Stop(); feedback.Start();
            };
            feedback.Tick += delegate { feedback.Stop(); release.Text = "释放卡键"; };
            Controls.Add(release); Controls.Add(drag); tip.SetToolTip(release, "点击立即释放按下的键盘按键。");
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { feedback.Dispose(); tip.Dispose(); release.Font.Dispose(); }
            base.Dispose(disposing);
        }
    }

    internal sealed class RescueContext : ApplicationContext
    {
        private readonly RescueButton button;
        private readonly NotifyIcon tray;
        private readonly Icon icon;
        private readonly ContextMenuStrip menu;
        private readonly ToolStripMenuItem monitorToggle, floatingToggle, statusItem;
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 250 };
        private readonly Func<ushort, bool> readKey = KeyCatalog.IsDown;
        private readonly MonitorSettings settings;
        private HoldTracker tracker;
        private SettingsDialog settingsDialog;

        internal RescueContext()
        {
            settings = MonitorSettings.Load(); icon = CreateIcon(); menu = new ContextMenuStrip();
            statusItem = new ToolStripMenuItem { Enabled = false }; menu.Items.Add(statusItem);
            menu.Items.Add("立即释放按下的键", null, delegate { Manual("menu", true); });
            monitorToggle = new ToolStripMenuItem("启用自动释放") { CheckOnClick = true, Checked = settings.Enabled };
            monitorToggle.CheckedChanged += delegate {
                settings.Enabled = monitorToggle.Checked; settings.Save(); ApplyMonitoring();
            };
            menu.Items.Add(monitorToggle);
            menu.Items.Add("设置时限和逐键规则…", null, delegate { OpenSettings(); });
            floatingToggle = new ToolStripMenuItem("显示悬浮释放按钮") { CheckOnClick = true, Checked = settings.FloatingButton };
            floatingToggle.CheckedChanged += delegate {
                settings.FloatingButton = floatingToggle.Checked; settings.Save();
                if (settings.FloatingButton) button.Show(); else button.Hide();
            };
            menu.Items.Add(floatingToggle);
            var startup = new ToolStripMenuItem("开机自启（登录后）");
            menu.Opening += delegate {
                try { startup.Checked = LoginStartup.IsCurrent(); }
                catch (Exception ex) { startup.Enabled = false; startup.ToolTipText = ex.Message; }
            };
            startup.Click += delegate { LoginStartup.Configure(!startup.Checked); };
            menu.Items.Add(startup);
            menu.Items.Add("查看最近一次释放记录", null, delegate {
                string path = Path.Combine(ReleaseEngine.DataPath, "last-release.txt");
                if (File.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                else MessageBox.Show("还没有释放记录。", "释放卡键");
            });
            menu.Items.Add("退出", null, delegate { ExitThread(); });
            tray = new NotifyIcon { Icon = icon, ContextMenuStrip = menu, Visible = true };
            tray.MouseClick += delegate(object sender, MouseEventArgs e) { if (e.Button == MouseButtons.Left) Manual("tray", true); };
            button = new RescueButton { ContextMenuStrip = menu, Icon = icon };
            button.OnRescue = delegate { return Manual("button", false); };
            if (settings.FloatingButton) button.Show();
            timer.Tick += delegate { MonitorTick(); }; ApplyMonitoring();
            ShowNotice("已在托盘运行：" + (settings.Enabled ? "默认 " + settings.Seconds + " 秒自动释放，逐键规则优先。" : "自动释放已暂停。"));
        }

        private void ApplyMonitoring()
        {
            KeyRule[] rules = settings.Rules();
            tracker = new HoldTracker(rules);
            timer.Enabled = settings.Enabled && rules.Length > 0;
            string scope = settings.AllKeys ? "全部键" : "修饰键";
            statusItem.Text = settings.Enabled ? "监控中 · " + rules.Length + " 键 · 默认 " + settings.Seconds + " 秒" : "自动释放已暂停";
            tray.Text = "释放卡键 | " + statusItem.Text;
            WriteStatus("ready", "monitor_enabled=" + settings.Enabled + "; scope=" + scope +
                "; threshold_seconds=" + settings.Seconds + "; per_key_rules=" + settings.KeySeconds.Count +
                "; monitored_keys=" + rules.Length + "; interval_ms=250; keyboard_hooks=0; hotkeys=0");
        }

        private void MonitorTick()
        {
            TimedKey[] due = tracker.Sample((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency, readKey);
            if (due == null) return;
            var keys = new ushort[due.Length]; var details = new string[due.Length];
            for (int i = 0; i < due.Length; i++)
            {
                keys[i] = due[i].Key;
                details[i] = KeyCatalog.Name(keys[i]) + "：持续 " + due[i].Seconds.ToString("F2") + " 秒，时限 " + settings.TimeoutFor(keys[i]) + " 秒";
            }
            ReleaseResult result = ReleaseEngine.Release("auto", keys,
                string.Join("；", details));
            WriteStatus("auto", result.Summary); ShowNotice(result.Summary);
        }

        private ReleaseResult Manual(string source, bool notify)
        {
            ReleaseResult result = ReleaseEngine.Manual(source);
            tracker.Reset(); WriteStatus(source, result.Summary);
            if (notify) ShowNotice(result.Summary);
            return result;
        }

        internal void OpenSettings()
        {
            if (settingsDialog != null) { settingsDialog.Activate(); return; }
            using (var dialog = new SettingsDialog(settings))
            {
                settingsDialog = dialog;
                if (dialog.ShowDialog() == DialogResult.OK)
                {
                    settings.Seconds = dialog.Seconds; settings.AllKeys = dialog.AllKeys;
                    settings.KeySeconds.Clear();
                    foreach (var rule in dialog.KeySeconds) settings.KeySeconds.Add(rule.Key, rule.Value);
                    settings.Enabled = dialog.Monitoring; settings.Save();
                    monitorToggle.Checked = settings.Enabled; ApplyMonitoring();
                }
                settingsDialog = null;
            }
        }

        private void ShowNotice(string message)
        {
            tray.BalloonTipTitle = "释放卡键";
            tray.BalloonTipText = message.Length <= 240 ? message : message.Substring(0, 237) + "…";
            tray.ShowBalloonTip(2000);
        }

        private static Icon CreateIcon()
        {
            using (var bitmap = new Bitmap(32, 32))
            using (var graphics = Graphics.FromImage(bitmap))
            using (var background = new SolidBrush(Color.FromArgb(30, 130, 80)))
            using (var font = new Font("Segoe UI", 19, FontStyle.Bold, GraphicsUnit.Pixel))
            {
                graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                graphics.FillEllipse(background, 1, 1, 30, 30);
                graphics.DrawString("R", font, Brushes.White, 7, 3);
                IntPtr handle = bitmap.GetHicon();
                try { using (var borrowed = Icon.FromHandle(handle)) return (Icon)borrowed.Clone(); }
                finally { Native.DestroyIcon(handle); }
            }
        }

        private static void WriteStatus(string source, string result)
        {
            try
            {
                Directory.CreateDirectory(ReleaseEngine.DataPath);
                File.WriteAllText(Path.Combine(ReleaseEngine.DataPath, "last-status.txt"),
                    DateTimeOffset.Now.ToString("o") + "\n" + source + "\n" + result);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        protected override void ExitThreadCore()
        {
            timer.Stop(); timer.Dispose();
            if (settingsDialog != null) settingsDialog.Close();
            button.Dispose(); tray.Visible = false; tray.Dispose(); menu.Dispose(); icon.Dispose();
            base.ExitThreadCore();
        }
    }

    internal static class LoginStartup
    {
        const string PathName = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string Name = "KeyReleaseRescue";
        static string Command { get { return "\"" + Application.ExecutablePath + "\" --background"; } }

        internal static bool IsCurrent()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(PathName))
                return key != null && String.Equals(key.GetValue(Name) as string, Command, StringComparison.OrdinalIgnoreCase);
        }

        internal static void Configure(bool enable)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(PathName))
                {
                    if (enable) key.SetValue(Name, Command);
                    else key.DeleteValue(Name, false);
                }
                if (IsCurrent() != enable) throw new IOException("启动项写入后检查失败");
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                MessageBox.Show(ex.Message, "无法更改开机自启", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            string mode = args.Length == 0 ? "--background" : args[0];
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            if (mode == "--enable-startup" || mode == "--disable-startup") { LoginStartup.Configure(mode == "--enable-startup"); return; }
            if (mode == "--release")
            {
                MessageBox.Show(ReleaseEngine.Manual("standalone").Summary, "释放卡键", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (mode != "--background" && mode != "--settings") return;
            bool created;
            using (var mutex = new Mutex(true, "Local\\KeyRelease.UserSession.20261129", out created))
            {
                if (!created) return;
                var context = new RescueContext();
                if (mode == "--settings") context.OpenSettings();
                Application.Run(context);
            }
        }
    }
}

