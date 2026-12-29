using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace OpenCodeSudo
{
    public static class AppPaths
    {
        public static string Root = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OPENCODE_SUDO_HOME"))
            ? Environment.GetEnvironmentVariable("OPENCODE_SUDO_HOME")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "opencode", "sudo");
        public static string ConfigPath { get { return Path.Combine(Root, "server.json"); } }
        public static string AuditPath { get { return Path.Combine(Root, "audit.jsonl"); } }
        public static string LogDir { get { return Path.Combine(Root, "logs"); } }
        public static void Ensure()
        {
            try { Directory.CreateDirectory(Root); Directory.CreateDirectory(LogDir); } catch { }
        }
        public static string Normalize(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            try
            {
                string full = Path.GetFullPath(path);
                if (full.Length > 3) full = full.TrimEnd('\\', '/');
                return full;
            }
            catch { return path.Trim(); }
        }
    }

    public class ProjectConfig
    {
        public string key { get; set; }
        public bool enabled { get; set; }
        public string lastCall { get; set; }
        public int failures { get; set; }
        public bool locked { get; set; }
        public ProjectConfig() { key = ""; enabled = true; lastCall = ""; }
    }

    public class SettingsConfig
    {
        public int idleMinutes { get; set; }
        public bool keepRunningOnDisconnect { get; set; }
        public int maxOutputKB { get; set; } // per stream (stdout and stderr each), 16..16384, default 256
        public SettingsConfig() { idleMinutes = 15; keepRunningOnDisconnect = false; maxOutputKB = 256; }
    }

    public class PresetCommand
    {
        public string project { get; set; }
        public string cwd { get; set; }
        public string command { get; set; }
        public string cacheKey { get; set; }
        public bool matchHash { get; set; }
        public string createdAt { get; set; }
        public PresetCommand() { project = ""; cwd = ""; command = ""; cacheKey = ""; matchHash = true; createdAt = ""; }
    }

    public class ServerConfig
    {
        public Dictionary<string, ProjectConfig> projects { get; set; }
        public SettingsConfig settings { get; set; }
        public List<PresetCommand> presets { get; set; }
        public ServerConfig()
        {
            projects = new Dictionary<string, ProjectConfig>(StringComparer.OrdinalIgnoreCase);
            settings = new SettingsConfig();
            presets = new List<PresetCommand>();
        }
    }

    public class AdminCacheEntry
    {
        public string Project;
        public string CacheKey;   // strict key including referenced file hashes (may be null)
        public string TextKey;    // key based only on identity + cwd + command text
        public bool MatchHash;    // true: require CacheKey match; false: match TextKey (debug loop at same path)
        public string Identity;
        public string Command;
        public string Cwd;
        public DateTime CreatedAt;
    }

    public class ApprovalRequest
    {
        public string Project;
        public string Identity;
        public string Command;
        public string Cwd;
        public string Reason;
        public string ClientSummary;
        public bool Cacheable;
        public bool CacheHit;
    }

    public enum ApprovalDecision { Deny, AllowOnce, AllowRemember, AllowRememberNoHash }

    public class DisabledAttempt
    {
        public string Project;
        public string Key;
        public string ClientSummary;
        public DateTime When;
        public int Count;
    }

    public interface IUiHost
    {
        ApprovalDecision RequestApproval(ApprovalRequest req);
        void NotifyDisabledAttempt(DisabledAttempt attempt);
        void NotifyStateChanged();
    }

    public class ClientRuntime
    {
        public int Pid;
        public DateTime StartTime;
        public DateTime LastSeen;
    }

    public class ServerState
    {
        private readonly object _lock = new object();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
        public ServerConfig Config;
        public readonly ExecEngine Exec;
        public IUiHost Ui;
        private readonly List<AdminCacheEntry> _cache = new List<AdminCacheEntry>();
        private readonly Dictionary<string, List<ClientRuntime>> _clients = new Dictionary<string, List<ClientRuntime>>(StringComparer.OrdinalIgnoreCase);

        public ServerState(PrivilegeEngine engine)
        {
            Exec = new ExecEngine(engine);
            LoadConfig();
        }

        private void LoadConfig()
        {
            AppPaths.Ensure();
            try
            {
                if (File.Exists(AppPaths.ConfigPath))
                {
                    string txt = File.ReadAllText(AppPaths.ConfigPath, Encoding.UTF8);
                    if (!string.IsNullOrWhiteSpace(txt))
                    {
                        Config = _json.Deserialize<ServerConfig>(txt) ?? new ServerConfig();
                        if (Config.projects == null) Config.projects = new Dictionary<string, ProjectConfig>(StringComparer.OrdinalIgnoreCase);
                        if (Config.settings == null) Config.settings = new SettingsConfig();
                        if (Config.presets == null) Config.presets = new List<PresetCommand>();
                    }
                    else Config = new ServerConfig();
                }
                else Config = new ServerConfig();
            }
            catch
            {
                Config = new ServerConfig();
            }
            if (Config.settings.idleMinutes <= 0) Config.settings.idleMinutes = 15;
            if (Config.settings.maxOutputKB <= 0) Config.settings.maxOutputKB = 256;
            if (Config.settings.maxOutputKB < 16) Config.settings.maxOutputKB = 16;
            if (Config.settings.maxOutputKB > 16384) Config.settings.maxOutputKB = 16384;
            ExecEngine.KeepRunningOnDisconnect = Config.settings.keepRunningOnDisconnect;
            ExecEngine.MaxCaptureBytes = Config.settings.maxOutputKB * 1024;

            // Anything stale at startup (if the idle window has already passed) starts disabled.
            bool changed = false;
            foreach (KeyValuePair<string, ProjectConfig> kv in Config.projects)
            {
                if (kv.Value.enabled && IsStale(kv.Value.lastCall))
                {
                    kv.Value.enabled = false;
                    changed = true;
                }
            }
            if (changed) SaveConfig();
        }

        public void SetMaxOutputKB(int kb)
        {
            if (kb < 16) kb = 16;
            if (kb > 16384) kb = 16384;
            lock (_lock)
            {
                Config.settings.maxOutputKB = kb;
                ExecEngine.MaxCaptureBytes = kb * 1024;
                SaveConfig();
            }
            Audit("settings", new Dictionary<string, object> { { "maxOutputKB", kb } });
            if (Ui != null) Ui.NotifyStateChanged();
        }

        public void SaveConfig()
        {
            lock (_lock)
            {
                try
                {
                    AppPaths.Ensure();
                    string tmp = AppPaths.ConfigPath + ".tmp";
                    File.WriteAllText(tmp, _json.Serialize(Config), new UTF8Encoding(false));
                    if (File.Exists(AppPaths.ConfigPath)) File.Delete(AppPaths.ConfigPath);
                    File.Move(tmp, AppPaths.ConfigPath);
                }
                catch { }
            }
        }

        public static bool TryParseTime(string s, out DateTime t)
        {
            t = DateTime.MinValue;
            if (string.IsNullOrEmpty(s)) return false;
            return DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out t);
        }

        public void Audit(string action, Dictionary<string, object> fields)
        {
            try
            {
                AppPaths.Ensure();
                var d = new Dictionary<string, object>();
                d["ts"] = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);
                d["action"] = action;
                if (fields != null) foreach (KeyValuePair<string, object> kv in fields) d[kv.Key] = kv.Value;
                string line = _json.Serialize(d);
                lock (_lock) File.AppendAllText(AppPaths.AuditPath, line + "\n", new UTF8Encoding(false));
            }
            catch { }
        }

        // ---- client liveness (runtime only; a client stays "online" while its process that paired is alive) ----

        public void NoteClient(string project, int pid)
        {
            if (string.IsNullOrEmpty(project) || pid <= 0) return;
            DateTime start = DateTime.MinValue;
            try { using (Process p = Process.GetProcessById(pid)) start = p.StartTime; } catch { }
            lock (_lock)
            {
                List<ClientRuntime> list;
                if (!_clients.TryGetValue(project, out list)) { list = new List<ClientRuntime>(); _clients[project] = list; }
                ClientRuntime found = null;
                foreach (ClientRuntime c in list) if (c.Pid == pid) { found = c; break; }
                if (found == null)
                {
                    found = new ClientRuntime();
                    found.Pid = pid;
                    found.StartTime = start;
                    list.Add(found);
                    if (list.Count > 16) list.RemoveAt(0);
                }
                else if (start != DateTime.MinValue) found.StartTime = start;
                found.LastSeen = DateTime.Now;
            }
        }

        private static bool IsClientAlive(ClientRuntime c)
        {
            try
            {
                using (Process p = Process.GetProcessById(c.Pid))
                {
                    if (p.HasExited) return false;
                    if (c.StartTime != DateTime.MinValue)
                    {
                        try { if (Math.Abs((p.StartTime - c.StartTime).TotalSeconds) > 2) return false; }
                        catch { return false; }
                    }
                    return true;
                }
            }
            catch { return false; }
        }

        public string GetClientStatus(string project)
        {
            lock (_lock)
            {
                List<ClientRuntime> list;
                if (!_clients.TryGetValue(project, out list) || list.Count == 0) return "无连接";
                var live = new List<string>();
                int lastDeadPid = 0;
                DateTime lastSeen = DateTime.MinValue;
                foreach (ClientRuntime c in list)
                {
                    if (IsClientAlive(c)) live.Add(c.Pid.ToString(CultureInfo.InvariantCulture));
                    else if (c.LastSeen >= lastSeen) { lastSeen = c.LastSeen; lastDeadPid = c.Pid; }
                }
                if (live.Count > 0) return "在线 PID " + string.Join(",", live.ToArray());
                if (lastDeadPid > 0) return "离线 (上次 PID " + lastDeadPid + ")";
                return "无连接";
            }
        }

        public string FindProject(string path, out ProjectConfig pc)
        {
            pc = null;
            if (string.IsNullOrEmpty(path)) return "";
            string norm = AppPaths.Normalize(path);
            lock (_lock)
            {
                foreach (KeyValuePair<string, ProjectConfig> kv in Config.projects)
                {
                    if (string.Equals(AppPaths.Normalize(kv.Key), norm, StringComparison.OrdinalIgnoreCase))
                    {
                        pc = kv.Value;
                        return kv.Key;
                    }
                }
            }
            return norm;
        }

        public bool IsActive(string project)
        {
            ProjectConfig pc;
            FindProject(project, out pc);
            lock (_lock) return pc != null && pc.enabled && !pc.locked;
        }

        public string Authenticate(string path, string key, string clientSummary, out string error, out string message)
        {
            error = null; message = null;
            ProjectConfig pc;
            string canonical = FindProject(path, out pc);
            if (pc == null)
            {
                error = "unconfigured";
                message = "该项目还没有在 sudo-server 托盘中设置配对码。请用户在托盘菜单「状态 / 任务」或右键菜单中为项目 " + canonical + " 设置一个 6 位配对码。";
                Audit("auth_unconfigured", new Dictionary<string, object> { { "project", canonical }, { "client", clientSummary } });
                return null;
            }
            lock (_lock)
            {
                if (pc.locked)
                {
                    error = "locked";
                    message = "该配对码因多次输入错误已被锁定，请在 sudo-server 托盘中解除锁定。";
                    Audit("auth_locked", new Dictionary<string, object> { { "project", canonical }, { "client", clientSummary } });
                    return null;
                }
                if (!string.Equals(pc.key, key ?? "", StringComparison.Ordinal))
                {
                    pc.failures++;
                    if (pc.failures >= 5) pc.locked = true;
                    SaveConfig();
                    int remaining = Math.Max(0, 5 - pc.failures);
                    error = pc.locked ? "locked" : "bad_key";
                    message = pc.locked ? "配对码连续错误 5 次，已锁定，请在 sudo-server 托盘中解除。" : "配对码错误，还可尝试 " + remaining + " 次。";
                    Audit("auth_bad_key", new Dictionary<string, object> { { "project", canonical }, { "client", clientSummary }, { "failures", pc.failures } });
                    return null;
                }
                pc.failures = 0;
                ExpireIfIdle(canonical, pc);
                if (!pc.enabled)
                {
                    error = "disabled";
                    message = "配对码 " + pc.key + " 已因空闲被禁用。已通知 sudo-server 托盘，请用户在托盘中选择「解除禁用并续期」或「销毁配对码」。";
                    Audit("auth_disabled", new Dictionary<string, object> { { "project", canonical }, { "client", clientSummary } });
                    if (Ui != null) Ui.NotifyDisabledAttempt(new DisabledAttempt { Project = canonical, Key = pc.key, ClientSummary = clientSummary, When = DateTime.Now });
                    return null;
                }
                pc.lastCall = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);
                SaveConfig();
                Audit("auth_ok", new Dictionary<string, object> { { "project", canonical }, { "client", clientSummary } });
                if (Ui != null) Ui.NotifyStateChanged();
                return canonical;
            }
        }

        private bool IsStale(string lastCall)
        {
            DateTime last;
            if (!TryParseTime(lastCall, out last)) return true;
            return DateTime.UtcNow - last.ToUniversalTime() > TimeSpan.FromMinutes(Config.settings.idleMinutes);
        }

        private void ExpireIfIdle(string project, ProjectConfig pc)
        {
            if (pc.enabled && IsStale(pc.lastCall))
            {
                pc.enabled = false;
                SaveConfig();
            }
        }

        public List<string> ExpireIdleProjects()
        {
            var expired = new List<string>();
            lock (_lock)
            {
                foreach (KeyValuePair<string, ProjectConfig> kv in Config.projects)
                {
                    if (kv.Value.enabled && IsStale(kv.Value.lastCall))
                    {
                        kv.Value.enabled = false;
                        expired.Add(kv.Key);
                    }
                }
                if (expired.Count > 0) SaveConfig();
            }
            if (expired.Count > 0 && Ui != null) Ui.NotifyStateChanged();
            return expired;
        }

        public bool IsCacheHit(string project, string identity, string cacheKey, string textKey)
        {
            lock (_lock)
            {
                foreach (AdminCacheEntry e in _cache)
                {
                    if (!string.Equals(e.Project, project, StringComparison.OrdinalIgnoreCase) || e.Identity != identity) continue;
                    if (e.MatchHash)
                    {
                        if (cacheKey != null && e.CacheKey == cacheKey) return true;
                    }
                    else
                    {
                        if (textKey != null && e.TextKey == textKey) return true;
                    }
                }
            }
            return false;
        }

        // ---- user-preset admin commands (persisted in server.json; only identity=admin) ----

        public List<PresetCommand> GetPresets(string project)
        {
            lock (_lock)
            {
                var l = new List<PresetCommand>();
                foreach (PresetCommand p in Config.presets)
                    if (project == null || string.Equals(AppPaths.Normalize(p.project), AppPaths.Normalize(project), StringComparison.OrdinalIgnoreCase)) l.Add(p);
                return l;
            }
        }

        public bool IsPresetHit(string project, string identity, string command, string cwd, string cacheKey)
        {
            if (identity != "admin") return false;
            string cwdNorm = AppPaths.Normalize(cwd);
            lock (_lock)
            {
                foreach (PresetCommand p in Config.presets)
                {
                    if (!string.Equals(AppPaths.Normalize(p.project), AppPaths.Normalize(project), StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.Equals(p.command, command, StringComparison.Ordinal)) continue;
                    if (!string.Equals(AppPaths.Normalize(p.cwd), cwdNorm, StringComparison.OrdinalIgnoreCase)) continue;
                    if (p.matchHash)
                    {
                        // Strict: cacheKey covers command text, cwd, cmd.exe hash and referenced script/executable hashes;
                        // if a referenced file changed, the stored key no longer matches and approval is asked again.
                        if (cacheKey == null) continue; // referenced file missing/unreadable: can't verify content
                        if (string.Equals(p.cacheKey, cacheKey, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                    else
                    {
                        // Text-only preset: exact command text + cwd + project. Used for debug loops where the same
                        // executable/script path is rebuilt repeatedly and its content hash keeps changing.
                        return true;
                    }
                }
            }
            return false;
        }

        public string AddPreset(string project, string command, string cwd, bool matchHash, out PresetCommand added)
        {
            added = null;
            string canonical = AppPaths.Normalize(project);
            if (string.IsNullOrEmpty(canonical)) return "项目路径不能为空";
            if (string.IsNullOrWhiteSpace(command)) return "命令不能为空";
            string cwdNorm = string.IsNullOrWhiteSpace(cwd) ? canonical : AppPaths.Normalize(cwd);
            if (matchHash && !IsHashApplicable(command, cwdNorm))
                return "该命令是内联命令/多命令拼接，或没有引用可校验的现有脚本/程序文件，哈希匹配没有意义。请取消勾选“匹配引用文件/程序的内容哈希”，改用仅命令文本匹配。";
            string cacheKey = matchHash ? ComputeCacheKey("admin", command, cwdNorm) : ComputeTextKey("admin", command, cwdNorm);
            if (matchHash && cacheKey == null) return "命令引用了不存在或无法读取的文件，无法校验内容。请先把文件放到该路径，或取消勾选“匹配引用文件哈希”改为仅按命令文本匹配。";
            lock (_lock)
            {
                foreach (PresetCommand p in Config.presets)
                {
                    if (string.Equals(AppPaths.Normalize(p.project), canonical, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(p.command, command, StringComparison.Ordinal)
                        && string.Equals(AppPaths.Normalize(p.cwd), cwdNorm, StringComparison.OrdinalIgnoreCase))
                    {
                        if (p.matchHash != matchHash)
                        {
                            p.matchHash = matchHash;
                            p.cacheKey = cacheKey;
                            added = p;
                            SaveConfig();
                            Audit("preset_update_match", new Dictionary<string, object> { { "project", canonical }, { "command", command }, { "matchHash", matchHash } });
                            if (Ui != null) Ui.NotifyStateChanged();
                            return null;
                        }
                        added = p;
                        return null; // already present
                    }
                }
                var np = new PresetCommand();
                np.project = canonical; np.cwd = cwdNorm; np.command = command; np.cacheKey = cacheKey; np.matchHash = matchHash;
                np.createdAt = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);
                Config.presets.Add(np);
                added = np;
                SaveConfig();
            }
            Audit("preset_add", new Dictionary<string, object> { { "project", canonical }, { "command", command }, { "cwd", cwdNorm }, { "matchHash", matchHash } });
            if (Ui != null) Ui.NotifyStateChanged();
            return null;
        }

        public bool RemovePreset(PresetCommand preset)
        {
            if (preset == null) return false;
            bool removed;
            lock (_lock)
            {
                removed = Config.presets.Remove(preset);
                if (removed) SaveConfig();
            }
            if (removed)
            {
                Audit("preset_remove", new Dictionary<string, object> { { "project", preset.project }, { "command", preset.command } });
                if (Ui != null) Ui.NotifyStateChanged();
            }
            return removed;
        }

        public int GetConnectedClientCount()
        {
            lock (_lock)
            {
                var live = new HashSet<int>();
                foreach (KeyValuePair<string, List<ClientRuntime>> kv in _clients)
                    foreach (ClientRuntime c in kv.Value)
                        if (IsClientAlive(c)) live.Add(c.Pid);
                return live.Count;
            }
        }

        public void Remember(string project, string identity, string cacheKey, string textKey, bool matchHash, ExecRequest req)
        {
            lock (_lock)
            {
                foreach (AdminCacheEntry e in _cache)
                {
                    if (!string.Equals(e.Project, project, StringComparison.OrdinalIgnoreCase) || e.Identity != identity) continue;
                    if (e.MatchHash == matchHash && (matchHash ? e.CacheKey == cacheKey : e.TextKey == textKey)) return;
                }
                _cache.Add(new AdminCacheEntry { Project = project, Identity = identity, CacheKey = cacheKey, TextKey = textKey, MatchHash = matchHash, Command = req.Command, Cwd = req.Cwd, CreatedAt = DateTime.Now });
            }
            Audit("admin_cache_add", new Dictionary<string, object> { { "project", project }, { "command", req.Command }, { "cwd", req.Cwd }, { "matchHash", matchHash } });
            if (Ui != null) Ui.NotifyStateChanged();
        }

        public List<AdminCacheEntry> GetCache(string project)
        {
            lock (_lock)
            {
                var l = new List<AdminCacheEntry>();
                foreach (AdminCacheEntry e in _cache)
                    if (project == null || string.Equals(e.Project, project, StringComparison.OrdinalIgnoreCase)) l.Add(e);
                return l;
            }
        }

        public bool RemoveCacheEntry(AdminCacheEntry entry)
        {
            if (entry == null) return false;
            bool removed;
            lock (_lock) removed = _cache.Remove(entry);
            if (removed)
            {
                Audit("admin_cache_remove", new Dictionary<string, object> { { "project", entry.Project }, { "identity", entry.Identity }, { "matchHash", entry.MatchHash } });
                if (Ui != null) Ui.NotifyStateChanged();
            }
            return removed;
        }

        // One log file per identity (token): logs/admin.log, logs/system.log, logs/trustedinstaller.log.
        // Each line records the token/identity, the executed command and at most 100 characters of returned output.
        public void LogTokenResult(string identity, ExecRequest req, ExecResult r)
        {
            try
            {
                AppPaths.Ensure();
                string output = "";
                if (r != null)
                {
                    if (!string.IsNullOrEmpty(r.Stdout)) output = r.Stdout;
                    if (!string.IsNullOrEmpty(r.Stderr)) output += (output.Length > 0 ? "\n" : "") + r.Stderr;
                    if (output.Length == 0 && !string.IsNullOrEmpty(r.Message)) output = r.Message;
                }
                output = (output ?? "").Trim();
                if (output.Length > 100) output = output.Substring(0, 100);
                var d = new Dictionary<string, object>();
                d["ts"] = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);
                d["token"] = identity;
                d["project"] = req != null ? req.Project : "";
                d["command"] = req != null ? req.Command : "";
                d["cwd"] = req != null ? req.Cwd : "";
                d["ok"] = r != null && r.Ok;
                d["error"] = r != null ? r.Error : null;
                d["exitCode"] = r != null ? r.ExitCode : 0;
                d["durationMs"] = r != null ? r.DurationMs : 0;
                d["outputPreview"] = output;
                string file = Path.Combine(AppPaths.LogDir, identity + ".log");
                lock (_lock) File.AppendAllText(file, _json.Serialize(d) + "\n", new UTF8Encoding(false));
            }
            catch { }
        }

        public int ClearCache(string project)
        {
            lock (_lock)
            {
                int n = _cache.RemoveAll(delegate(AdminCacheEntry e) { return project == null || string.Equals(e.Project, project, StringComparison.OrdinalIgnoreCase); });
                if (n > 0) Audit("admin_cache_clear", new Dictionary<string, object> { { "project", project ?? "*" }, { "count", n } });
                if (n > 0 && Ui != null) Ui.NotifyStateChanged();
                return n;
            }
        }

        public void SetProjectKey(string path, string key)
        {
            string canonical = AppPaths.Normalize(path);
            lock (_lock)
            {
                ProjectConfig pc;
                string existing = FindProject(canonical, out pc);
                bool keyChanged = pc != null && pc.key != key;
                if (pc == null)
                {
                    pc = new ProjectConfig();
                    Config.projects[canonical] = pc;
                }
                pc.key = key;
                pc.enabled = true;
                pc.locked = false;
                pc.failures = 0;
                pc.lastCall = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);
                if (keyChanged)
                {
                    _cache.RemoveAll(delegate(AdminCacheEntry e) { return string.Equals(e.Project, canonical, StringComparison.OrdinalIgnoreCase); });
                    _clients.Remove(canonical);
                }
                SaveConfig();
            }
            Audit("project_set_key", new Dictionary<string, object> { { "project", canonical } });
            if (Ui != null) Ui.NotifyStateChanged();
        }

        public void Renew(string project, bool keepCache)
        {
            ProjectConfig pc;
            string canonical = FindProject(project, out pc);
            if (pc == null) return;
            lock (_lock)
            {
                pc.enabled = true;
                pc.lastCall = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);
                if (!keepCache) _cache.RemoveAll(delegate(AdminCacheEntry e) { return string.Equals(e.Project, canonical, StringComparison.OrdinalIgnoreCase); });
                SaveConfig();
            }
            Audit("project_renew", new Dictionary<string, object> { { "project", canonical }, { "keep_cache", keepCache } });
            if (Ui != null) Ui.NotifyStateChanged();
        }

        public void Disable(string project)
        {
            ProjectConfig pc;
            string canonical = FindProject(project, out pc);
            if (pc == null) return;
            lock (_lock) { pc.enabled = false; SaveConfig(); }
            Audit("project_disable", new Dictionary<string, object> { { "project", canonical } });
            if (Ui != null) Ui.NotifyStateChanged();
        }

        public void UnlockFailures(string project)
        {
            ProjectConfig pc;
            string canonical = FindProject(project, out pc);
            if (pc == null) return;
            lock (_lock) { pc.locked = false; pc.failures = 0; SaveConfig(); }
            Audit("project_unlock", new Dictionary<string, object> { { "project", canonical } });
            if (Ui != null) Ui.NotifyStateChanged();
        }

        public void Destroy(string project)
        {
            ProjectConfig pc;
            string canonical = FindProject(project, out pc);
            if (pc == null) return;
            lock (_lock)
            {
                pc = null;
                string realKey = null;
                foreach (KeyValuePair<string, ProjectConfig> kv in Config.projects)
                    if (string.Equals(AppPaths.Normalize(kv.Key), AppPaths.Normalize(canonical), StringComparison.OrdinalIgnoreCase)) { realKey = kv.Key; break; }
                if (realKey != null) Config.projects.Remove(realKey);
                _cache.RemoveAll(delegate(AdminCacheEntry e) { return string.Equals(e.Project, canonical, StringComparison.OrdinalIgnoreCase); });
                Config.presets.RemoveAll(delegate(PresetCommand p) { return string.Equals(AppPaths.Normalize(p.project), AppPaths.Normalize(canonical), StringComparison.OrdinalIgnoreCase); });
                _clients.Remove(canonical);
                SaveConfig();
            }
            Audit("project_destroy", new Dictionary<string, object> { { "project", canonical } });
            if (Ui != null) Ui.NotifyStateChanged();
        }

        public static bool IsValidKey(string key)
        {
            if (key == null || key.Length != 6) return false;
            foreach (char c in key) if (c < '0' || c > '9') return false;
            return true;
        }

        // Cache key for admin approvals. Returns null when the command touches a file we cannot hash
        // (a mutable script that could change between approvals), in which case the command is never cached.
        // Text-only key: identity + cwd + exact command. Ignores referenced file contents, for debug loops where
        // the same executable/script path is rebuilt repeatedly and its hash keeps changing.
        public static string ComputeTextKey(string identity, string command, string cwd)
        {
            if (string.IsNullOrEmpty(command)) return null;
            return Sha256String(identity + "\n" + cwd + "\n" + command);
        }

        // A composite command chains multiple statements (cmd &, &&, |, >, <, newline; PowerShell ; etc.).
        // File-content hashing is not meaningful for these (the referenced script may be only one piece of
        // the pipeline, or an inline expression with no file at all), so only text matching is offered.
        public static bool IsCompositeCommand(string command)
        {
            if (string.IsNullOrEmpty(command)) return false;
            foreach (char c in command)
                if (c == '\r' || c == '\n' || c == '&' || c == '|' || c == '>' || c == '<' || c == ';') return true;
            return false;
        }

        private static bool CollectReferencedFileHashes(string command, string cwd, StringBuilder sb, out int hashedCount)
        {
            hashedCount = 0;
            string[] tokens = SplitTokens(command);
            string[] riskyExt = { ".ps1", ".psm1", ".bat", ".cmd", ".py", ".js", ".mjs", ".vbs", ".vbe", ".hta", ".wsf", ".exe", ".com", ".dll" };
            foreach (string raw in tokens)
            {
                string tok = raw.Trim('"', '\'');
                if (tok.Length == 0) continue;
                bool risky = false;
                foreach (string ext in riskyExt) if (tok.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) { risky = true; break; }
                if (!risky) continue;
                string candidate = tok;
                if (!Path.IsPathRooted(candidate)) candidate = Path.Combine(cwd, candidate);
                try { candidate = Path.GetFullPath(candidate); } catch { return false; }
                if (!File.Exists(candidate)) return false; // references a file we cannot inspect
                if (sb != null)
                    sb.Append("file:").Append(candidate.ToLowerInvariant()).Append(':').Append(Sha256File(candidate)).Append('\n');
                hashedCount++;
            }
            return true;
        }

        // True only when hash matching is meaningful: a single (non-composite) command that references at
        // least one existing, readable script/executable file. Inline commands, pipelines, chains like
        // "a & b" or "cmd | cmd" and plain built-ins always use text-only matching.
        public static bool IsHashApplicable(string command, string cwd)
        {
            if (string.IsNullOrEmpty(command) || IsCompositeCommand(command)) return false;
            int n;
            if (!CollectReferencedFileHashes(command, cwd, null, out n)) return false;
            return n > 0;
        }

        public static string ComputeCacheKey(string identity, string command, string cwd)
        {
            if (string.IsNullOrEmpty(command)) return null;
            var sb = new StringBuilder();
            sb.Append(identity).Append('\n').Append(cwd).Append('\n').Append(command).Append('\n');
            try
            {
                string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                sb.Append("cmd:").Append(Sha256File(cmdExe)).Append('\n');
            }
            catch { }
            int hashed;
            if (!CollectReferencedFileHashes(command, cwd, sb, out hashed)) return null;
            return Sha256String(sb.ToString());
        }

        private static string[] SplitTokens(string command)
        {
            var list = new List<string>();
            var cur = new StringBuilder();
            bool inQuote = false; char quoteChar = '"';
            foreach (char c in command)
            {
                if (inQuote)
                {
                    if (c == quoteChar) { inQuote = false; list.Add(cur.ToString()); cur.Length = 0; }
                    else cur.Append(c);
                }
                else if (c == '"' || c == '\'') { inQuote = true; quoteChar = c; }
                else if (char.IsWhiteSpace(c) || c == ';' || c == '|' || c == '&' || c == '>' || c == '<')
                {
                    if (cur.Length > 0) { list.Add(cur.ToString()); cur.Length = 0; }
                }
                else cur.Append(c);
            }
            if (cur.Length > 0) list.Add(cur.ToString());
            return list.ToArray();
        }

        private static string Sha256File(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                byte[] hash = sha.ComputeHash(fs);
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        private static string Sha256String(string s)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(s));
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }
    }

    public class PipeServer
    {
        private readonly ServerState _state;
        private readonly string _pipeName;
        private volatile bool _running = true;
        private Thread _acceptThread;

        public PipeServer(ServerState state, string pipeName) { _state = state; _pipeName = pipeName; }

        // Default namespace (no OPENCODE_SUDO_HOME) intentionally keeps the original hash(user) pipe name
        // so an already-running older server with the same default config can still be reached.
        // When OPENCODE_SUDO_HOME is set (tests / alternate config), pipe and mutex are also namespaced by
        // that directory so a test server never collides with, or talks to, the real production server.
        public static string NamespaceId()
        {
            string user = Environment.UserName.ToLowerInvariant();
            string alt = Environment.GetEnvironmentVariable("OPENCODE_SUDO_HOME");
            string input = string.IsNullOrEmpty(alt) ? user : user + "|" + AppPaths.Normalize(alt).ToLowerInvariant();
            using (var sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
                var sb = new StringBuilder();
                for (int i = 0; i < 6; i++) sb.Append(h[i].ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        public static string PipeNameForCurrentUser()
        {
            return "opencode-sudo-v1-" + NamespaceId();
        }

        public static string MutexNameForCurrentUser()
        {
            string alt = Environment.GetEnvironmentVariable("OPENCODE_SUDO_HOME");
            if (string.IsNullOrEmpty(alt)) return "Local\\OpenCodeSudoServer-v1-" + Environment.UserName.ToLowerInvariant();
            return "Local\\OpenCodeSudoServer-v1-" + NamespaceId();
        }

        private NamedPipeServerStream CreatePipe()
        {
            var ps = new PipeSecurity();
            var me = WindowsIdentity.GetCurrent().User;
            ps.AddAccessRule(new PipeAccessRule(me, PipeAccessRights.FullControl, AccessControlType.Allow));
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            return new NamedPipeServerStream(_pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.None, 65536, 65536, ps);
        }

        public void Start()
        {
            _acceptThread = new Thread(AcceptLoop);
            _acceptThread.IsBackground = true;
            _acceptThread.Start();
        }

        public void Stop() { _running = false; }

        private void AcceptLoop()
        {
            while (_running)
            {
                NamedPipeServerStream pipe = null;
                try
                {
                    pipe = CreatePipe();
                    pipe.WaitForConnection();
                    var t = new Thread(delegate() { Handle(pipe); });
                    t.IsBackground = true;
                    t.Start();
                }
                catch
                {
                    if (pipe != null) { try { pipe.Dispose(); } catch { } }
                    Thread.Sleep(200);
                }
            }
        }

        private class Conn
        {
            public string Project;
            public string ClientSummary;
        }

        private void Handle(NamedPipeServerStream pipe)
        {
            var conn = new Conn();
            try
            {
                using (pipe)
                using (var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 8192, true))
                using (var writer = new StreamWriter(pipe, new UTF8Encoding(false), 8192, true))
                {
                    writer.AutoFlush = true;
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        Dictionary<string, object> req = null;
                        try { req = _state.Exec != null ? new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(line) : null; }
                        catch { }
                        if (req == null) { WriteJson(writer, Error("bad_json", "invalid request")); continue; }
                        string op = GetStr(req, "op");
                        Dictionary<string, object> resp;
                        if (op == "hello") resp = HandleHello(conn, req);
                        else if (op == "exec") resp = HandleExec(conn, req, pipe);
                        else if (op == "status") resp = HandleStatus(conn, req);
                        else if (op == "kill") resp = HandleKill(conn, req);
                        else resp = Error("bad_op", "unknown op: " + op);
                        try { WriteJson(writer, resp); } catch { break; }
                    }
                }
            }
            catch { }
        }

        private static void WriteJson(StreamWriter writer, Dictionary<string, object> d)
        {
            writer.WriteLine(new JavaScriptSerializer().Serialize(d));
        }

        private static string GetStr(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null) return Convert.ToString(v, CultureInfo.InvariantCulture);
            return null;
        }

        private static int GetInt(Dictionary<string, object> d, string key, int def)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                int n;
                if (int.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out n)) return n;
            }
            return def;
        }

        private static Dictionary<string, object> Error(string code, string message)
        {
            var d = new Dictionary<string, object>();
            d["ok"] = false; d["error"] = code; d["message"] = message;
            return d;
        }

        private Dictionary<string, object> HandleHello(Conn conn, Dictionary<string, object> req)
        {
            string project = GetStr(req, "project") ?? "";
            string key = GetStr(req, "key") ?? "";
            string summary = "pid=" + GetInt(req, "clientPid", 0) + " image=" + (GetStr(req, "clientImage") ?? "?") + " cwd=" + (GetStr(req, "clientCwd") ?? "?");
            string error, message;
            string canonical = _state.Authenticate(project, key, summary, out error, out message);
            if (canonical == null)
            {
                var e = Error(error, message);
                if (error == "locked" || error == "bad_key") e["project"] = project;
                return e;
            }
            conn.Project = canonical;
            conn.ClientSummary = summary;
            _state.NoteClient(canonical, GetInt(req, "clientPid", 0));
            var d = new Dictionary<string, object>();
            d["ok"] = true; d["project"] = canonical; d["protocol"] = 1;
            return d;
        }

        private Dictionary<string, object> HandleStatus(Conn conn, Dictionary<string, object> req)
        {
            var d = new Dictionary<string, object>();
            d["ok"] = true;
            d["authenticated"] = conn.Project != null;
            string statusProject = conn.Project;
            if (statusProject == null)
            {
                string requested = GetStr(req, "project");
                if (!string.IsNullOrEmpty(requested)) statusProject = AppPaths.Normalize(requested);
            }
            d["project"] = statusProject;
            var tasks = new List<Dictionary<string, object>>();
            foreach (TaskInfo t in _state.Exec.SnapshotTasks())
            {
                if (statusProject != null && !string.Equals(t.Project, statusProject, StringComparison.OrdinalIgnoreCase)) continue;
                var td = new Dictionary<string, object>();
                td["id"] = t.Id; td["pid"] = t.Pid; td["identity"] = t.Identity; td["command"] = t.Command;
                td["started"] = t.Started.ToString("o", CultureInfo.InvariantCulture);
                tasks.Add(td);
            }
            d["tasks"] = tasks;
            d["elevated"] = _state.Exec.Engine.Elevated;
            return d;
        }

        private Dictionary<string, object> HandleKill(Conn conn, Dictionary<string, object> req)
        {
            if (conn.Project == null) return Error("not_paired", "尚未配对。");
            string id = GetStr(req, "id") ?? "";
            bool found = false;
            foreach (TaskInfo t in _state.Exec.SnapshotTasks())
                if (t.Id == id && string.Equals(t.Project, conn.Project, StringComparison.OrdinalIgnoreCase)) { found = true; break; }
            if (!found) return Error("no_task", "找不到属于本项目的运行中任务：" + id);
            bool ok = _state.Exec.KillTask(id);
            _state.Audit("kill_task", new Dictionary<string, object> { { "project", conn.Project }, { "id", id }, { "ok", ok } });
            var d = new Dictionary<string, object>();
            d["ok"] = ok;
            return d;
        }

        private Dictionary<string, object> HandleExec(Conn conn, Dictionary<string, object> req, NamedPipeServerStream pipe)
        {
            if (conn.Project == null) return Error("not_paired", "尚未配对，请先调用 pair 工具。");
            if (!_state.IsActive(conn.Project)) return Error("disabled", "配对码已禁用或已销毁，请在 sudo-server 托盘中处理。");

            string identity = GetStr(req, "identity") ?? "";
            string command = GetStr(req, "command") ?? "";
            string cwd = GetStr(req, "cwd");
            string reason = GetStr(req, "reason") ?? "";
            int timeoutMs = GetInt(req, "timeoutMs", 120000);
            if (identity != "admin" && identity != "system" && identity != "trustedinstaller")
                return Error("bad_identity", "identity 只能是 admin / system / trustedinstaller");
            if (string.IsNullOrWhiteSpace(command)) return Error("bad_command", "command 不能为空");
            if (string.IsNullOrEmpty(cwd)) cwd = conn.Project;
            cwd = AppPaths.Normalize(cwd);

            bool hashApplicable = identity == "admin" && ServerState.IsHashApplicable(command, cwd);
            string cacheKey = identity == "admin" ? ServerState.ComputeCacheKey(identity, command, cwd) : null;
            string textKey = identity == "admin" ? ServerState.ComputeTextKey(identity, command, cwd) : null;
            bool presetHit = identity == "admin" && _state.IsPresetHit(conn.Project, identity, command, cwd, cacheKey);
            bool cacheHit = identity == "admin" && _state.IsCacheHit(conn.Project, identity, cacheKey, textKey);
            if (presetHit)
            {
                _state.Audit("approval", new Dictionary<string, object> {
                    { "project", conn.Project }, { "identity", identity }, { "command", command }, { "cwd", cwd },
                    { "client", conn.ClientSummary }, { "decision", "preset_hit" } });
            }
            else if (!cacheHit)
            {
                var ar = new ApprovalRequest();
                ar.Project = conn.Project; ar.Identity = identity; ar.Command = command; ar.Cwd = cwd; ar.Reason = reason;
                ar.ClientSummary = conn.ClientSummary; ar.Cacheable = hashApplicable; ar.CacheHit = false;
                ApprovalDecision decision = _state.Ui != null ? _state.Ui.RequestApproval(ar) : ApprovalDecision.Deny;
                _state.Audit("approval", new Dictionary<string, object> {
                    { "project", conn.Project }, { "identity", identity }, { "command", command }, { "cwd", cwd },
                    { "client", conn.ClientSummary }, { "decision", decision.ToString() }, { "hashApplicable", hashApplicable } });
                if (decision == ApprovalDecision.Deny) return Error("denied", "用户拒绝了该命令。");
                if (decision == ApprovalDecision.AllowRemember && identity == "admin" && hashApplicable && cacheKey != null)
                    _state.Remember(conn.Project, identity, cacheKey, textKey, true, new ExecRequest { Command = command, Cwd = cwd });
                else if (decision == ApprovalDecision.AllowRememberNoHash && identity == "admin")
                    _state.Remember(conn.Project, identity, cacheKey, textKey, false, new ExecRequest { Command = command, Cwd = cwd });
            }
            else
            {
                _state.Audit("approval", new Dictionary<string, object> {
                    { "project", conn.Project }, { "identity", identity }, { "command", command }, { "cwd", cwd },
                    { "client", conn.ClientSummary }, { "decision", "cache_hit" } });
            }

            var er = new ExecRequest();
            er.Project = conn.Project; er.Identity = identity; er.Command = command; er.Cwd = cwd; er.Reason = reason; er.TimeoutMs = timeoutMs;
            er.ClientSummary = conn.ClientSummary;
            ExecResult r = _state.Exec.Exec(er, delegate() { try { return pipe.IsConnected; } catch { return false; } },
                delegate(string action, string detail) { _state.Audit(action, new Dictionary<string, object> { { "project", conn.Project }, { "identity", identity }, { "detail", detail } }); });
            _state.LogTokenResult(identity, er, r);

            var d = new Dictionary<string, object>();
            d["ok"] = r.Ok; d["error"] = r.Error; d["message"] = r.Message; d["exitCode"] = r.ExitCode;
            d["stdout"] = r.Stdout ?? ""; d["stderr"] = r.Stderr ?? ""; d["truncated"] = r.Truncated; d["timedOut"] = r.TimedOut;
            d["durationMs"] = r.DurationMs; d["identity"] = r.Identity; d["pid"] = r.Pid; d["taskId"] = r.TaskId;
            return d;
        }
    }
}
