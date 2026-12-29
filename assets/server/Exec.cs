using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace OpenCodeSudo
{
    public class ExecRequest
    {
        public string Project;
        public string Identity;
        public string Command;
        public string Cwd;
        public string Reason;
        public int TimeoutMs;
        public string ClientSummary;
        public string Stdin; // optional: written to the child's stdin pipe, then closed (used by tray self-test)
    }

    public class ExecResult
    {
        public bool Ok;
        public string Error;
        public string Message;
        public int ExitCode;
        public string Stdout = "";
        public string Stderr = "";
        public bool Truncated;
        public bool TimedOut;
        public long DurationMs;
        public string Identity;
        public int Pid;
        public string TaskId;
    }

    public class TaskInfo
    {
        public string Id;
        public string Project;
        public string Identity;
        public string Command;
        public string Cwd;
        public DateTime Started;
        public int Pid;
        public IntPtr Job;
        public IntPtr Process;
        public string Status;
    }

    public class PrivilegeEngine
    {
        // Test-only: lets the server run unelevated so the pipe/pairing/approval flow can be tested
        // without UAC. identity=admin then simply runs with the current token; system/TI stay unavailable.
        public static readonly bool AllowUnelevated = Environment.GetEnvironmentVariable("OPENCODE_SUDO_ALLOW_UNELEVATED") == "1";
        private readonly object _lock = new object();
        private readonly bool _elevated;
        private IntPtr _systemToken;
        private IntPtr _tiToken;
        private string _systemError;
        private string _tiError;
        private string _tiFallbackError;
        private bool _tiParentUsed;
        public readonly bool SeDebugEnabled;

        public PrivilegeEngine()
        {
            _elevated = IsProcessElevated();
            if (_elevated)
            {
                SeDebugEnabled = EnablePrivilege("SeDebugPrivilege");
                EnablePrivilege("SeImpersonatePrivilege");
                EnablePrivilege("SeAssignPrimaryTokenPrivilege");
                EnablePrivilege("SeIncreaseQuotaPrivilege");
            }
        }

        public bool Elevated { get { return _elevated; } }
        public string SystemError { get { lock (_lock) return _systemError; } }
        public string TiError { get { lock (_lock) return _tiError; } }
        public string TiFallbackError { get { lock (_lock) return _tiFallbackError; } }
        public bool SystemReady { get { return EnsureSystem() != IntPtr.Zero; } }
        public bool TiReady { get { return EnsureTi() != IntPtr.Zero; } }
        public bool SystemReadyNow { get { lock (_lock) return _systemToken != IntPtr.Zero; } }
        public bool TiReadyNow { get { lock (_lock) return _tiToken != IntPtr.Zero; } }

        public static bool IsProcessElevated()
        {
            try
            {
                IntPtr hTok;
                if (Native.OpenProcessToken(Native.GetCurrentProcess(), Native.TOKEN_QUERY, out hTok))
                {
                    try
                    {
                        IntPtr buf = Marshal.AllocHGlobal(4);
                        try
                        {
                            Marshal.WriteInt32(buf, 0);
                            int ret;
                            if (Native.GetTokenInformation(hTok, Native.TokenElevation, buf, 4, out ret))
                                return Marshal.ReadInt32(buf, 0) != 0;
                        }
                        finally { Marshal.FreeHGlobal(buf); }
                    }
                    finally { Native.CloseHandle(hTok); }
                }
            }
            catch { }
            try
            {
                using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        public IntPtr GetToken(string identity)
        {
            if (identity == "admin") return IntPtr.Zero;
            if (identity == "system") return EnsureSystem();
            if (identity == "trustedinstaller") return EnsureTi();
            return IntPtr.Zero;
        }

        private IntPtr EnsureSystem()
        {
            lock (_lock)
            {
                if (_systemToken != IntPtr.Zero) return _systemToken;
                if (!_elevated) { _systemError = "server 不是管理员权限"; return IntPtr.Zero; }
                if (!SeDebugEnabled) { _systemError = "SeDebugPrivilege 不可用"; return IntPtr.Zero; }
                string diag;
                IntPtr token = AcquireSystemToken(out diag);
                if (token == IntPtr.Zero)
                {
                    // Failure is not cached: the next call retries acquisition.
                    _systemError = "无法获取 SYSTEM 令牌：" + diag;
                    return IntPtr.Zero;
                }
                EnableAllPrivileges(token);
                _systemToken = token;
                _systemError = null;
                return token;
            }
        }

        private IntPtr EnsureTi()
        {
            lock (_lock)
            {
                if (_tiToken != IntPtr.Zero) return _tiToken;
                if (!_elevated) { _tiError = "server 不是管理员权限"; return IntPtr.Zero; }
                string diag;
                IntPtr token = AcquireTrustedInstallerToken(out diag);
                if (token == IntPtr.Zero)
                {
                    // Failure is not cached: the next call retries acquisition (and gets fresh diagnostics).
                    _tiError = "无法获取 TrustedInstaller 令牌：" + (string.IsNullOrEmpty(diag) ? "未知原因" : diag);
                    return IntPtr.Zero;
                }
                EnableAllPrivileges(token);
                _tiToken = token;
                _tiError = null;
                _tiParentUsed = false;
                _tiFallbackError = null;
                return token;
            }
        }

        private static string[] CandidateNames = { "lsass", "winlogon", "services", "wininit", "smss", "svchost", "fontdrvhost", "dwm" };

        private static IntPtr AcquireSystemToken(out string diag)
        {
            int tried = 0, openFail = 0, tokFail = 0, notSys = 0, dupFail = 0;
            var seen = new HashSet<int>();
            foreach (string name in CandidateNames)
            {
                Process[] procs;
                try { procs = Process.GetProcessesByName(name); }
                catch { continue; }
                foreach (Process p in procs)
                {
                    try
                    {
                        int pid = p.Id;
                        if (!seen.Add(pid) || pid == 0 || pid == 4) continue;
                        tried++;
                        IntPtr hProc = Native.OpenProcess(Native.PROCESS_QUERY_INFORMATION, false, unchecked((uint)pid));
                        if (hProc == IntPtr.Zero)
                            hProc = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, unchecked((uint)pid));
                        if (hProc == IntPtr.Zero) { openFail++; continue; }
                        try
                        {
                            IntPtr hTok;
                            if (!Native.OpenProcessToken(hProc, Native.TOKEN_DUPLICATE | Native.TOKEN_QUERY, out hTok)) { tokFail++; continue; }
                            try
                            {
                                if (!IsSystemToken(hTok)) { notSys++; continue; }
                                IntPtr primary;
                                if (Native.DuplicateTokenEx(hTok, Native.MAXIMUM_ALLOWED, IntPtr.Zero,
                                        Native.SecurityImpersonation, Native.TokenPrimary, out primary))
                                {
                                    diag = "";
                                    return primary;
                                }
                                dupFail++;
                            }
                            finally { Native.CloseHandle(hTok); }
                        }
                        finally { Native.CloseHandle(hProc); }
                    }
                    finally { p.Dispose(); }
                }
            }
            diag = string.Format(CultureInfo.InvariantCulture,
                "候选 {0}，打开进程失败 {1}，打开令牌失败 {2}，非 SYSTEM {3}，复制令牌失败 {4}", tried, openFail, tokFail, notSys, dupFail);
            return IntPtr.Zero;
        }

        // Returns the running TrustedInstaller service PID, starting the service if needed.
        private static bool TryGetTrustedInstallerPid(out int pid, out string diag)
        {
            pid = 0; diag = "";
            IntPtr scm = Native.OpenSCManagerW(null, null, Native.SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero)
            {
                diag = "OpenSCManager 失败 err=" + Marshal.GetLastWin32Error();
                return false;
            }
            try
            {
                IntPtr svc = Native.OpenServiceW(scm, "TrustedInstaller", Native.SERVICE_START | Native.SERVICE_QUERY_STATUS);
                if (svc == IntPtr.Zero)
                {
                    diag = "OpenService(TrustedInstaller) 失败 err=" + Marshal.GetLastWin32Error();
                    return false;
                }
                try
                {
                    int state = -1, win32Exit = 0, queryErr = 0, startErr = 0, tries = 0;
                    bool startTried = false;
                    IntPtr buf = Marshal.AllocHGlobal(64);
                    try
                    {
                        pid = QueryServicePid(svc, buf, out state, out win32Exit, out queryErr);
                        if (pid == 0)
                        {
                            startTried = true;
                            bool started = Native.StartServiceW(svc, 0, IntPtr.Zero);
                            startErr = started ? 0 : Marshal.GetLastWin32Error();
                            for (int i = 0; i < 150 && pid == 0; i++)
                            {
                                Thread.Sleep(100);
                                tries++;
                                pid = QueryServicePid(svc, buf, out state, out win32Exit, out queryErr);
                            }
                        }
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                    if (pid == 0)
                    {
                        // SERVICE_STATUS_PROCESS: dwCurrentState@4, dwWin32ExitCode@12, dwProcessId@28.
                        diag = string.Format(CultureInfo.InvariantCulture,
                            "TrustedInstaller 服务未返回 PID（state={0}, win32Exit={1}, queryErr={2}, startTried={3}, startErr={4}, polls={5}）",
                            state, win32Exit, queryErr, startTried, startErr, tries);
                        return false;
                    }
                    return true;
                }
                finally { Native.CloseServiceHandle(svc); }
            }
            finally { Native.CloseServiceHandle(scm); }
        }

        private static IntPtr AcquireTrustedInstallerToken(out string diag)
        {
            int pid;
            if (!TryGetTrustedInstallerPid(out pid, out diag)) return IntPtr.Zero;
            IntPtr hTok = OpenTokenForProcess(pid, "TrustedInstaller", out diag);
            if (hTok == IntPtr.Zero) return IntPtr.Zero;
            try
            {
                IntPtr primary;
                if (Native.DuplicateTokenEx(hTok, Native.MAXIMUM_ALLOWED, IntPtr.Zero,
                        Native.SecurityImpersonation, Native.TokenPrimary, out primary))
                    return primary;
                diag = "DuplicateTokenEx(TokenPrimary) 失败 err=" + Marshal.GetLastWin32Error();
                return IntPtr.Zero;
            }
            finally { Native.CloseHandle(hTok); }
        }

        // Fallback for systems where OpenProcessToken is refused for TrustedInstaller.exe:
        // create the child with PROC_THREAD_ATTRIBUTE_PARENT_PROCESS pointing at the TI service process.
        // With no explicit token, the new process inherits the parent's token; only PROCESS_CREATE_PROCESS
        // on the parent handle is required (James Forshaw, "The Art of Becoming TrustedInstaller").
        public IntPtr OpenTrustedInstallerParent(out string diag)
        {
            diag = "";
            if (!_elevated) { diag = "server 不是管理员权限"; return IntPtr.Zero; }
            int pid;
            if (!TryGetTrustedInstallerPid(out pid, out diag)) return IntPtr.Zero;
            // PROCESS_DUP_HANDLE is needed as well: with PARENT_PROCESS the child inherits handles from the
            // TI process's handle table, so our stdout/stderr pipe handles must be duplicated into it.
            IntPtr hProc = Native.OpenProcess(Native.PROCESS_CREATE_PROCESS | Native.PROCESS_DUP_HANDLE, false, unchecked((uint)pid));
            int err1 = hProc == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
            if (hProc == IntPtr.Zero)
            {
                hProc = Native.OpenProcess(Native.PROCESS_ALL_ACCESS, false, unchecked((uint)pid));
                if (hProc == IntPtr.Zero)
                {
                    diag = "OpenProcess(TrustedInstaller pid=" + pid + ", PROCESS_CREATE_PROCESS|PROCESS_DUP_HANDLE) 失败 err=" + err1 + "/" + Marshal.GetLastWin32Error();
                    return IntPtr.Zero;
                }
            }
            return hProc;
        }

        public void MarkTiParentUsed()
        {
            lock (_lock) { _tiParentUsed = true; _tiFallbackError = null; }
        }

        public void MarkTiParentFailed(string diag)
        {
            lock (_lock) { _tiFallbackError = diag; }
        }

        public bool TiParentUsed { get { lock (_lock) return _tiParentUsed; } }

        // OpenProcessToken requires a process handle with PROCESS_QUERY_INFORMATION. Asking for
        // PROCESS_QUERY_LIMITED_INFORMATION first can succeed while the subsequent OpenProcessToken still
        // fails with ERROR_ACCESS_DENIED (observed with the TrustedInstaller service process), so try
        // PROCESS_QUERY_INFORMATION first and only fall back to LIMITED_INFORMATION if that open fails.
        private static IntPtr OpenTokenForProcess(int pid, string label, out string diag)
        {
            diag = "";
            uint[] rights = { Native.PROCESS_QUERY_INFORMATION, Native.PROCESS_QUERY_LIMITED_INFORMATION };
            string[] names = { "PROCESS_QUERY_INFORMATION", "PROCESS_QUERY_LIMITED_INFORMATION" };
            string log = "";
            for (int i = 0; i < rights.Length; i++)
            {
                IntPtr hProc = Native.OpenProcess(rights[i], false, unchecked((uint)pid));
                if (hProc == IntPtr.Zero)
                {
                    log += names[i] + ": OpenProcess err=" + Marshal.GetLastWin32Error() + "; ";
                    continue;
                }
                try
                {
                    IntPtr hTok;
                    if (Native.OpenProcessToken(hProc, Native.TOKEN_DUPLICATE | Native.TOKEN_QUERY, out hTok))
                        return hTok;
                    log += names[i] + ": OpenProcessToken err=" + Marshal.GetLastWin32Error() + "; ";
                }
                finally { Native.CloseHandle(hProc); }
            }
            diag = "无法打开 " + label + "(pid=" + pid + ") 的令牌（" + log.Trim() + "）";
            return IntPtr.Zero;
        }

        // SERVICE_STATUS_PROCESS layout (64-bit and 32-bit): dwServiceType@0, dwCurrentState@4,
        // dwControlsAccepted@8, dwWin32ExitCode@12, dwServiceSpecificExitCode@16, dwCheckPoint@20,
        // dwWaitHint@24, dwProcessId@28, dwServiceFlags@32.
        private static int QueryServicePid(IntPtr svc, IntPtr buf, out int state, out int win32Exit, out int queryErr)
        {
            state = -1; win32Exit = 0; queryErr = 0;
            int needed;
            if (!Native.QueryServiceStatusEx(svc, Native.SC_STATUS_PROCESS_INFO, buf, 64, out needed))
            {
                queryErr = Marshal.GetLastWin32Error();
                return 0;
            }
            state = Marshal.ReadInt32(buf, 4);
            win32Exit = Marshal.ReadInt32(buf, 12);
            int pid = Marshal.ReadInt32(buf, 28);
            if (state == 4 && pid != 0) return pid; // SERVICE_RUNNING
            return 0;
        }

        private static bool IsSystemToken(IntPtr hTok)
        {
            int len = 0;
            Native.GetTokenInformation(hTok, Native.TokenUser, IntPtr.Zero, 0, out len);
            if (len <= 0) return false;
            IntPtr buf = Marshal.AllocHGlobal(len);
            try
            {
                int got;
                if (!Native.GetTokenInformation(hTok, Native.TokenUser, buf, len, out got)) return false;
                IntPtr userSid = Marshal.ReadIntPtr(buf, 0);
                if (userSid == IntPtr.Zero) return false;
                IntPtr sysSidBuf = Marshal.AllocHGlobal(68);
                try
                {
                    uint cb = 68;
                    if (!Native.CreateWellKnownSid(Native.WinLocalSystemSid, IntPtr.Zero, sysSidBuf, ref cb)) return false;
                    return Native.EqualSid(userSid, sysSidBuf);
                }
                finally { Marshal.FreeHGlobal(sysSidBuf); }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        private static bool EnablePrivilege(string privilegeName)
        {
            IntPtr hTok;
            if (!Native.OpenProcessToken(Native.GetCurrentProcess(), Native.TOKEN_ADJUST_PRIVILEGES | Native.TOKEN_QUERY, out hTok))
                return false;
            try
            {
                Native.LUID luid;
                if (!Native.LookupPrivilegeValueW(null, privilegeName, out luid)) return false;
                var tp = new Native.TOKEN_PRIVILEGES();
                tp.PrivilegeCount = 1;
                tp.Privileges.Luid = luid;
                tp.Privileges.Attributes = Native.SE_PRIVILEGE_ENABLED;
                bool ok = Native.AdjustTokenPrivileges(hTok, false, ref tp,
                    Marshal.SizeOf(typeof(Native.TOKEN_PRIVILEGES)), IntPtr.Zero, IntPtr.Zero);
                int err = Marshal.GetLastWin32Error();
                return ok && err != Native.ERROR_NOT_ALL_ASSIGNED;
            }
            finally { Native.CloseHandle(hTok); }
        }

        private static void EnableAllPrivileges(IntPtr token)
        {
            int len = 0;
            Native.GetTokenInformation(token, Native.TokenPrivileges, IntPtr.Zero, 0, out len);
            if (len <= 0) return;
            IntPtr buf = Marshal.AllocHGlobal(len);
            try
            {
                int got;
                if (!Native.GetTokenInformation(token, Native.TokenPrivileges, buf, len, out got)) return;
                int count = Marshal.ReadInt32(buf, 0);
                for (int i = 0; i < count; i++)
                {
                    int attrOffset = 4 + i * 12 + 8;
                    if (attrOffset + 4 <= len) Marshal.WriteInt32(buf, attrOffset, (int)Native.SE_PRIVILEGE_ENABLED);
                }
                Native.AdjustTokenPrivileges(token, false, buf, len, IntPtr.Zero, IntPtr.Zero);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
    }

    public class ExecEngine
    {
        // Per-stream (stdout / stderr) capture cap. Configurable via server.json settings.maxOutputKB (16..16384, default 256).
        public static volatile int MaxCaptureBytes = 256 * 1024;
        private readonly object _lock = new object();
        private readonly List<TaskInfo> _tasks = new List<TaskInfo>();
        private readonly PrivilegeEngine _engine;
        private int _nextId;

        public ExecEngine(PrivilegeEngine engine) { _engine = engine; }
        public PrivilegeEngine Engine { get { return _engine; } }

        public List<TaskInfo> SnapshotTasks()
        {
            lock (_lock) return new List<TaskInfo>(_tasks);
        }

        public bool KillTask(string id)
        {
            TaskInfo t = null;
            lock (_lock)
            {
                foreach (TaskInfo x in _tasks) if (x.Id == id) { t = x; break; }
            }
            if (t == null) return false;
            return KillTaskHandles(t);
        }

        private static bool KillTaskHandles(TaskInfo t)
        {
            try
            {
                if (t.Job != IntPtr.Zero && Native.TerminateJobObject(t.Job, 1)) return true;
            }
            catch { }
            try { if (t.Process != IntPtr.Zero && Native.TerminateProcess(t.Process, 1)) return true; }
            catch { }
            return false;
        }

        public int KillAll()
        {
            int n = 0;
            foreach (TaskInfo t in SnapshotTasks())
            {
                if (KillTaskHandles(t)) n++;
            }
            return n;
        }

        private class Reader
        {
            public StringBuilder Text = new StringBuilder();
            public bool Truncated;
            public Thread Thread;
            public IntPtr Handle;
            public void Start()
            {
                Thread = new Thread(Run);
                Thread.IsBackground = true;
                Thread.Start();
            }
            private void Run()
            {
                byte[] buf = new byte[4096];
                int total = 0;
                int limit = MaxCaptureBytes;
                try
                {
                    while (true)
                    {
                        uint n;
                        if (!Native.ReadFile(Handle, buf, (uint)buf.Length, out n, IntPtr.Zero) || n == 0) break;
                        int take = (int)n;
                        if (total + take > limit)
                        {
                            Truncated = true;
                            take = Math.Max(0, limit - total);
                        }
                        if (take > 0)
                        {
                            Text.Append(Encoding.Default.GetString(buf, 0, take));
                            total += take;
                        }
                        if (take < (int)n) { Truncated = true; }
                    }
                }
                catch { }
                finally { try { Native.CloseHandle(Handle); } catch { } }
            }
        }

        public ExecResult Exec(ExecRequest req, Func<bool> isClientConnected, Action<string, string> log)
        {
            var sw = Stopwatch.StartNew();
            var result = new ExecResult();
            result.Identity = req.Identity;
            string identity = req.Identity;
            if (identity != "admin" && identity != "system" && identity != "trustedinstaller")
            {
                result.Error = "bad_identity"; result.Message = "identity 只能是 admin / system / trustedinstaller";
                return result;
            }
            if (!_engine.Elevated && !PrivilegeEngine.AllowUnelevated)
            {
                result.Error = "not_elevated"; result.Message = "sudo-server 未以管理员身份运行"; return result;
            }
            IntPtr token = _engine.GetToken(identity);
            bool tiTokenFailed = identity == "trustedinstaller" && token == IntPtr.Zero;
            if (identity != "admin" && token == IntPtr.Zero && !tiTokenFailed)
            {
                result.Error = "token_unavailable";
                result.Message = _engine.SystemError ?? "SYSTEM 令牌不可用";
                return result;
            }

            string cwd = req.Cwd;
            if (string.IsNullOrEmpty(cwd) || !Directory.Exists(cwd)) cwd = req.Project;
            try { cwd = Path.GetFullPath(cwd); } catch { }
            if (!Directory.Exists(cwd)) { result.Error = "bad_cwd"; result.Message = "工作目录不存在: " + cwd; return result; }

            int timeoutMs = req.TimeoutMs > 0 ? req.TimeoutMs : 120000;
            if (timeoutMs > 600000) timeoutMs = 600000;

            string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            string commandLine = "\"" + cmdExe + "\" /d /s /c \"" + req.Command + "\"";

            // TrustedInstaller fallback: when its token cannot be opened, make the TI service process
            // the explicit parent of the child (PROC_THREAD_ATTRIBUTE_PARENT_PROCESS), so the child
            // inherits the TI token without ever calling OpenProcessToken on TrustedInstaller.exe.
            IntPtr tiParent = IntPtr.Zero;
            bool useTiParent = false;
            if (tiTokenFailed)
            {
                string parentDiag;
                tiParent = _engine.OpenTrustedInstallerParent(out parentDiag);
                if (tiParent == IntPtr.Zero)
                {
                    _engine.MarkTiParentFailed(parentDiag);
                    result.Error = "token_unavailable";
                    result.Message = (_engine.TiError ?? "TrustedInstaller 令牌不可用") + "；父进程继承回退也失败：" + parentDiag
                        + "（TrustedInstaller 为实验性身份，可改用 system 或 admin）";
                    return result;
                }
                useTiParent = true;
            }

            IntPtr outRead = IntPtr.Zero, outWrite = IntPtr.Zero, errRead = IntPtr.Zero, errWrite = IntPtr.Zero, nul = IntPtr.Zero;
            IntPtr inRead = IntPtr.Zero, inWrite = IntPtr.Zero;
            IntPtr hJob = IntPtr.Zero, hProcess = IntPtr.Zero, hThread = IntPtr.Zero;
            IntPtr attrList = IntPtr.Zero, attrValue = IntPtr.Zero;
            IntPtr remIn = IntPtr.Zero, remOut = IntPtr.Zero, remErr = IntPtr.Zero;
            bool attrListInit = false;
            bool jobAssigned = false;
            string taskId = null;
            TaskInfo task = null;
            Reader outReader = null, errReader = null;
            try
            {
                var sa = new Native.SECURITY_ATTRIBUTES();
                sa.nLength = Marshal.SizeOf(typeof(Native.SECURITY_ATTRIBUTES));
                sa.bInheritHandle = true;
                if (!Native.CreatePipe(out outRead, out outWrite, ref sa, 0)) throw new Exception("CreatePipe(stdout) failed: " + Marshal.GetLastWin32Error());
                if (!Native.CreatePipe(out errRead, out errWrite, ref sa, 0)) throw new Exception("CreatePipe(stderr) failed: " + Marshal.GetLastWin32Error());
                Native.SetHandleInformation(outRead, Native.HANDLE_FLAG_INHERIT, 0);
                Native.SetHandleInformation(errRead, Native.HANDLE_FLAG_INHERIT, 0);
                IntPtr stdinForChild;
                if (req.Stdin != null)
                {
                    // Self-test: give the child a real stdin pipe carrying the test input line.
                    if (!Native.CreatePipe(out inRead, out inWrite, ref sa, 0)) throw new Exception("CreatePipe(stdin) failed: " + Marshal.GetLastWin32Error());
                    byte[] input = Encoding.Default.GetBytes(req.Stdin);
                    uint written;
                    if (input.Length > 0) Native.WriteFile(inWrite, input, (uint)input.Length, out written, IntPtr.Zero);
                    Native.CloseHandle(inWrite); inWrite = IntPtr.Zero;
                    stdinForChild = inRead;
                }
                else
                {
                    nul = Native.CreateFileW("NUL", Native.GENERIC_READ, Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE, ref sa, Native.OPEN_EXISTING, 0, IntPtr.Zero);
                    if (nul == IntPtr.Zero || nul == new IntPtr(-1)) throw new Exception("open NUL failed: " + Marshal.GetLastWin32Error());
                    stdinForChild = nul;
                }

                var si = new Native.STARTUPINFOW();
                si.cb = Marshal.SizeOf(typeof(Native.STARTUPINFOW));
                si.dwFlags = Native.STARTF_USESTDHANDLES;
                si.hStdInput = stdinForChild;
                si.hStdOutput = outWrite;
                si.hStdError = errWrite;

                if (useTiParent)
                {
                    // With PROC_THREAD_ATTRIBUTE_PARENT_PROCESS the child inherits handles from the TI
                    // process (the explicit parent), not from us. Duplicate our pipe handles into the TI
                    // process with the inherit flag, and put those remote handle values in STARTUPINFO.
                    // Without this the command runs but stdout/stderr go nowhere.
                    if (!Native.DuplicateHandle(Native.GetCurrentProcess(), stdinForChild, tiParent, out remIn, 0, true, Native.DUPLICATE_SAME_ACCESS))
                        throw new Exception("DuplicateHandle(stdin -> TI) failed: " + Marshal.GetLastWin32Error());
                    if (!Native.DuplicateHandle(Native.GetCurrentProcess(), outWrite, tiParent, out remOut, 0, true, Native.DUPLICATE_SAME_ACCESS))
                        throw new Exception("DuplicateHandle(stdout -> TI) failed: " + Marshal.GetLastWin32Error());
                    if (!Native.DuplicateHandle(Native.GetCurrentProcess(), errWrite, tiParent, out remErr, 0, true, Native.DUPLICATE_SAME_ACCESS))
                        throw new Exception("DuplicateHandle(stderr -> TI) failed: " + Marshal.GetLastWin32Error());
                    si.hStdInput = remIn;
                    si.hStdOutput = remOut;
                    si.hStdError = remErr;
                }

                Native.PROCESS_INFORMATION pi;
                var sb = new StringBuilder(commandLine);
                uint flags = Native.CREATE_SUSPENDED | Native.CREATE_NO_WINDOW | Native.CREATE_UNICODE_ENVIRONMENT;
                bool created;
                if (useTiParent)
                {
                    IntPtr size = IntPtr.Zero;
                    Native.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
                    if (size == IntPtr.Zero) throw new Exception("InitializeProcThreadAttributeList(size) failed: " + Marshal.GetLastWin32Error());
                    attrList = Marshal.AllocHGlobal(size);
                    if (!Native.InitializeProcThreadAttributeList(attrList, 1, 0, ref size))
                        throw new Exception("InitializeProcThreadAttributeList failed: " + Marshal.GetLastWin32Error());
                    attrListInit = true;
                    attrValue = Marshal.AllocHGlobal(IntPtr.Size);
                    Marshal.WriteIntPtr(attrValue, tiParent);
                    if (!Native.UpdateProcThreadAttribute(attrList, 0, new IntPtr(Native.PROC_THREAD_ATTRIBUTE_PARENT_PROCESS),
                            attrValue, new IntPtr(IntPtr.Size), IntPtr.Zero, IntPtr.Zero))
                        throw new Exception("UpdateProcThreadAttribute(PARENT_PROCESS) failed: " + Marshal.GetLastWin32Error());
                    var six = new Native.STARTUPINFOEX();
                    six.StartupInfo = si;
                    six.StartupInfo.cb = Marshal.SizeOf(typeof(Native.STARTUPINFOEX));
                    six.lpAttributeList = attrList;
                    created = Native.CreateProcessWithParentW(cmdExe, sb, IntPtr.Zero, IntPtr.Zero, true,
                        flags | Native.EXTENDED_STARTUPINFO_PRESENT, IntPtr.Zero, cwd, ref six, out pi);
                }
                else if (token == IntPtr.Zero)
                {
                    created = Native.CreateProcessW(cmdExe, sb, IntPtr.Zero, IntPtr.Zero, true, flags, IntPtr.Zero, cwd, ref si, out pi);
                }
                else
                {
                    created = Native.CreateProcessWithTokenW(token, 0, cmdExe, sb, flags, IntPtr.Zero, cwd, ref si, out pi);
                }
                // The child now has its own copies; close the temporary handles left in the TI process.
                if (useTiParent)
                {
                    CloseRemoteHandle(tiParent, remIn); remIn = IntPtr.Zero;
                    CloseRemoteHandle(tiParent, remOut); remOut = IntPtr.Zero;
                    CloseRemoteHandle(tiParent, remErr); remErr = IntPtr.Zero;
                }
                if (!created)
                {
                    int err = Marshal.GetLastWin32Error();
                    result.Error = "create_failed";
                    result.Message = "创建进程失败 (Win32 " + err + "): " + new System.ComponentModel.Win32Exception(err).Message;
                    return result;
                }
                if (useTiParent) _engine.MarkTiParentUsed();
                hProcess = pi.hProcess; hThread = pi.hThread;
                result.Pid = pi.dwProcessId;

                hJob = Native.CreateJobObject(IntPtr.Zero, null);
                if (hJob != IntPtr.Zero)
                {
                    var info = new Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                    info.BasicLimitInformation.LimitFlags = Native.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
                    Native.SetInformationJobObject(hJob, Native.JobObjectExtendedLimitInformation, ref info,
                        (uint)Marshal.SizeOf(typeof(Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION)));
                    jobAssigned = Native.AssignProcessToJobObject(hJob, hProcess);
                    if (!jobAssigned && log != null) log("job_assign_failed", "id pending pid=" + pi.dwProcessId + " err=" + Marshal.GetLastWin32Error());
                }
                Native.ResumeThread(hThread);
                Native.CloseHandle(hThread); hThread = IntPtr.Zero;

                // Parent no longer needs the write ends.
                Native.CloseHandle(outWrite); outWrite = IntPtr.Zero;
                Native.CloseHandle(errWrite); errWrite = IntPtr.Zero;
                if (nul != IntPtr.Zero) { Native.CloseHandle(nul); nul = IntPtr.Zero; }
                if (inRead != IntPtr.Zero) { Native.CloseHandle(inRead); inRead = IntPtr.Zero; }
                if (inWrite != IntPtr.Zero) { Native.CloseHandle(inWrite); inWrite = IntPtr.Zero; }

                outReader = new Reader(); outReader.Handle = outRead; outRead = IntPtr.Zero;
                errReader = new Reader(); errReader.Handle = errRead; errRead = IntPtr.Zero;
                outReader.Start(); errReader.Start();

                taskId = "t" + Interlocked.Increment(ref _nextId).ToString(CultureInfo.InvariantCulture);
                task = new TaskInfo();
                task.Id = taskId; task.Project = req.Project; task.Identity = identity; task.Command = req.Command;
                task.Cwd = cwd; task.Started = DateTime.Now; task.Pid = pi.dwProcessId; task.Job = hJob; task.Process = hProcess;
                task.Status = "running";
                lock (_lock) _tasks.Add(task);
                result.TaskId = taskId;
                if (log != null)
                    log("task_start", "id=" + taskId + " pid=" + pi.dwProcessId + " identity=" + identity + " cwd=" + cwd + " command=" + req.Command);

                bool timedOut = false, killedDisconnect = false;
                uint exitCode = 0;
                var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                while (true)
                {
                    uint w = Native.WaitForSingleObject(hProcess, 200);
                    if (w == 0) { Native.GetExitCodeProcess(hProcess, out exitCode); break; }
                    if (DateTime.UtcNow >= deadline)
                    {
                        timedOut = true;
                        if (hJob != IntPtr.Zero && jobAssigned) Native.TerminateJobObject(hJob, 1);
                        else Native.TerminateProcess(hProcess, 1);
                        Native.WaitForSingleObject(hProcess, 5000);
                        Native.GetExitCodeProcess(hProcess, out exitCode);
                        break;
                    }
                    if (isClientConnected != null && !isClientConnected())
                    {
                        if (!KeepRunningOnDisconnect)
                        {
                            killedDisconnect = true;
                            if (hJob != IntPtr.Zero && jobAssigned) Native.TerminateJobObject(hJob, 1);
                            else Native.TerminateProcess(hProcess, 1);
                            Native.WaitForSingleObject(hProcess, 5000);
                            Native.GetExitCodeProcess(hProcess, out exitCode);
                            break;
                        }
                        else
                        {
                            isClientConnected = null; // keep running, report at end
                        }
                    }
                }
                try { outReader.Thread.Join(3000); } catch { }
                try { errReader.Thread.Join(3000); } catch { }

                result.ExitCode = unchecked((int)exitCode);
                result.Stdout = outReader.Text.ToString();
                result.Stderr = errReader.Text.ToString();
                result.Truncated = outReader.Truncated || errReader.Truncated;
                result.TimedOut = timedOut;
                sw.Stop();
                result.DurationMs = sw.ElapsedMilliseconds;
                if (timedOut)
                {
                    result.Ok = false; result.Error = "timeout";
                    result.Message = "命令超时（" + timeoutMs + " ms），已终止整个进程树";
                }
                else if (killedDisconnect)
                {
                    result.Ok = false; result.Error = "client_disconnected";
                    result.Message = "client 断开，已终止整个进程树";
                }
                else
                {
                    result.Ok = true;
                }
                task.Status = timedOut ? "timeout" : (killedDisconnect ? "killed (client disconnect)" : "exited");
                if (log != null)
                    log("task_end", "id=" + taskId + " exit=" + result.ExitCode + " timeout=" + timedOut + " disconnect=" + killedDisconnect + " ms=" + result.DurationMs);
                return result;
            }
            catch (Exception ex)
            {
                sw.Stop();
                result.Error = "exec_exception"; result.Message = ex.Message; result.DurationMs = sw.ElapsedMilliseconds;
                result.Ok = false;
                if (log != null) log("task_error", ex.Message);
                return result;
            }
            finally
            {
                if (task != null) lock (_lock) _tasks.Remove(task);
                if (hThread != IntPtr.Zero) try { Native.CloseHandle(hThread); } catch { }
                if (hProcess != IntPtr.Zero) try { Native.CloseHandle(hProcess); } catch { }
                if (hJob != IntPtr.Zero) try { Native.CloseHandle(hJob); } catch { }
                CloseQuietly(outRead); CloseQuietly(outWrite); CloseQuietly(errRead); CloseQuietly(errWrite);
                CloseQuietly(inRead); CloseQuietly(inWrite);
                if (nul != IntPtr.Zero && nul != new IntPtr(-1)) CloseQuietly(nul);
                if (attrListInit) { try { Native.DeleteProcThreadAttributeList(attrList); } catch { } }
                if (attrList != IntPtr.Zero) { try { Marshal.FreeHGlobal(attrList); } catch { } }
                if (attrValue != IntPtr.Zero) { try { Marshal.FreeHGlobal(attrValue); } catch { } }
                if (useTiParent && tiParent != IntPtr.Zero)
                {
                    if (remIn != IntPtr.Zero) { CloseRemoteHandle(tiParent, remIn); remIn = IntPtr.Zero; }
                    if (remOut != IntPtr.Zero) { CloseRemoteHandle(tiParent, remOut); remOut = IntPtr.Zero; }
                    if (remErr != IntPtr.Zero) { CloseRemoteHandle(tiParent, remErr); remErr = IntPtr.Zero; }
                }
                if (tiParent != IntPtr.Zero) CloseQuietly(tiParent);
            }
        }

        private static void CloseRemoteHandle(IntPtr targetProcess, IntPtr remoteHandle)
        {
            try
            {
                IntPtr dummy;
                Native.DuplicateHandle(targetProcess, remoteHandle, IntPtr.Zero, out dummy, 0, false, Native.DUPLICATE_CLOSE_SOURCE);
            }
            catch { }
        }

        private static void CloseQuietly(IntPtr h)
        {
            if (h != IntPtr.Zero && h != new IntPtr(-1)) { try { Native.CloseHandle(h); } catch { } }
        }

        public static bool KeepRunningOnDisconnect = false;
    }
}
