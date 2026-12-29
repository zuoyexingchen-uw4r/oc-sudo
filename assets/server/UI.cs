using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace OpenCodeSudo
{
    public class TrayApp : ApplicationContext, IUiHost
    {
        private readonly ServerState _state;
        private readonly NotifyIcon _icon;
        private readonly ContextMenuStrip _menu;
        private readonly System.Windows.Forms.Timer _timer;
        private StatusForm _status;
        private TokenManagerForm _tokenManager;
        private readonly Dictionary<string, DateTime> _lastAttemptPopup = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly object _approvalLock = new object();
        private readonly Control _sync;

        public TrayApp(ServerState state)
        {
            _state = state;
            _sync = new Control();
            IntPtr syncHandle = _sync.Handle; // force handle creation on the UI thread so Invoke/BeginInvoke marshal correctly
            GC.KeepAlive(syncHandle);
            _menu = new ContextMenuStrip();
            var miStatus = new ToolStripMenuItem("状态 / 任务...");
            miStatus.Click += delegate { ShowStatus(); };
            var miTokens = new ToolStripMenuItem("令牌管理与自动批准规则...");
            miTokens.Click += delegate { ShowTokenManager(); };
            var miSet = new ToolStripMenuItem("设置项目配对码...");
            miSet.Click += delegate { ShowSetKey(null); };
            var miSelfTest = new ToolStripMenuItem("自测（whoami / 输出 / 输入）...");
            miSelfTest.Click += delegate { ShowSelfTest(); };
            var miKillAll = new ToolStripMenuItem("结束所有任务");
            miKillAll.Click += delegate
            {
                int n = _state.Exec.KillAll();
                _state.Audit("kill_all", new Dictionary<string, object> { { "killed", n } });
                if (n == 0) _icon.ShowBalloonTip(1500, "OpenCode sudo", "当前没有由 server 启动的运行中任务。", ToolTipIcon.Info);
            };
            var miLock = new ToolStripMenuItem("锁定并退出（清空 admin 缓存）");
            miLock.Click += delegate
            {
                _state.ClearCache(null);
                _state.Audit("server_lock_exit", null);
                _icon.Visible = false;
                ExitThread();
            };
            _menu.Items.Add(miStatus);
            _menu.Items.Add(miTokens);
            _menu.Items.Add(miSet);
            _menu.Items.Add(miSelfTest);
            _menu.Items.Add(miKillAll);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(miLock);

            _icon = new NotifyIcon();
            _icon.Icon = SystemIcons.Shield;
            _icon.Text = "OpenCode sudo-server（管理员）";
            _icon.ContextMenuStrip = _menu;
            _icon.Visible = true;
            _icon.DoubleClick += delegate { ShowStatus(); };

            _timer = new System.Windows.Forms.Timer();
            _timer.Interval = 1000;
            _timer.Tick += delegate { Tick(); };
            _timer.Start();
            _icon.ShowBalloonTip(2000, "OpenCode sudo-server", "已启动。右键托盘图标设置项目配对码或查看任务。", ToolTipIcon.Info);
        }

        private void Tick()
        {
            try
            {
                _state.ExpireIdleProjects();
                int tasks = _state.Exec.SnapshotTasks().Count;
                string text = "OpenCode sudo-server（管理员）" + (tasks > 0 ? " - " + tasks + " 个任务运行中" : "");
                if (text.Length > 63) text = text.Substring(0, 63);
                _icon.Text = text;
                if (_status != null && _status.Visible) _status.RefreshData();
                if (_tokenManager != null && _tokenManager.Visible) _tokenManager.RefreshTokenStatus();
            }
            catch { }
        }

        public void ShowTokenManager()
        {
            if (_tokenManager == null || _tokenManager.IsDisposed)
                _tokenManager = new TokenManagerForm(_state);
            _tokenManager.RefreshData();
            _tokenManager.Show();
            _tokenManager.Activate();
        }

        public void ShowSelfTest()
        {
            using (var f = new SelfTestForm(_state))
            {
                f.ShowDialog();
            }
            if (_status != null && !_status.IsDisposed && _status.Visible) _status.RefreshData();
            if (_tokenManager != null && !_tokenManager.IsDisposed && _tokenManager.Visible) _tokenManager.RefreshData();
        }

        public void ShowStatus()
        {
            if (_status == null || _status.IsDisposed)
            {
                _status = new StatusForm(_state, ShowTokenManager, ShowSelfTest);
            }
            _status.RefreshData();
            _status.Show();
            _status.Activate();
        }

        public void ShowSetKey(string project)
        {
            using (var f = new SetKeyForm(project))
            {
                if (f.ShowDialog() == DialogResult.OK)
                {
                    _state.SetProjectKey(f.ProjectPath, f.KeyValue);
                    _icon.ShowBalloonTip(1500, "OpenCode sudo", "已为项目设置配对码。", ToolTipIcon.Info);
                }
            }
        }

        public void RenewWithDialog(string project)
        {
            List<AdminCacheEntry> cache = _state.GetCache(project);
            using (var f = new RenewForm(project, cache, _state.Config.settings.idleMinutes))
            {
                if (f.ShowDialog() == DialogResult.OK)
                {
                    _state.Renew(project, f.KeepCache);
                    _icon.ShowBalloonTip(1500, "OpenCode sudo", f.KeepCache && cache.Count > 0 ? "已续期，admin 缓存已保留。" : "已续期，admin 缓存为空或已清空。", ToolTipIcon.Info);
                }
            }
        }

        // ----- IUiHost -----

        public ApprovalDecision RequestApproval(ApprovalRequest req)
        {
#if SUDO_TEST
            string auto = Environment.GetEnvironmentVariable("OPENCODE_SUDO_TEST_AUTOAPPROVE");
            if (!string.IsNullOrEmpty(auto))
            {
                _state.Audit("test_auto_approval", new Dictionary<string, object> { { "mode", auto }, { "identity", req.Identity }, { "command", req.Command } });
                if (auto == "remember" && req.Identity == "admin")
                    return req.Cacheable ? ApprovalDecision.AllowRemember : ApprovalDecision.AllowRememberNoHash;
                if (auto == "remember_nohash" && req.Identity == "admin") return ApprovalDecision.AllowRememberNoHash;
                if (auto == "deny") return ApprovalDecision.Deny;
                return ApprovalDecision.AllowOnce;
            }
#endif
            if (_sync.InvokeRequired)
                return (ApprovalDecision)_sync.Invoke(new Func<ApprovalRequest, ApprovalDecision>(RequestApproval), req);
            lock (_approvalLock)
            {
                using (var f = new ApprovalForm(req))
                {
                    f.ShowDialog();
                    return f.Decision;
                }
            }
        }

        public void NotifyDisabledAttempt(DisabledAttempt attempt)
        {
            try
            {
                _sync.BeginInvoke(new Action<DisabledAttempt>(HandleAttempt), attempt);
            }
            catch { }
        }

        private void HandleAttempt(DisabledAttempt a)
        {
            try
            {
#if SUDO_TEST
                if (Environment.GetEnvironmentVariable("OPENCODE_SUDO_TEST_ATTEMPT") == "ignore") return;
#endif
                DateTime last;
                lock (_lastAttemptPopup)
                {
                    if (_lastAttemptPopup.TryGetValue(a.Project, out last) && DateTime.Now - last < TimeSpan.FromSeconds(20)) return;
                    _lastAttemptPopup[a.Project] = DateTime.Now;
                }
                using (var f = new AttemptForm(a, _state.Config.settings.idleMinutes))
                {
                    DialogResult r = f.ShowDialog();
                    if (r == DialogResult.Retry) RenewWithDialog(a.Project);
                    else if (r == DialogResult.Abort)
                    {
                        if (MessageBox.Show("销毁配对码 " + a.Key + "？项目需要重新在托盘中设置配对码，相关 admin 缓存也会被清空。", "OpenCode sudo",
                            MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                        {
                            _state.Destroy(a.Project);
                        }
                    }
                }
                if (_status != null && _status.Visible) _status.RefreshData();
            }
            catch { }
        }

        public void NotifyStateChanged()
        {
            try
            {
                if (_status != null && !_status.IsDisposed && _status.Visible)
                {
                    if (_status.InvokeRequired) _status.BeginInvoke(new Action(delegate { _status.RefreshData(); }));
                    else _status.RefreshData();
                }
                if (_tokenManager != null && !_tokenManager.IsDisposed && _tokenManager.Visible)
                {
                    if (_tokenManager.InvokeRequired) _tokenManager.BeginInvoke(new Action(delegate { _tokenManager.RefreshData(); }));
                    else _tokenManager.RefreshData();
                }
            }
            catch { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_timer != null) _timer.Dispose();
                if (_icon != null) { _icon.Visible = false; _icon.Dispose(); }
                if (_menu != null) _menu.Dispose();
                if (_status != null) _status.Dispose();
                if (_tokenManager != null) _tokenManager.Dispose();
                if (_sync != null) _sync.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    public class ApprovalForm : Form
    {
        public ApprovalDecision Decision = ApprovalDecision.Deny;

        public ApprovalForm(ApprovalRequest req)
        {
            Text = "OpenCode sudo - 审批请求";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            Width = 720; Height = 560;
            Font = new Font("Segoe UI", 9.5f);
            KeyPreview = true;

            string identityLabel = req.Identity == "admin" ? "管理员 (admin)" : (req.Identity == "system" ? "SYSTEM（每次审批）" : "TrustedInstaller（实验性，每次审批）");
            Color badge = req.Identity == "admin" ? Color.FromArgb(30, 90, 160) : Color.FromArgb(170, 30, 30);

            int y = 16;
            var lblTitle = new Label();
            lblTitle.Text = "一个对话正在请求以 " + identityLabel + " 权限执行命令";
            lblTitle.Font = new Font("Segoe UI", 12f, FontStyle.Bold);
            lblTitle.ForeColor = badge;
            lblTitle.AutoSize = false; lblTitle.SetBounds(16, y, 680, 30);
            Controls.Add(lblTitle); y += 40;

            y = AddRow("项目", req.Project, y);
            y = AddRow("client", req.ClientSummary, y);
            y = AddRow("工作目录", req.Cwd, y);
            if (!string.IsNullOrWhiteSpace(req.Reason)) y = AddRow("原因", req.Reason, y);

            var lblCmd = new Label();
            lblCmd.Text = "命令：";
            lblCmd.SetBounds(16, y, 680, 20);
            Controls.Add(lblCmd); y += 22;
            var tb = new TextBox();
            tb.Multiline = true; tb.ReadOnly = true; tb.ScrollBars = ScrollBars.Both;
            tb.Font = new Font("Consolas", 10f);
            tb.BackColor = Color.FromArgb(250, 250, 250);
            tb.Text = req.Command;
            tb.SetBounds(16, y, 680, 120);
            Controls.Add(tb); y += 136;

            if (req.Identity == "admin")
            {
                var note = new Label();
                note.AutoSize = false; note.SetBounds(16, y, 680, 40);
                note.Text = req.Cacheable
                    ? "管理员命令。选择「允许并记住」后，同一配对码、同一解锁会话内不再询问；可在下方选择是否校验引用文件/程序的内容哈希。"
                    : "单条内联命令、多命令拼接，或没有引用可校验的现有脚本/程序文件：哈希匹配没有意义，将只按 项目 + 工作目录 + 完整命令文本 记住（适合反复编译/调试同一路径的程序）。";
                Controls.Add(note);
                var chkHash = new CheckBox();
                chkHash.AutoSize = false; chkHash.SetBounds(16, y + 42, 680, 24);
                chkHash.Text = req.Cacheable
                    ? "记住时校验引用文件/程序的内容哈希（取消勾选：路径不变、内容反复变化时仍自动批准）"
                    : "仅按命令文本匹配（内联/拼接命令或未引用现有文件，无哈希可校验）";
                chkHash.Checked = req.Cacheable;
                chkHash.Enabled = req.Cacheable;
                Controls.Add(chkHash);
                int by = y + 78;
                int bx = 16;
                bx = AddButton("允许并记住", 16, by, 130, delegate
                {
                    Decision = (chkHash.Checked && req.Cacheable) ? ApprovalDecision.AllowRemember : ApprovalDecision.AllowRememberNoHash;
                    DialogResult = DialogResult.OK;
                });
                bx = AddButton("仅本次允许", bx, by, 120, delegate { Decision = ApprovalDecision.AllowOnce; DialogResult = DialogResult.OK; });
                bx = AddButton("拒绝", bx, by, 100, delegate { Decision = ApprovalDecision.Deny; DialogResult = DialogResult.Cancel; });
                var hint = new Label();
                hint.Text = "默认动作：拒绝（直接关闭窗口或按 Esc）";
                hint.SetBounds(bx + 8, by + 8, 300, 20);
                Controls.Add(hint);
                Height = by + 90;
            }
            else
            {
                var note = new Label();
                note.AutoSize = false; note.SetBounds(16, y, 680, 56);
                note.Text = "SYSTEM / TrustedInstaller 权限等同于系统最高本地权限，每次调用都必须单独批准，不能记住。请确认命令来源可靠。" +
                    (req.Identity == "trustedinstaller" ? "\nTrustedInstaller 为实验性身份：部分系统会拒绝打开 TrustedInstaller 进程的令牌，获取失败时可改用 system 或 admin。" : "");
                note.ForeColor = Color.FromArgb(170, 30, 30);
                Controls.Add(note); y += 64;
                int bx = 16;
                bx = AddButton("允许执行", 16, y, 130, delegate { Decision = ApprovalDecision.AllowOnce; DialogResult = DialogResult.OK; });
                bx = AddButton("拒绝", bx, y, 100, delegate { Decision = ApprovalDecision.Deny; DialogResult = DialogResult.Cancel; });
                var hint = new Label();
                hint.Text = "默认动作：拒绝（直接关闭窗口或按 Esc）";
                hint.SetBounds(bx + 8, y + 8, 300, 20);
                Controls.Add(hint);
                Height = y + 90;
            }
            FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                if (DialogResult != DialogResult.OK) Decision = ApprovalDecision.Deny;
            };
            KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape) { Decision = ApprovalDecision.Deny; DialogResult = DialogResult.Cancel; }
            };
        }

        private int AddRow(string name, string value, int y)
        {
            var l = new Label();
            l.Text = name + "：";
            l.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            l.SetBounds(16, y, 90, 22);
            Controls.Add(l);
            var v = new Label();
            v.Text = value;
            v.AutoSize = false; v.SetBounds(110, y, 590, 22);
            v.AutoEllipsis = true;
            Controls.Add(v);
            return y + 24;
        }

        private int AddButton(string text, int x, int y, int w, EventHandler onClick)
        {
            var b = new Button();
            b.Text = text; b.SetBounds(x, y, w, 32);
            b.Click += onClick;
            Controls.Add(b);
            return x + w + 8;
        }
    }

    public class RenewForm : Form
    {
        public bool KeepCache;
        public RenewForm(string project, List<AdminCacheEntry> cache, int idleMinutes)
        {
            Text = "OpenCode sudo - 续期配对码";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen; TopMost = true;
            Width = 680; Height = 420;
            Font = new Font("Segoe UI", 9.5f);
            var lbl = new Label();
            lbl.SetBounds(16, 14, 640, 44);
            lbl.Text = "将配对码续期 " + idleMinutes + " 分钟：\n项目 " + project + "\n以下是在本次解锁会话中为该配对码记住的管理员命令：";
            lbl.AutoSize = false; lbl.Height = 60;
            Controls.Add(lbl);
            var lv = new ListView();
            lv.View = View.Details; lv.FullRowSelect = true; lv.GridLines = true;
            lv.Columns.Add("记住时间", 125); lv.Columns.Add("匹配方式", 105); lv.Columns.Add("命令", 400);
            lv.SetBounds(16, 80, 640, 220);
            foreach (AdminCacheEntry e in cache)
            {
                var it = new ListViewItem(e.CreatedAt.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                it.SubItems.Add((e.MatchHash && ServerState.IsHashApplicable(e.Command, e.Cwd)) ? "命令+文件哈希" : "仅命令文本");
                it.SubItems.Add(e.Command);
                lv.Items.Add(it);
            }
            if (cache.Count == 0)
            {
                var it = new ListViewItem("（无）"); it.SubItems.Add("-"); it.SubItems.Add("没有 admin 缓存");
                lv.Items.Add(it);
            }
            Controls.Add(lv);
            int y = 312;
            if (cache.Count > 0)
            {
                var b1 = new Button(); b1.Text = "续期并保留缓存 (" + cache.Count + ")"; b1.SetBounds(16, y, 180, 34);
                b1.Click += delegate { KeepCache = true; DialogResult = DialogResult.OK; };
                Controls.Add(b1);
                var b2 = new Button(); b2.Text = "续期并清空缓存"; b2.SetBounds(204, y, 150, 34);
                b2.Click += delegate { KeepCache = false; DialogResult = DialogResult.OK; };
                Controls.Add(b2);
            }
            else
            {
                var b1 = new Button(); b1.Text = "续期 " + idleMinutes + " 分钟"; b1.SetBounds(16, y, 180, 34);
                b1.Click += delegate { KeepCache = true; DialogResult = DialogResult.OK; };
                Controls.Add(b1);
            }
            var bc = new Button(); bc.Text = "取消"; bc.SetBounds(570, y, 86, 34);
            bc.Click += delegate { DialogResult = DialogResult.Cancel; };
            Controls.Add(bc);
            CancelButton = bc;
        }
    }

    public class AttemptForm : Form
    {
        public AttemptForm(DisabledAttempt a, int idleMinutes)
        {
            Text = "OpenCode sudo - 配对码尝试连接";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen; TopMost = true;
            Width = 620; Height = 300;
            Font = new Font("Segoe UI", 9.5f);
            var lbl = new Label();
            lbl.SetBounds(16, 16, 580, 60);
            lbl.Font = new Font("Segoe UI", 11f, FontStyle.Bold);
            lbl.ForeColor = Color.FromArgb(170, 30, 30);
            lbl.Text = "配对码 " + a.Key + " 已因空闲被禁用，正在尝试连接：\n项目 " + a.Project;
            lbl.AutoSize = false;
            Controls.Add(lbl);
            var lbl2 = new Label();
            lbl2.SetBounds(16, 84, 580, 80);
            lbl2.Text = "client：" + a.ClientSummary + "\n时间：" + a.When.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) +
                "\n\n只有在您确实正在使用该项目时才续期；不确定时请销毁或忽略。";
            lbl2.AutoSize = false;
            Controls.Add(lbl2);
            int y = 190;
            var b1 = new Button(); b1.Text = "解除禁用并续期 " + idleMinutes + " 分钟..."; b1.SetBounds(16, y, 220, 34);
            b1.Click += delegate { DialogResult = DialogResult.Retry; };
            Controls.Add(b1);
            var b2 = new Button(); b2.Text = "销毁配对码"; b2.SetBounds(244, y, 120, 34);
            b2.Click += delegate { DialogResult = DialogResult.Abort; };
            Controls.Add(b2);
            var b3 = new Button(); b3.Text = "忽略"; b3.SetBounds(490, y, 90, 34);
            b3.Click += delegate { DialogResult = DialogResult.Cancel; };
            Controls.Add(b3);
            CancelButton = b3;
        }
    }

    public class SetKeyForm : Form
    {
        private readonly TextBox _path;
        private readonly TextBox _key;
        public string ProjectPath { get { return _path.Text.Trim(); } }
        public string KeyValue { get { return _key.Text.Trim(); } }

        public SetKeyForm(string project)
        {
            Text = "设置项目配对码";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen; TopMost = true;
            Width = 560; Height = 230;
            Font = new Font("Segoe UI", 9.5f);
            var l1 = new Label(); l1.Text = "项目目录："; l1.SetBounds(16, 20, 80, 22); Controls.Add(l1);
            _path = new TextBox(); _path.SetBounds(100, 18, 350, 24); _path.Text = project ?? ""; Controls.Add(_path);
            var bb = new Button(); bb.Text = "浏览..."; bb.SetBounds(458, 17, 76, 26);
            bb.Click += delegate
            {
                using (var d = new FolderBrowserDialog())
                {
                    d.SelectedPath = _path.Text;
                    if (d.ShowDialog() == DialogResult.OK) _path.Text = d.SelectedPath;
                }
            };
            Controls.Add(bb);
            var l2 = new Label(); l2.Text = "6 位配对码："; l2.SetBounds(16, 62, 90, 22); Controls.Add(l2);
            _key = new TextBox(); _key.SetBounds(100, 60, 120, 24); _key.MaxLength = 6; Controls.Add(_key);
            var l3 = new Label();
            l3.Text = "纯数字，例如 482913。client 需要用户提供同一个码才能连接。\n每个项目一个，配对码保存在用户配置目录，不写入项目仓库。";
            l3.SetBounds(100, 92, 430, 40); Controls.Add(l3);
            var ok = new Button(); ok.Text = "保存"; ok.SetBounds(350, 150, 86, 32);
            ok.Click += delegate
            {
                if (string.IsNullOrWhiteSpace(_path.Text)) { MessageBox.Show("请填写项目目录。"); return; }
                if (!ServerState.IsValidKey(_key.Text.Trim())) { MessageBox.Show("配对码必须是 6 位数字。"); return; }
                DialogResult = DialogResult.OK;
            };
            Controls.Add(ok);
            var cancel = new Button(); cancel.Text = "取消"; cancel.SetBounds(444, 150, 86, 32);
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; };
            Controls.Add(cancel);
            AcceptButton = ok; CancelButton = cancel;
        }
    }

    public class TokenManagerForm : Form
    {
        private readonly ServerState _state;
        private readonly Label _lblAdmin, _lblSystem, _lblTi;
        private readonly ListView _cache;
        private readonly ListView _presets;

        public TokenManagerForm(ServerState state)
        {
            _state = state;
            Text = "OpenCode sudo - 令牌管理与自动批准规则";
            Width = 1020; Height = 740; MinimumSize = new Size(940, 660);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9.5f);
            BackColor = Color.FromArgb(245, 246, 249);
            ShowInTaskbar = true;

            var root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.ColumnCount = 1; root.RowCount = 4;
            root.Padding = new Padding(12);
            root.BackColor = BackColor;
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 96));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 46));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 54));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            Controls.Add(root);

            // ---- token status ----
            var tokenPanel = new Panel();
            tokenPanel.Dock = DockStyle.Fill; tokenPanel.Margin = new Padding(0);
            root.Controls.Add(tokenPanel, 0, 0);

            var title = new Label();
            title.Text = "令牌状态";
            title.Font = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold);
            title.ForeColor = Color.FromArgb(32, 48, 72);
            title.SetBounds(4, 2, 300, 24);
            tokenPanel.Controls.Add(title);

            _lblAdmin = MakeLabel(tokenPanel, 4, 30);
            _lblSystem = MakeLabel(tokenPanel, 4, 50);
            _lblTi = MakeLabel(tokenPanel, 4, 70);
            tokenPanel.Resize += delegate
            {
                int w = Math.Max(200, tokenPanel.ClientSize.Width - 8);
                _lblAdmin.Width = w; _lblSystem.Width = w; _lblTi.Width = w;
            };

            // ---- runtime auto-approval cache ----
            var cacheBox = new GroupBox();
            cacheBox.Text = "自动批准条目（本次 server 解锁期间记住的 admin 命令）";
            cacheBox.Dock = DockStyle.Fill; cacheBox.Margin = new Padding(0, 2, 0, 6); cacheBox.Padding = new Padding(8, 4, 8, 6);
            root.Controls.Add(cacheBox, 0, 1);

            var cLayout = new TableLayoutPanel();
            cLayout.Dock = DockStyle.Fill; cLayout.ColumnCount = 1; cLayout.RowCount = 2;
            cLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            cLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            cacheBox.Controls.Add(cLayout);

            _cache = new ListView();
            _cache.Dock = DockStyle.Fill;
            _cache.View = View.Details; _cache.FullRowSelect = true; _cache.GridLines = true; _cache.MultiSelect = false; _cache.HideSelection = false;
            _cache.Columns.Add("令牌", 90); _cache.Columns.Add("项目", 210); _cache.Columns.Add("匹配方式", 110); _cache.Columns.Add("记住时间", 125);
            _cache.Columns.Add("工作目录", 200); _cache.Columns.Add("命令", 260);
            cLayout.Controls.Add(_cache, 0, 0);

            var cButtons = new FlowLayoutPanel();
            cButtons.Dock = DockStyle.Fill; cButtons.WrapContents = false; cButtons.Padding = new Padding(0, 3, 0, 0);
            cLayout.Controls.Add(cButtons, 0, 1);

            ToolButton(cButtons, "清空所选", 88, delegate
            {
                if (_cache.SelectedItems.Count == 0) return;
                AdminCacheEntry e = _cache.SelectedItems[0].Tag as AdminCacheEntry;
                if (e != null) _state.RemoveCacheEntry(e);
                RefreshData();
            });
            ToolButton(cButtons, "清空全部", 80, delegate
            {
                int n = _state.GetCache(null).Count;
                if (n == 0) return;
                if (MessageBox.Show("清空全部 " + n + " 条自动批准条目？", "OpenCode sudo", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                    _state.ClearCache(null);
                RefreshData();
            });
            ToolButton(cButtons, "移到用户预设...", 130, delegate { MoveSelectedToPreset(); });

            // ---- preset commands ----
            var presetBox = new GroupBox();
            presetBox.Text = "预设自动批准命令（仅 admin，持久保存；命令引用的脚本/程序内容变化后需重新确认）";
            presetBox.Dock = DockStyle.Fill; presetBox.Margin = new Padding(0, 0, 0, 6); presetBox.Padding = new Padding(8, 4, 8, 6);
            root.Controls.Add(presetBox, 0, 2);

            var pLayout = new TableLayoutPanel();
            pLayout.Dock = DockStyle.Fill; pLayout.ColumnCount = 1; pLayout.RowCount = 2;
            pLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            pLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            presetBox.Controls.Add(pLayout);

            _presets = new ListView();
            _presets.Dock = DockStyle.Fill;
            _presets.View = View.Details; _presets.FullRowSelect = true; _presets.GridLines = true; _presets.MultiSelect = false; _presets.HideSelection = false;
            _presets.Columns.Add("项目", 210); _presets.Columns.Add("工作目录", 200); _presets.Columns.Add("匹配方式", 110); _presets.Columns.Add("命令", 300); _presets.Columns.Add("创建时间", 125);
            pLayout.Controls.Add(_presets, 0, 0);

            var pButtons = new FlowLayoutPanel();
            pButtons.Dock = DockStyle.Fill; pButtons.WrapContents = false; pButtons.Padding = new Padding(0, 3, 0, 0);
            pLayout.Controls.Add(pButtons, 0, 1);

            ToolButton(pButtons, "添加预设...", 100, delegate { AddPresetInteractive(); });
            ToolButton(pButtons, "编辑所选...", 96, delegate { EditSelectedPreset(); });
            ToolButton(pButtons, "删除所选预设", 110, delegate
            {
                if (_presets.SelectedItems.Count == 0) return;
                PresetCommand p = _presets.SelectedItems[0].Tag as PresetCommand;
                if (p == null) return;
                if (MessageBox.Show("删除这条预设自动批准命令？\n项目：" + p.project + "\n命令：" + p.command, "OpenCode sudo", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                    _state.RemovePreset(p);
                RefreshData();
            });

            // ---- bottom bar ----
            var bottom = new Panel();
            bottom.Dock = DockStyle.Fill; bottom.Margin = new Padding(0);
            root.Controls.Add(bottom, 0, 3);

            var hint = new Label();
            hint.Text = "预设只对 admin 生效；SYSTEM / TrustedInstaller 始终逐次审批。";
            hint.ForeColor = Color.FromArgb(90, 96, 110);
            hint.AutoSize = false; hint.SetBounds(2, 10, 600, 22);
            bottom.Controls.Add(hint);

            var bRefresh = new Button(); bRefresh.Text = "刷新"; bRefresh.SetBounds(844, 6, 70, 30);
            bRefresh.Click += delegate { RefreshData(); };
            bottom.Controls.Add(bRefresh);
            var bClose = new Button(); bClose.Text = "关闭"; bClose.SetBounds(920, 6, 70, 30);
            bClose.Click += delegate { Hide(); };
            bottom.Controls.Add(bClose);
            bottom.Resize += delegate
            {
                bClose.Left = Math.Max(0, bottom.ClientSize.Width - bClose.Width - 2);
                bRefresh.Left = bClose.Left - bRefresh.Width - 6;
            };

            RefreshData();
        }

        private static Label MakeLabel(Control parent, int x, int y)
        {
            var l = new Label();
            l.SetBounds(x, y, 600, 20);
            l.AutoEllipsis = true;
            parent.Controls.Add(l);
            return l;
        }

        private static Button ToolButton(FlowLayoutPanel host, string text, int width, EventHandler onClick)
        {
            var b = new Button();
            b.Text = text; b.Size = new Size(width, 30); b.Margin = new Padding(0, 0, 6, 0); b.UseVisualStyleBackColor = true;
            b.Click += onClick;
            host.Controls.Add(b);
            return b;
        }

        private void AddPresetInteractive()
        {
            using (var f = new AddPresetForm(null))
            {
                if (f.ShowDialog() != DialogResult.OK) return;
                PresetCommand added;
                string err = _state.AddPreset(f.ProjectPath, f.CommandText, f.Cwd, f.MatchHash, out added);
                if (err != null) MessageBox.Show(this, err, "OpenCode sudo", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            RefreshData();
        }

        private void MoveSelectedToPreset()
        {
            if (_cache.SelectedItems.Count == 0) return;
            AdminCacheEntry e = _cache.SelectedItems[0].Tag as AdminCacheEntry;
            if (e == null) return;
            bool defaultHash = e.MatchHash && ServerState.IsHashApplicable(e.Command, e.Cwd);
            using (var f = new AddPresetForm(e.Project, e.Cwd, e.Command, defaultHash))
            {
                if (f.ShowDialog() != DialogResult.OK) return;
                PresetCommand added;
                string err = _state.AddPreset(f.ProjectPath, f.CommandText, f.Cwd, f.MatchHash, out added);
                if (err != null) { MessageBox.Show(this, err, "OpenCode sudo", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                _state.RemoveCacheEntry(e);
            }
            RefreshData();
        }

        private void EditSelectedPreset()
        {
            if (_presets.SelectedItems.Count == 0) return;
            PresetCommand old = _presets.SelectedItems[0].Tag as PresetCommand;
            if (old == null) return;
            bool defaultHash = old.matchHash && ServerState.IsHashApplicable(old.command, old.cwd);
            using (var f = new AddPresetForm(old.project, old.cwd, old.command, defaultHash))
            {
                if (f.ShowDialog() != DialogResult.OK) return;
                PresetCommand added;
                string err = _state.AddPreset(f.ProjectPath, f.CommandText, f.Cwd, f.MatchHash, out added);
                if (err != null) { MessageBox.Show(this, err, "OpenCode sudo", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                if (!object.ReferenceEquals(added, old)) _state.RemovePreset(old);
            }
            RefreshData();
        }

        public void RefreshTokenStatus()
        {
            if (IsDisposed) return;
            PrivilegeEngine eng = _state.Exec.Engine;
            _lblAdmin.Text = "admin：管理员令牌（server 自身）— " + (eng.Elevated ? "已解锁 / 可用" : "未解锁 / 不可用");
            _lblSystem.Text = "system：SYSTEM 令牌 — " + (eng.SystemReadyNow ? "可获取（已获取）" : (eng.SystemError != null ? "不可获取（" + eng.SystemError + "）" : "待检测（失败后下次调用会重试）"));
            _lblTi.Text = "trustedinstaller：TrustedInstaller 令牌（实验性）— " + (eng.TiReadyNow ? "可获取（令牌已获取）" : (eng.TiParentUsed ? "可获取（令牌复制不可用，已用父进程继承方式执行）" : (eng.TiError != null ? "不可获取（" + eng.TiError + "）" : "待检测（令牌复制失败时自动尝试父进程继承回退）")));
        }

        public void RefreshData()
        {
            if (IsDisposed) return;
            RefreshTokenStatus();

            string selectedCache = null;
            if (_cache.SelectedItems.Count > 0)
            {
                AdminCacheEntry sel = _cache.SelectedItems[0].Tag as AdminCacheEntry;
                if (sel != null) selectedCache = sel.Project + "|" + sel.Identity + "|" + (sel.MatchHash ? sel.CacheKey : sel.TextKey) + "|" + sel.MatchHash;
            }
            _cache.BeginUpdate();
            _cache.Items.Clear();
            foreach (AdminCacheEntry e in _state.GetCache(null))
            {
                var it = new ListViewItem(e.Identity);
                it.Tag = e;
                it.SubItems.Add(e.Project);
                it.SubItems.Add((e.MatchHash && ServerState.IsHashApplicable(e.Command, e.Cwd)) ? "命令+文件哈希" : "仅命令文本");
                it.SubItems.Add(e.CreatedAt.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                it.SubItems.Add(e.Cwd);
                it.SubItems.Add(e.Command);
                _cache.Items.Add(it);
                if (selectedCache != null && (e.Project + "|" + e.Identity + "|" + (e.MatchHash ? e.CacheKey : e.TextKey) + "|" + e.MatchHash) == selectedCache) it.Selected = true;
            }
            _cache.EndUpdate();

            string selectedPreset = null;
            if (_presets.SelectedItems.Count > 0)
            {
                PresetCommand sp = _presets.SelectedItems[0].Tag as PresetCommand;
                if (sp != null) selectedPreset = sp.project + "|" + sp.cwd + "|" + sp.command;
            }
            _presets.BeginUpdate();
            _presets.Items.Clear();
            foreach (PresetCommand p in _state.GetPresets(null))
            {
                var it = new ListViewItem(p.project);
                it.Tag = p;
                it.SubItems.Add(p.cwd);
                it.SubItems.Add((p.matchHash && ServerState.IsHashApplicable(p.command, p.cwd)) ? "命令+文件哈希" : "仅命令文本");
                it.SubItems.Add(p.command);
                DateTime created;
                it.SubItems.Add(ServerState.TryParseTime(p.createdAt, out created) ? created.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "-");
                _presets.Items.Add(it);
                if (selectedPreset != null && (p.project + "|" + p.cwd + "|" + p.command) == selectedPreset) it.Selected = true;
            }
            _presets.EndUpdate();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }
            base.OnFormClosing(e);
        }
    }

    public class AddPresetForm : Form
    {
        private readonly TextBox _project, _cwd, _command;
        private readonly CheckBox _matchHash;
        public string ProjectPath { get { return _project.Text.Trim(); } }
        public string Cwd { get { return _cwd.Text.Trim(); } }
        public string CommandText { get { return _command.Text.Trim(); } }
        public bool MatchHash { get { return _matchHash.Checked; } }

        public AddPresetForm(string defaultProject, string defaultCwd = null, string defaultCommand = null, bool defaultMatchHash = true)
        {
            Text = "预设自动批准命令（可修改规则内容和触发条件）";
            Width = 760; Height = 460; MinimumSize = new Size(700, 430);
            StartPosition = FormStartPosition.CenterScreen; TopMost = true;
            FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
            Font = new Font("Microsoft YaHei UI", 9.5f);

            int y = 16;
            AddLabel("项目目录：", 16, y);
            _project = new TextBox(); _project.SetBounds(120, y - 2, 600, 24); _project.Text = defaultProject ?? "";
            _project.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(_project); y += 34;

            AddLabel("工作目录：", 16, y);
            _cwd = new TextBox(); _cwd.SetBounds(120, y - 2, 600, 24); _cwd.Text = defaultCwd ?? "";
            _cwd.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(_cwd); y += 22;
            var hint = new Label(); hint.Text = "可留空，默认等于项目目录。作为 admin 执行时的工作目录。"; hint.ForeColor = Color.FromArgb(90, 96, 110);
            hint.SetBounds(120, y, 600, 20); Controls.Add(hint); y += 28;

            AddLabel("命令：", 16, y);
            _command = new TextBox(); _command.Multiline = true; _command.ScrollBars = ScrollBars.Vertical;
            _command.Font = new Font("Consolas", 10f);
            _command.Text = defaultCommand ?? "";
            _command.SetBounds(120, y - 2, 600, 130);
            _command.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
            Controls.Add(_command); y += 142;

            _matchHash = new CheckBox();
            _matchHash.AutoSize = false;
            _matchHash.SetBounds(120, y, 600, 24);
            _matchHash.Text = "匹配引用文件/程序的内容哈希（仅单条命令且引用了现有脚本/程序时可用；内联/拼接命令请取消勾选）";
            _matchHash.Checked = defaultMatchHash;
            Controls.Add(_matchHash); y += 26;
            var matchHint = new Label();
            matchHint.Text = "调试场景（反复编译/修改同一路径的 exe、脚本）可取消勾选：只按 项目 + 工作目录 + 完整命令文本匹配，文件内容变化仍自动批准。";
            matchHint.ForeColor = Color.FromArgb(90, 96, 110);
            matchHint.SetBounds(120, y, 600, 34); Controls.Add(matchHint); y += 40;

            var note = new Label();
            note.Text = "仅对 admin 生效，持久保存在 server.json。勾选哈希时按 项目 + 工作目录 + 命令文本 + 引用文件哈希；脚本/程序内容变化后预设自动失效并重新询问。";
            note.SetBounds(120, y, 600, 38); Controls.Add(note);

            var ok = new Button(); ok.Text = "保存"; ok.SetBounds(544, y + 48, 84, 32);
            ok.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            ok.Click += delegate
            {
                if (string.IsNullOrWhiteSpace(_project.Text)) { MessageBox.Show(this, "请填写项目目录。"); return; }
                if (string.IsNullOrWhiteSpace(_command.Text)) { MessageBox.Show(this, "请填写命令。"); return; }
                DialogResult = DialogResult.OK;
            };
            Controls.Add(ok);
            var cancel = new Button(); cancel.Text = "取消"; cancel.SetBounds(636, y + 48, 84, 32);
            cancel.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; };
            Controls.Add(cancel);
            AcceptButton = ok; CancelButton = cancel;
            Height = y + 150;
        }

        private void AddLabel(string text, int x, int y)
        {
            var l = new Label(); l.Text = text; l.SetBounds(x, y, 100, 22); Controls.Add(l);
        }
    }

    public class OutputLimitForm : Form
    {
        private readonly NumericUpDown _num;
        public int ValueKB { get { return (int)_num.Value; } }

        public OutputLimitForm(int currentKB)
        {
            Text = "输出捕获上限";
            Width = 460; Height = 220;
            StartPosition = FormStartPosition.CenterScreen; TopMost = true;
            FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
            Font = new Font("Microsoft YaHei UI", 9.5f);

            var lbl = new Label();
            lbl.Text = "每个输出流（stdout / stderr 各自）最大捕获大小（KB）：";
            lbl.SetBounds(16, 18, 420, 22);
            Controls.Add(lbl);
            _num = new NumericUpDown();
            _num.Minimum = 16; _num.Maximum = 16384; _num.Increment = 64;
            _num.Value = Math.Max(16, Math.Min(16384, currentKB));
            _num.SetBounds(16, 46, 140, 24);
            Controls.Add(_num);
            var hint = new Label();
            hint.Text = "范围 16–16384 KB，默认 256 KB，立即生效并保存到 server.json。\n超过上限时返回结果会带 truncated 标记和“已截断”提示；客户端不再二次截断。";
            hint.ForeColor = Color.FromArgb(90, 96, 110);
            hint.SetBounds(16, 80, 420, 42);
            Controls.Add(hint);

            var ok = new Button(); ok.Text = "保存"; ok.SetBounds(258, 140, 84, 32);
            ok.Click += delegate { DialogResult = DialogResult.OK; };
            Controls.Add(ok);
            var cancel = new Button(); cancel.Text = "取消"; cancel.SetBounds(350, 140, 84, 32);
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; };
            Controls.Add(cancel);
            AcceptButton = ok; CancelButton = cancel;
        }
    }

    public class SelfTestForm : Form
    {
        private readonly ServerState _state;
        private readonly TextBox _output;
        private readonly Label _summary;
        private readonly Button _btnRun;

        public SelfTestForm(ServerState state)
        {
            _state = state;
            Text = "OpenCode sudo - 自测";
            Width = 940; Height = 660; MinimumSize = new Size(760, 480);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9.5f);
            BackColor = Color.FromArgb(245, 246, 249);

            var root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill; root.ColumnCount = 1; root.RowCount = 4;
            root.Padding = new Padding(12); root.BackColor = BackColor;
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            Controls.Add(root);

            var info = new Label();
            info.AutoSize = false; info.Dock = DockStyle.Fill;
            info.Text = "自测会依次以 admin、system、trustedinstaller 身份运行服务器根目录下的脚本：\n" +
                "selftest-admin.cmd、selftest-system.cmd、selftest-trustedinstaller.cmd（whoami、whoami /user、组 SID、从 stdin 读入测试行并回显）。";
            root.Controls.Add(info, 0, 0);

            _summary = new Label();
            _summary.AutoSize = false; _summary.Dock = DockStyle.Fill;
            _summary.Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold);
            _summary.Text = "自测尚未运行";
            root.Controls.Add(_summary, 0, 1);

            _output = new TextBox();
            _output.Multiline = true; _output.ReadOnly = true; _output.ScrollBars = ScrollBars.Both; _output.WordWrap = false;
            _output.Font = new Font("Consolas", 9.5f);
            _output.BackColor = Color.White;
            _output.Dock = DockStyle.Fill;
            root.Controls.Add(_output, 0, 2);

            var bottom = new FlowLayoutPanel();
            bottom.Dock = DockStyle.Fill; bottom.FlowDirection = FlowDirection.LeftToRight; bottom.WrapContents = false;
            root.Controls.Add(bottom, 0, 3);

            _btnRun = new Button();
            _btnRun.Text = "重新自测"; _btnRun.Size = new Size(110, 32); _btnRun.Margin = new Padding(0, 4, 8, 0);
            _btnRun.Click += delegate { RunTests(); };
            bottom.Controls.Add(_btnRun);

            var close = new Button();
            close.Text = "关闭"; close.Size = new Size(90, 32); close.Margin = new Padding(0, 4, 0, 0);
            close.Click += delegate { Close(); };
            bottom.Controls.Add(close);

            Shown += delegate { RunTests(); };
        }

        private void RunTests()
        {
            _btnRun.Enabled = false;
            UseWaitCursor = true;
            _summary.Text = "正在自测，请稍候...";
            _output.Clear();
            Application.DoEvents();
            string dir = Path.GetDirectoryName(Application.ExecutablePath);
            var sb = new StringBuilder();
            int passed = 0;
            string[] identities = { "admin", "system", "trustedinstaller" };
            try
            {
                foreach (string identity in identities)
                {
                    string script = Path.Combine(dir, "selftest-" + identity + ".cmd");
                    sb.AppendLine("================ " + identity + " ================");
                    if (!File.Exists(script))
                    {
                        sb.AppendLine("[FAIL] 找不到自测脚本：" + script);
                        sb.AppendLine();
                        continue;
                    }
                    var req = new ExecRequest();
                    req.Project = dir; req.Cwd = dir; req.Identity = identity;
                    req.Command = "call \"" + script + "\"";
                    req.Reason = "tray selftest"; req.TimeoutMs = 30000; req.Stdin = "selftest-input-ok\r\n";
                    req.ClientSummary = "tray selftest";
                    ExecResult r = _state.Exec.Exec(req, null, delegate(string action, string detail)
                    {
                        _state.Audit("selftest_" + action, new Dictionary<string, object> { { "identity", identity }, { "detail", detail } });
                    });
                    _state.LogTokenResult(identity, req, r);

                    string stdout = r.Stdout ?? "";
                    string stderr = r.Stderr ?? "";
                    bool okBase = r.Ok && !r.TimedOut && r.ExitCode == 0;
                    bool ioOk = stdout.IndexOf("SELFTEST_BEGIN", StringComparison.Ordinal) >= 0 && stdout.IndexOf("SELFTEST_END", StringComparison.Ordinal) >= 0;
                    bool inputOk = stdout.IndexOf("INPUT=selftest-input-ok", StringComparison.Ordinal) >= 0;
                    bool whoamiOk = stdout.IndexOf("whoami:", StringComparison.OrdinalIgnoreCase) >= 0;
                    string marker = identity == "admin" ? "S-1-5-32-544" : (identity == "system" ? "S-1-5-18" : "S-1-5-80-956008885");
                    bool groupOk = stdout.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0;
                    bool pass = okBase && ioOk && inputOk && whoamiOk && groupOk;
                    if (pass) passed++;
                    sb.AppendLine((pass ? "[PASS]" : "[FAIL]") + " " + identity + "   exit=" + r.ExitCode + "  time=" + r.DurationMs + "ms"
                        + (string.IsNullOrEmpty(r.Error) ? "" : "  error=" + r.Error));
                    if (!r.Ok || !string.IsNullOrEmpty(r.Message)) sb.AppendLine("message: " + (r.Message ?? ""));
                    sb.AppendLine("checks: 启动/结束标记=" + (ioOk ? "OK" : "FAIL") + "  whoami=" + (whoamiOk ? "OK" : "FAIL")
                        + "  stdin回显=" + (inputOk ? "OK" : "FAIL") + "  身份/组SID(" + marker + ")=" + (groupOk ? "OK" : "FAIL"));
                    sb.AppendLine("--- stdout ---");
                    sb.AppendLine(stdout.Length > 4000 ? stdout.Substring(0, 4000) + "\n...[截断]" : stdout);
                    if (!string.IsNullOrEmpty(stderr))
                    {
                        sb.AppendLine("--- stderr ---");
                        sb.AppendLine(stderr.Length > 2000 ? stderr.Substring(0, 2000) + "\n...[截断]" : stderr);
                    }
                    sb.AppendLine();
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("自测异常：" + ex.Message);
            }
            finally
            {
                _output.Text = sb.ToString();
                _summary.Text = "自测完成：" + passed + "/" + identities.Length + " 通过";
                _summary.ForeColor = passed == identities.Length ? Color.FromArgb(20, 120, 50) : Color.FromArgb(170, 30, 30);
                _btnRun.Enabled = true;
                UseWaitCursor = false;
                _state.Audit("selftest", new Dictionary<string, object> { { "passed", passed }, { "total", identities.Length } });
            }
        }
    }

    public class StatusForm : Form
    {
        private readonly ServerState _state;
        private readonly Action _openTokens;
        private readonly Action _openSelfTest;
        private readonly ListView _projects;
        private readonly ListView _tasks;
        private readonly Label _lblServer, _lblTokens;
        private readonly Button _btnEdit, _btnRenew, _btnDisable, _btnRestore, _btnDelete, _btnUnlock;

        public StatusForm(ServerState state, Action openTokens, Action openSelfTest)
        {
            _state = state;
            _openTokens = openTokens;
            _openSelfTest = openSelfTest;
            Text = "OpenCode sudo-server";
            Width = 1100; Height = 700; MinimumSize = new Size(980, 620);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9.5f);
            BackColor = Color.FromArgb(245, 246, 249);
            ShowInTaskbar = true;

            var root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.ColumnCount = 1;
            root.RowCount = 4;
            root.Padding = new Padding(12);
            root.BackColor = BackColor;
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 74));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 48));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 52));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
            Controls.Add(root);

            // ---- header ----
            var header = new Panel();
            header.Dock = DockStyle.Fill;
            header.Margin = new Padding(0);
            root.Controls.Add(header, 0, 0);

            var title = new Label();
            title.Text = "OpenCode sudo-server";
            title.Font = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold);
            title.ForeColor = Color.FromArgb(32, 48, 72);
            title.SetBounds(4, 2, 400, 26);
            header.Controls.Add(title);

            _lblServer = new Label();
            _lblServer.AutoSize = false; _lblServer.AutoEllipsis = true;
            _lblServer.SetBounds(4, 30, 600, 20);
            header.Controls.Add(_lblServer);

            _lblTokens = new Label();
            _lblTokens.AutoSize = false; _lblTokens.AutoEllipsis = true;
            _lblTokens.SetBounds(4, 50, 600, 20);
            header.Controls.Add(_lblTokens);

            header.Resize += delegate
            {
                int w = Math.Max(200, header.ClientSize.Width - 8);
                _lblServer.Width = w;
                _lblTokens.Width = w;
            };

            // ---- projects ----
            var projectsBox = new GroupBox();
            projectsBox.Text = "项目配对码";
            projectsBox.Dock = DockStyle.Fill;
            projectsBox.Margin = new Padding(0, 2, 0, 6);
            projectsBox.Padding = new Padding(8, 4, 8, 6);
            root.Controls.Add(projectsBox, 0, 1);

            var pLayout = new TableLayoutPanel();
            pLayout.Dock = DockStyle.Fill;
            pLayout.ColumnCount = 1; pLayout.RowCount = 2;
            pLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            pLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
            projectsBox.Controls.Add(pLayout);

            _projects = new ListView();
            _projects.Dock = DockStyle.Fill;
            _projects.View = View.Details; _projects.FullRowSelect = true; _projects.GridLines = true;
            _projects.MultiSelect = false; _projects.HideSelection = false;
            _projects.Columns.Add("项目", 330); _projects.Columns.Add("配对码", 70); _projects.Columns.Add("状态", 60);
            _projects.Columns.Add("上次调用", 135); _projects.Columns.Add("自动批准条目", 100); _projects.Columns.Add("失败", 50);
            _projects.Columns.Add("TTL倒计时", 80); _projects.Columns.Add("client存活", 150);
            _projects.SelectedIndexChanged += delegate { UpdateButtons(); };
            pLayout.Controls.Add(_projects, 0, 0);

            var pButtons = new FlowLayoutPanel();
            pButtons.Dock = DockStyle.Fill;
            pButtons.FlowDirection = FlowDirection.LeftToRight;
            pButtons.WrapContents = false;
            pButtons.Padding = new Padding(0, 4, 0, 0);
            pLayout.Controls.Add(pButtons, 0, 1);

            _btnEdit = ToolButton(pButtons, "修改配对码", 104, delegate
            {
                using (var f = new SetKeyForm(SelectedProject)) if (f.ShowDialog() == DialogResult.OK) _state.SetProjectKey(f.ProjectPath, f.KeyValue);
                RefreshData();
            });
            _btnRenew = ToolButton(pButtons, "续期", 64, delegate
            {
                if (SelectedProject == null) return;
                using (var f = new RenewForm(SelectedProject, _state.GetCache(SelectedProject), _state.Config.settings.idleMinutes))
                    if (f.ShowDialog() == DialogResult.OK) _state.Renew(SelectedProject, f.KeepCache);
                RefreshData();
            });
            _btnDisable = ToolButton(pButtons, "禁用", 64, delegate
            {
                if (SelectedProject == null) return;
                _state.Disable(SelectedProject); RefreshData();
            });
            _btnRestore = ToolButton(pButtons, "恢复", 64, delegate
            {
                if (SelectedProject != null) { _state.Renew(SelectedProject, true); RefreshData(); }
            });
            _btnDelete = ToolButton(pButtons, "删除", 64, delegate
            {
                if (SelectedProject == null) return;
                if (MessageBox.Show("删除项目 " + SelectedProject + " 的配对码？\n删除后该项目需要重新设置配对码，相关自动批准条目也会一并清空。", "OpenCode sudo",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                { _state.Destroy(SelectedProject); RefreshData(); }
            });
            ToolButton(pButtons, "查看规则", 80, delegate { if (_openTokens != null) _openTokens(); });
            _btnUnlock = ToolButton(pButtons, "清除失败锁", 92, delegate
            {
                if (SelectedProject != null) { _state.UnlockFailures(SelectedProject); RefreshData(); }
            });
            ToolButton(pButtons, "令牌管理", 84, delegate { if (_openTokens != null) _openTokens(); });
            ToolButton(pButtons, "自测...", 70, delegate { if (_openSelfTest != null) _openSelfTest(); });
            ToolButton(pButtons, "输出上限...", 96, delegate
            {
                using (var f = new OutputLimitForm(_state.Config.settings.maxOutputKB))
                {
                    if (f.ShowDialog() == DialogResult.OK) { _state.SetMaxOutputKB(f.ValueKB); RefreshData(); }
                }
            });

            // ---- running tasks ----
            var tasksBox = new GroupBox();
            tasksBox.Text = "运行中的任务（结束将终止整个进程树）";
            tasksBox.Dock = DockStyle.Fill;
            tasksBox.Margin = new Padding(0, 0, 0, 6);
            tasksBox.Padding = new Padding(8, 4, 8, 6);
            root.Controls.Add(tasksBox, 0, 2);

            _tasks = new ListView();
            _tasks.Dock = DockStyle.Fill;
            _tasks.View = View.Details; _tasks.FullRowSelect = true; _tasks.GridLines = true;
            _tasks.MultiSelect = false; _tasks.HideSelection = false;
            _tasks.Columns.Add("ID", 46); _tasks.Columns.Add("身份", 118); _tasks.Columns.Add("PID", 60); _tasks.Columns.Add("项目", 250);
            _tasks.Columns.Add("开始时间", 90); _tasks.Columns.Add("命令", 480);
            tasksBox.Controls.Add(_tasks);

            // ---- bottom bar ----
            var bottom = new Panel();
            bottom.Dock = DockStyle.Fill;
            bottom.Margin = new Padding(0);
            root.Controls.Add(bottom, 0, 3);

            var bEndSel = new Button();
            bEndSel.Text = "结束所选"; bEndSel.SetBounds(2, 8, 88, 30);
            bEndSel.Click += delegate
            {
                if (_tasks.SelectedItems.Count == 0) return;
                string id = Convert.ToString(_tasks.SelectedItems[0].Tag);
                bool ok = _state.Exec.KillTask(id);
                _state.Audit("kill_task", new Dictionary<string, object> { { "id", id }, { "ok", ok } });
                RefreshData();
            };
            bottom.Controls.Add(bEndSel);

            var bEndAll = new Button();
            bEndAll.Text = "结束全部"; bEndAll.SetBounds(96, 8, 88, 30);
            bEndAll.Click += delegate
            {
                int n = _state.Exec.KillAll();
                _state.Audit("kill_all", new Dictionary<string, object> { { "killed", n } });
                RefreshData();
            };
            bottom.Controls.Add(bEndAll);

            var keep = new CheckBox();
            keep.Text = "client 断开时保留任务继续运行（默认：断开即结束整个进程树）";
            keep.AutoSize = false;
            keep.SetBounds(200, 11, 540, 24);
            keep.Checked = _state.Config.settings.keepRunningOnDisconnect;
            keep.CheckedChanged += delegate
            {
                _state.Config.settings.keepRunningOnDisconnect = keep.Checked;
                ExecEngine.KeepRunningOnDisconnect = keep.Checked;
                _state.SaveConfig();
                _state.Audit("settings", new Dictionary<string, object> { { "keepRunningOnDisconnect", keep.Checked } });
            };
            bottom.Controls.Add(keep);

            var bRefresh = new Button();
            bRefresh.Text = "刷新"; bRefresh.SetBounds(844, 8, 70, 30);
            bRefresh.Click += delegate { RefreshData(); };
            bottom.Controls.Add(bRefresh);

            var bClose = new Button();
            bClose.Text = "关闭"; bClose.SetBounds(920, 8, 70, 30);
            bClose.Click += delegate { Hide(); };
            bottom.Controls.Add(bClose);

            bottom.Resize += delegate
            {
                bClose.Left = Math.Max(0, bottom.ClientSize.Width - bClose.Width - 2);
                bRefresh.Left = bClose.Left - bRefresh.Width - 6;
            };

            RefreshData();
        }

        private static Button ToolButton(FlowLayoutPanel host, string text, int width, EventHandler onClick)
        {
            var b = new Button();
            b.Text = text;
            b.Size = new Size(width, 30);
            b.Margin = new Padding(0, 0, 6, 0);
            b.UseVisualStyleBackColor = true;
            b.Click += onClick;
            host.Controls.Add(b);
            return b;
        }

        private string SelectedProject
        {
            get
            {
                if (_projects.SelectedItems.Count == 0) return null;
                return Convert.ToString(_projects.SelectedItems[0].Tag);
            }
        }

        private void UpdateButtons()
        {
            ProjectConfig pc = null;
            string p = SelectedProject;
            if (p != null) _state.FindProject(p, out pc);
            bool has = pc != null;
            _btnRenew.Enabled = has && pc.enabled;
            _btnDisable.Enabled = has && pc.enabled;
            _btnRestore.Enabled = has && !pc.enabled;
            _btnDelete.Enabled = has;
            _btnUnlock.Enabled = has && pc.locked;
            _btnEdit.Enabled = true;
        }

        public void RefreshData()
        {
            if (IsDisposed) return;
            string sel = SelectedProject;
            _projects.BeginUpdate();
            _projects.Items.Clear();
            List<KeyValuePair<string, ProjectConfig>> list = new List<KeyValuePair<string, ProjectConfig>>();
            foreach (KeyValuePair<string, ProjectConfig> kv in _state.Config.projects) list.Add(kv);
            list.Sort(delegate(KeyValuePair<string, ProjectConfig> a, KeyValuePair<string, ProjectConfig> b) { return string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase); });
            foreach (KeyValuePair<string, ProjectConfig> kv in list)
            {
                ProjectConfig pc = kv.Value;
                string status = pc.locked ? "已锁定" : (!pc.enabled ? "已禁用" : "启用");
                var it = new ListViewItem(kv.Key);
                it.Tag = kv.Key;
                it.SubItems.Add(pc.key);
                it.SubItems.Add(status);
                it.SubItems.Add(FormatLastCall(pc.lastCall));
                it.SubItems.Add((_state.GetCache(kv.Key).Count + _state.GetPresets(kv.Key).Count).ToString(CultureInfo.InvariantCulture));
                it.SubItems.Add(pc.failures.ToString(CultureInfo.InvariantCulture));
                it.SubItems.Add(FormatTtl(pc));
                it.SubItems.Add(_state.GetClientStatus(kv.Key));
                if (pc.locked) it.ForeColor = Color.FromArgb(170, 30, 30);
                else if (!pc.enabled) it.ForeColor = Color.FromArgb(150, 90, 0);
                _projects.Items.Add(it);
                if (sel != null && string.Equals(sel, kv.Key, StringComparison.OrdinalIgnoreCase)) it.Selected = true;
            }
            _projects.EndUpdate();

            _tasks.BeginUpdate();
            _tasks.Items.Clear();
            foreach (TaskInfo t in _state.Exec.SnapshotTasks())
            {
                var it = new ListViewItem(t.Id);
                it.Tag = t.Id;
                it.SubItems.Add(DisplayIdentity(t.Identity));
                it.SubItems.Add(t.Pid.ToString(CultureInfo.InvariantCulture));
                it.SubItems.Add(t.Project);
                it.SubItems.Add(t.Started.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
                it.SubItems.Add(t.Command);
                _tasks.Items.Add(it);
            }
            _tasks.EndUpdate();

            PrivilegeEngine eng = _state.Exec.Engine;
            string adminText = eng.Elevated ? "已解锁" : "未解锁";
            string sysText = eng.SystemReadyNow ? "可获取" : (eng.SystemError != null ? "不可获取" : "待检测");
            string tiText = (eng.TiReadyNow || eng.TiParentUsed) ? "可获取" : ((eng.TiError != null && eng.TiFallbackError != null) ? "不可获取" : "待检测");
            _lblServer.Text = "当前状态：admin " + adminText + "    system " + sysText + "    trustedinstaller " + tiText
                + "    SeDebug " + (eng.SeDebugEnabled ? "已启用" : "未启用");
            _lblTokens.Text = "运行中任务：" + _state.Exec.SnapshotTasks().Count + "    已连接的客户端：" + _state.GetConnectedClientCount()
                + "    （空闲自动禁用 " + _state.Config.settings.idleMinutes + " 分钟）";
            UpdateButtons();
        }

        private static string DisplayIdentity(string id)
        {
            if (id == "admin") return "admin";
            if (id == "system") return "system";
            if (id == "trustedinstaller") return "trustedinstaller（实验性）";
            return id;
        }

        private string FormatTtl(ProjectConfig pc)
        {
            if (!pc.enabled) return "已禁用";
            DateTime last;
            if (!ServerState.TryParseTime(pc.lastCall, out last)) return "00:00";
            TimeSpan remain = last.ToUniversalTime().AddMinutes(_state.Config.settings.idleMinutes) - DateTime.UtcNow;
            if (remain <= TimeSpan.Zero) return "00:00";
            int mins = (int)Math.Floor(remain.TotalMinutes);
            return mins.ToString("00", CultureInfo.InvariantCulture) + ":" + remain.Seconds.ToString("00", CultureInfo.InvariantCulture);
        }

        private static string FormatLastCall(string s)
        {
            DateTime t;
            if (ServerState.TryParseTime(s, out t)) return t.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            return "-";
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }
            base.OnFormClosing(e);
        }
    }
}
