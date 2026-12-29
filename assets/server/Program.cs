using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Forms;

namespace OpenCodeSudo
{
    internal static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            bool createdNew;
            string mutexName = PipeServer.MutexNameForCurrentUser();
            using (var mutex = new Mutex(true, mutexName, out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show("OpenCode sudo-server 已经在运行（检查系统托盘）。", "OpenCode sudo", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 0;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                var engine = new PrivilegeEngine();
                if (!engine.Elevated && !PrivilegeEngine.AllowUnelevated)
                {
                    MessageBox.Show("sudo-server 必须以管理员身份运行（由 OpenCode 首次调用时通过 UAC 启动）。", "OpenCode sudo", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }
                AppPaths.Ensure();
                var state = new ServerState(engine);
                var app = new TrayApp(state);
                state.Ui = app;
                var pipe = new PipeServer(state, PipeServer.PipeNameForCurrentUser());
                pipe.Start();
                state.Audit("server_start", new Dictionary<string, object>());
                try
                {
                    Application.Run(app);
                }
                finally
                {
                    pipe.Stop();
                    state.ClearCache(null);
                    state.SaveConfig();
                    state.Audit("server_stop", null);
                }
                GC.KeepAlive(mutex);
            }
            return 0;
        }
    }
}
