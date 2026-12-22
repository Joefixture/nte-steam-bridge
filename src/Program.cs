using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace NTESteamBridge
{
    internal static class Arguments
    {
        public static string Quote(string s)
        {
            var b = new System.Text.StringBuilder("\""); int slashes = 0;
            foreach (char c in s)
            {
                if (c == '\\') { slashes++; continue; }
                b.Append('\\', c == '"' ? slashes * 2 + 1 : slashes); b.Append(c); slashes = 0;
            }
            return b.Append('\\', slashes * 2).Append('"').ToString();
        }
    }
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
#if BRIDGE_FRONTEND
            try { return BridgeRuntime.Run(); }
            catch (Exception error) { MessageBox.Show(App.UserMessage(error), "游戏启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error); return 1; }
#else
            if ((args.Length == 2 || args.Length == 3) && (args[0] == "--enable" || args[0] == "--restore"))
            {
                try
                {
                    Action<string> progress = message => App.Save(args[1], new { success = false, message = message });
                    if (args[0] == "--enable") InstallService.Enable(Detection.Scan(null, null, args.Length == 3 ? args[2] : null), progress); else InstallService.Restore(progress);
                    App.Save(args[1], new { success = true, message = "completed" }); return 0;
                }
                catch (Exception e) { MessageBox.Show(App.UserMessage(e), "操作未完成", MessageBoxButtons.OK, MessageBoxIcon.Error); App.Save(args[1], new { success = false, message = "操作未完成，错误已在窗口显示。" }); return 1; }
            }
            try
            {
                if (args.Length == 2 && args[0] == "--probe") { App.Save(args[1], SteamAccount.Probe(Detection.FindSteam())); return 0; }
                if ((args.Length == 2 || args.Length == 3) && args[0] == "--diagnose") { App.Save(args[1], Detection.Scan(null, null, args.Length == 3 ? args[2] : null)); return 0; }
                if ((args.Length == 2 || args.Length == 3) && args[0] == "--metadata")
                {
                    string steam = Detection.FindSteam();
                    uint appId = App.DefaultAppId;
                    if (args.Length == 3) { uint parsed; if (UInt32.TryParse(args[2], out parsed) && parsed != 0) appId = parsed; }
                    else
                    {
                        var probe = SteamAccount.ProbeIsolated(steam);
                        if (probe.Known && probe.Owned && probe.AppId != 0) appId = probe.AppId;
                    }
                    App.Save(args[1], Detection.ReadAppInfo(steam, appId));
                    return 0;
                }
                if (args.Length == 1 && args[0] == "--assist") return BridgeRuntime.RunAssist();
                if (args.Length == 1 && args[0] == "--watch") return InstallService.Watch();
                if (args.Length == 1 && args[0] == "--bridge") return BridgeRuntime.Run();
                bool created;
                using (var mutex = new Mutex(true, @"Local\NTESteamBridgeManager", out created))
                {
                    if (!created) return 0;
                    using (var form = new MainForm())
                    {
                        if ((args.Length == 2 || args.Length == 3) && args[0] == "--preview") { form.SavePreview(args[1], args.Length == 3 ? args[2] : null); return 0; }
                        Application.Run(form);
                    }
                }
                return 0;
            }
            catch (Exception e) { MessageBox.Show(App.UserMessage(e), "NTE Steam Bridge", MessageBoxButtons.OK, MessageBoxIcon.Error); return 1; }
#endif
        }
    }
}
