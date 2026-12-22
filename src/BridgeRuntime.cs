using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

// Steam keeps an asInvoker front end alive. A scheduled high-privilege helper
// owns launcher/overlay operations when Steam itself is not elevated.
// Unlike Endfield, NTEGame.exe MUST stay alive during gameplay because HTGame.exe
// communicates with it via Named Pipe for OneSDK auto-login and role telemetry.
namespace NTESteamBridge
{
    internal static class BridgeRuntime
    {
        private static readonly string Root = App.Home;
        private static RuntimeConfig Config;
        private static uint ActiveAppId { get { return Config == null ? App.DefaultAppId : Config.EffectiveAppId; } }
        private static string Launcher { get { return Config.Launcher; } }
        private static string Game { get { return Config.Game; } }
        private static GameChannel Channel { get { return GameChannel.Get(Config.ChannelId); } }
        private static string TaskName { get { return Config.TaskName; } }
        private static readonly string RequestPath = Path.Combine(Root, "request.json");
        private static readonly string StatusPath = Path.Combine(Root, "status.json");
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

        private static readonly string[] TrackedProcessNames = new[] {
            "NTELauncher.exe", "NTEUpdate.exe", "NTEGame.exe", "NTEBrowser.exe",
            "NTEWebBooster.exe", "NTEErrRep.exe", "HTGame.exe",
            "CrashCapture.exe", "CrashClientReporter.exe", "CrashReportClient.exe", "EpicWebHelper.exe"
        };
        private static readonly string[] LauncherProcessNames = new[] {
            "NTELauncher", "NTEUpdate", "NTEGame", "NTEBrowser", "NTEWebBooster"
        };
        private static readonly HashSet<string> LauncherOnlyFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "NTELauncher.exe", "NTEUpdate.exe", "NTEGame.exe", "NTEBrowser.exe", "NTEWebBooster.exe", "NTEErrRep.exe"
        };

        internal sealed class Request
        {
            public bool Delegated { get; set; }
            public int BrokerPid { get; set; }
            public long BrokerStartTicks { get; set; }
            public Dictionary<string, string> SteamEnvironment { get; set; }
            public int Pid { get; set; }
            public long StartTicks { get; set; }
            public string Id { get; set; }
            public int LauncherPid { get; set; }
            public long LauncherStartTicks { get; set; }
            public long SessionStartTicks { get; set; }
        }

        public static int Run()
        {
            Config = App.Load<RuntimeConfig>(App.ConfigPath);
            string appId = Environment.GetEnvironmentVariable("SteamAppId");
            string gameId = Environment.GetEnvironmentVariable("SteamGameId");
            bool installedBridge = IsInstalledBridge();
            bool steamRunning = ConfiguredSteamRunning();
            Log("launch", "SteamAppId=" + (appId ?? "<missing>") + "; SteamGameId=" + (gameId ?? "<missing>") +
                "; installedBridge=" + installedBridge + "; steamRunning=" + steamRunning);
            if (!AcceptSteamLaunch(appId, gameId, installedBridge, ActiveAppId))
                throw App.WithHint(new InvalidOperationException("请打开 NTE Steam Bridge 重新载入游戏。"));
            bool created;
            using (var mutex = new Mutex(true, @"Local\SteamNTECNBridge", out created))
            {
                if (!created) return 0;
                bool administrator = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
                Log("launch", "前端管理员权限=" + administrator);
                if (!administrator) return DelegateLaunch();
                return Bridge();
            }
        }
        public static int RunAssist()
        {
            RestoreNormalPriority();
            Config = App.Load<RuntimeConfig>(App.ConfigPath);
            return Assist();
        }
        // Task Scheduler starts actions at priority 7: below-normal CPU, low I/O and
        // memory priority. Reset it so the launcher and game inherit normal priority.
        internal static void RestoreNormalPriority()
        {
            try
            {
                using (var self = Process.GetCurrentProcess())
                {
                    var before = self.PriorityClass;
                    if (before == ProcessPriorityClass.BelowNormal || before == ProcessPriorityClass.Idle)
                        self.PriorityClass = ProcessPriorityClass.Normal;
                    int memory = 5, io = 2; // MEMORY_PRIORITY_NORMAL, IoPriorityNormal
                    SetProcessInformation(self.Handle, 0, ref memory, 4);
                    NtSetInformationProcess(self.Handle, 33, ref io, 4);
                    if (before != self.PriorityClass) Log("launch", "辅助程序优先级 " + before + " → " + self.PriorityClass + "。");
                }
            }
            catch (Exception error) { Log("launch", "无法调整辅助程序优先级：" + error.Message); }
        }
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref int info, int size);
        [DllImport("ntdll.dll")]
        private static extern int NtSetInformationProcess(IntPtr process, int infoClass, ref int info, int size);

        private static int DelegateLaunch()
        {
            Request request;
            using (var self = Process.GetCurrentProcess())
                request = new Request
                {
                    Delegated = true,
                    Pid = self.Id,
                    StartTicks = self.StartTime.ToUniversalTime().Ticks,
                    Id = Guid.NewGuid().ToString("N"),
                    SteamEnvironment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                };
            foreach (DictionaryEntry value in Environment.GetEnvironmentVariables())
            {
                string name = Convert.ToString(value.Key);
                if (name.StartsWith("Steam", StringComparison.OrdinalIgnoreCase) || name.StartsWith("GameOverlay", StringComparison.OrdinalIgnoreCase))
                    request.SteamEnvironment[name] = Convert.ToString(value.Value);
            }
            WriteJson(RequestPath, request);
            Status(request, "broker-waiting", "等待管理员辅助程序启动。");
            ScheduledTasks.Run(TaskName);
            bool brokerStarted = false, missingBroker = false;
            int brokerPid = 0; long brokerTicks = 0;
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (true)
            {
                try
                {
                    var status = Json.Deserialize<Dictionary<string, object>>(ReadShared(StatusPath));
                    if (Convert.ToString(status["id"]) == request.Id)
                    {
                        string state = Convert.ToString(status["state"]);
                        if (state == "finished") return 0;
                        if (state == "broker-error") return 1;
                    }
                    if (!brokerStarted)
                    {
                        var current = Json.Deserialize<Request>(ReadShared(RequestPath));
                        if (current.Id == request.Id && current.BrokerPid > 0)
                        {
                            brokerPid = current.BrokerPid; brokerTicks = current.BrokerStartTicks;
                            brokerStarted = true;
                        }
                    }
                }
                catch (IOException) { }
                if (brokerStarted && CreationTicks(brokerPid) != brokerTicks)
                {
                    if (missingBroker) throw App.WithHint(new InvalidOperationException("启动中断，请重新载入游戏。"));
                    missingBroker = true;
                }
                if (!brokerStarted && DateTime.UtcNow >= deadline) throw App.WithHint(new TimeoutException("启动超时，请重试。若仍超时，请重新载入游戏。"));
                Thread.Sleep(brokerStarted ? 500 : 200);
            }
        }
        private static int DelegatedAssist(Request request)
        {
            if (!BridgeAlive(request)) return 0;
            try
            {
                using (var self = Process.GetCurrentProcess()) { request.BrokerPid = self.Id; request.BrokerStartTicks = self.StartTime.ToUniversalTime().Ticks; }
                WriteJson(RequestPath, request);
                if (request.SteamEnvironment != null)
                    foreach (var item in request.SteamEnvironment)
                        if (item.Key.StartsWith("Steam", StringComparison.OrdinalIgnoreCase) || item.Key.StartsWith("GameOverlay", StringComparison.OrdinalIgnoreCase))
                            Environment.SetEnvironmentVariable(item.Key, item.Value);
                Environment.SetEnvironmentVariable("SteamAppId", ActiveAppId.ToString());
                Environment.SetEnvironmentVariable("SteamGameId", ActiveAppId.ToString());
                Environment.SetEnvironmentVariable("SteamOverlayGameId", ActiveAppId.ToString());
                Environment.SetEnvironmentVariable("SteamClientLaunch", "1");
                string renderer = Path.Combine(Config.SteamRoot, "GameOverlayRenderer64.dll");
                IntPtr module = LoadLibraryEx(renderer, IntPtr.Zero, 8);
                if (module == IntPtr.Zero)
                    throw App.WithHint(new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Steam 叠加层启动失败，请重启 Steam。"));
                Log("launch", "管理员辅助程序已初始化 Steam 原生叠加层。");
                request.SteamEnvironment = null;
                WriteJson(RequestPath, request);
                int result = Bridge(request);
                Status(request, result == 0 ? "finished" : "broker-error", result == 0 ? "本轮游戏已退出。" : "游戏启动未完成。");
                return result;
            }
            catch (Exception error)
            {
                MessageBox.Show(App.UserMessage(error), "游戏启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Status(request, "broker-error", error.Message);
                return 1;
            }
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, int flags);

        internal static bool AcceptSteamLaunch(string appId, string gameId, bool installedBridge, uint expectedAppId)
        {
            string expected = expectedAppId.ToString();
            return installedBridge || String.Equals((appId ?? "").Trim(), expected, StringComparison.Ordinal) ||
                String.Equals((gameId ?? "").Trim(), expected, StringComparison.Ordinal);
        }
        private static bool IsInstalledBridge()
        {
            if (!File.Exists(App.StatePath)) return false;
            var state = App.Load<Installation>(App.StatePath);
            if (state.Phase != "enabled" || !Detection.Same(state.SteamRoot, Config.SteamRoot) ||
                !InstallFiles.ValidRelativeExecutable(state.Executable)) return false;
            return Detection.Same(Application.ExecutablePath, InstallFiles.ExecutablePath(state.BridgeDirectory, state.Executable));
        }
        private static bool ConfiguredSteamRunning()
        {
            string steamExe = Path.Combine(Config.SteamRoot, "steam.exe");
            foreach (var process in Process.GetProcessesByName("steam"))
                using (process)
                {
                    if (Detection.Same(ImagePath(process.Id), steamExe)) return true;
                }
            return false;
        }
        internal static bool SessionPath(string path, string launcher, string game)
        {
            if (String.IsNullOrEmpty(path)) return false;
            string full;
            try { full = Path.GetFullPath(path); }
            catch (ArgumentException) { return false; }
            string root = Detection.InstallRoot(launcher);
            if (!String.IsNullOrEmpty(root) && full.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return true;
            string launcherDir = Detection.LauncherDirectory(launcher);
            if (!String.IsNullOrEmpty(launcherDir) && full.StartsWith(launcherDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return true;
            if (!String.IsNullOrEmpty(game))
            {
                string gameDir = Path.GetDirectoryName(Path.GetFullPath(game));
                if (!String.IsNullOrEmpty(gameDir) && full.StartsWith(gameDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
        private static bool IsSessionPath(string path) { return SessionPath(path, Launcher, Game); }

        private static int Bridge(Request owner = null)
        {
            Request request = null;
            var ownedLaunchers = new Dictionary<int, long>();
            long sessionStartTicks = 0;
            bool launchedHere = false;
            try
            {
                if (owner != null && !BridgeAlive(owner)) return 0;
                bool ready;
                string clientStatus = Detection.ClientStatus(Launcher, Game, Channel.Id, out ready);
                if (!ready) throw App.WithHint(new InvalidOperationException(clientStatus));
                Log("bridge", "启动 " + Channel.Name + "；SteamAppId=" + Environment.GetEnvironmentVariable("SteamAppId"));
                if (GameRunning()) throw App.WithHint(new InvalidOperationException("《异环》已在运行，请退出后再从 Steam 启动。"));
                if (LauncherRunning()) throw App.WithHint(new InvalidOperationException("请在右下角系统托盘退出异环启动器，再从 Steam 启动。"));
                if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                    throw App.WithHint(new InvalidOperationException("请以管理员身份运行本工具，重新载入游戏。"));

                using (var self = Process.GetCurrentProcess())
                    request = owner ?? new Request { Pid = self.Id, StartTicks = self.StartTime.ToUniversalTime().Ticks, Id = Guid.NewGuid().ToString("N") };

                string launchArgs = String.Equals(Path.GetFileName(Launcher), "NTEGame.exe", StringComparison.OrdinalIgnoreCase)
                    ? "/launcher /directly"
                    : "";
                var info = new ProcessStartInfo
                {
                    FileName = Launcher,
                    Arguments = launchArgs,
                    WorkingDirectory = Path.GetDirectoryName(Launcher),
                    UseShellExecute = false
                };
                info.EnvironmentVariables["SteamAppId"] = ActiveAppId.ToString();
                info.EnvironmentVariables["SteamGameId"] = ActiveAppId.ToString();
                info.EnvironmentVariables["SteamOverlayGameId"] = ActiveAppId.ToString();
                info.EnvironmentVariables["SteamClientLaunch"] = "1";

                if (owner != null && !BridgeAlive(owner)) return 0;
                sessionStartTicks = DateTime.UtcNow.Ticks;
                request.SessionStartTicks = sessionStartTicks;
                using (var launcher = Process.Start(info))
                {
                    launchedHere = true;
                    long started = launcher.StartTime.ToUniversalTime().Ticks;
                    ownedLaunchers[launcher.Id] = started;
                    request.LauncherPid = launcher.Id;
                    request.LauncherStartTicks = started;
                    if (started < sessionStartTicks) sessionStartTicks = started;
                    request.SessionStartTicks = sessionStartTicks;
                    WriteJson(RequestPath, request);
                    Log("bridge", "打开" + Channel.Name + "启动器 PID=" + launcher.Id);
                }
                if (owner == null)
                {
                    ScheduledTasks.Run(TaskName);
                }
                else
                {
                    var watcher = new Thread(delegate() { WatchBridge(request); });
                    watcher.IsBackground = true;
                    watcher.Start();
                }

                // Show the official launcher normally so the player can update or click Start.
                // Wait while any session launcher process is alive; closing it ends Steam play time.
                Log("bridge", "等待用户或启动器启动《异环》客户端。");
                var launcherGone = DateTime.MaxValue;
                while (!GameRunning())
                {
                    if (owner != null && !BridgeAlive(owner)) return 0;
                    if (LauncherRunning()) launcherGone = DateTime.MaxValue;
                    else if (launcherGone == DateTime.MaxValue) launcherGone = DateTime.UtcNow;
                    else if (DateTime.UtcNow - launcherGone > TimeSpan.FromSeconds(15))
                    {
                        Log("bridge", "启动器已关闭，结束 Steam 本次运行。");
                        return 0;
                    }
                    Thread.Sleep(500);
                }

                // Keep NTEGame.exe alive for the whole session so OneSDK login/pipes continue working.
                Log("bridge", "检测到《异环》客户端，跟踪游玩时长（保留启动器以维持 OneSDK 登录）。");
                while (GameRunning())
                {
                    if (owner != null && !BridgeAlive(owner)) return 0;
                    Thread.Sleep(1000);
                }
                Log("bridge", "《异环》已退出，等待 2 秒后清理本轮启动器。");
                Thread.Sleep(2000);
                return 0;
            }
            catch (Exception error)
            {
                Log("bridge", "错误：" + error.Message);
                MessageBox.Show(App.UserMessage(error), "游戏启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
            finally
            {
                if (launchedHere && !GameRunning())
                {
                    TrackSession(ownedLaunchers, sessionStartTicks);
                    CloseOwnedLaunchers(ownedLaunchers, true);
                }
            }
        }

        private static int Assist()
        {
            Request request;
            try { request = Json.Deserialize<Request>(File.ReadAllText(RequestPath)); }
            catch (Exception error) { Log("watch", "无法读取本轮启动记录：" + error.Message); return 1; }
            if (request.Delegated) return DelegatedAssist(request);
            if (!BridgeAlive(request))
            {
                CleanupStoppedSession(request);
                return 0;
            }
            WatchBridge(request);
            return 0;
        }

        private static void WatchBridge(Request request)
        {
            var owned = SessionRoot(request);
            long sessionStart = request.SessionStartTicks;
            Log("watch", "监护已就绪；桥接 PID=" + request.Pid + "，启动器根 PID=" + request.LauncherPid);
            var nextScan = DateTime.MinValue;
            while (BridgeAlive(request))
            {
                if (DateTime.UtcNow >= nextScan)
                {
                    TrackSession(owned, sessionStart);
                    if (ReadyGameWindow(owned) != 0)
                    {
                        RemoveLauncherOverlay(owned);
                    }
                    nextScan = DateTime.UtcNow.AddMilliseconds(2000);
                }
                Thread.Sleep(500);
            }
            Log("watch", "桥接已结束，清理本轮残留进程。");
            TrackSession(owned, sessionStart);
            CloseOwnedLaunchers(owned, false);
            Log("watch", "本轮停止清理完成。");
            Environment.Exit(0);
        }

        private static Dictionary<int, long> SessionRoot(Request request)
        {
            var owned = new Dictionary<int, long>();
            if (request.LauncherPid > 0 && request.LauncherStartTicks > 0)
                owned[request.LauncherPid] = request.LauncherStartTicks;
            return owned;
        }

        private static void CleanupStoppedSession(Request request)
        {
            var owned = SessionRoot(request);
            TrackSession(owned, request.SessionStartTicks);
            CloseOwnedLaunchers(owned, false);
            Log("watch", "启动期间已取消，清理完成。");
        }

        private static void TrackSession(Dictionary<int, long> owned, long sessionStartTicks)
        {
            try
            {
                var where = new StringBuilder();
                for (int i = 0; i < TrackedProcessNames.Length; i++)
                {
                    if (i > 0) where.Append(" OR ");
                    where.Append("Name='").Append(TrackedProcessNames[i]).Append("'");
                }
                var candidates = new List<int[]>();
                using (var searcher = new ManagementObjectSearcher("SELECT ProcessId, ParentProcessId FROM Win32_Process WHERE " + where))
                using (var rows = searcher.Get())
                    foreach (ManagementObject row in rows)
                        using (row) candidates.Add(new[] { Convert.ToInt32(row["ProcessId"]), Convert.ToInt32(row["ParentProcessId"]) });

                long minTicks = sessionStartTicks > 0 ? sessionStartTicks - TimeSpan.TicksPerSecond : 0;
                bool added;
                do
                {
                    added = false;
                    foreach (var candidate in candidates)
                    {
                        int pid = candidate[0], parent = candidate[1];
                        if (owned.ContainsKey(pid)) continue;
                        long started = CreationTicks(pid);
                        if (started <= 0) continue;
                        string path = ImagePath(pid);
                        if (!IsSessionPath(path)) continue;
                        // Adopt either descendants of owned processes OR processes started in this session
                        // (NTELauncher.exe spawns NTEUpdate/NTEGame via ShellExecuteExW and exits quickly).
                        bool fromOwnedParent = owned.ContainsKey(parent) && started >= owned[parent];
                        bool startedThisSession = minTicks > 0 && started >= minTicks;
                        if (!fromOwnedParent && !startedThisSession) continue;
                        owned[pid] = started;
                        added = true;
                    }
                } while (added);
            }
            catch (UnauthorizedAccessException) { }
            catch (COMException) { }
            catch (ManagementException error) { Log("watch", "读取本轮进程树失败：" + error.Message); }
        }

        internal static bool IsExpectedBridgeProcess(string processName, string bridgeExecutable)
        {
            if (String.IsNullOrEmpty(processName)) return false;
            if (String.Equals(processName, "NTESteamBridge", StringComparison.OrdinalIgnoreCase)) return true;
            if (!String.IsNullOrEmpty(bridgeExecutable))
            {
                string expected = Path.GetFileNameWithoutExtension(bridgeExecutable);
                if (!String.IsNullOrEmpty(expected) && String.Equals(processName, expected, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
        private static bool BridgeAlive(Request request)
        {
            if (request == null) return false;
            try
            {
                using (var bridge = Process.GetProcessById(request.Pid))
                    return !bridge.HasExited && bridge.StartTime.ToUniversalTime().Ticks == request.StartTicks &&
                        IsExpectedBridgeProcess(bridge.ProcessName, Config == null ? null : Config.BridgeExecutable);
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
        }
        private static bool LauncherRunning() { return LauncherProcesses().Count != 0; }
        private static Dictionary<int, long> LauncherProcesses()
        {
            var result = new Dictionary<int, long>();
            string root = Detection.InstallRoot(Launcher);
            string launcherDir = Detection.LauncherDirectory(Launcher);
            foreach (string name in LauncherProcessNames)
                foreach (var process in Process.GetProcessesByName(name))
                    using (process)
                    {
                        try
                        {
                            string path = ImagePath(process.Id);
                            if (path == null) continue;
                            bool match = (!String.IsNullOrEmpty(root) && path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) ||
                                (!String.IsNullOrEmpty(launcherDir) && path.StartsWith(launcherDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
                            if (match) result[process.Id] = process.StartTime.ToUniversalTime().Ticks;
                        }
                        catch (InvalidOperationException) { }
                        catch (System.ComponentModel.Win32Exception) { }
                    }
            return result;
        }
        private static int ReadyGameWindow(Dictionary<int, long> owned)
        {
            foreach (var pair in owned)
            {
                if (CreationTicks(pair.Key) != pair.Value || !String.Equals(ImagePath(pair.Key), Game, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    using (var process = Process.GetProcessById(pair.Key))
                        if (process.MainWindowHandle != IntPtr.Zero) return pair.Key;
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
            return 0;
        }
        internal static bool LauncherOnly(string path, string launcher, string game)
        {
            if (String.IsNullOrEmpty(path)) return false;
            string gameDir = String.IsNullOrEmpty(game) ? null : Path.GetDirectoryName(Path.GetFullPath(game));
            string full;
            try { full = Path.GetFullPath(path); }
            catch (ArgumentException) { return false; }
            if (!String.IsNullOrEmpty(gameDir) && full.StartsWith(gameDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                return false;
            if (!SessionPath(full, launcher, game)) return false;
            return LauncherOnlyFileNames.Contains(Path.GetFileName(full));
        }
        private static void CloseOwnedLaunchers(Dictionary<int, long> owned, bool launcherOnly)
        {
            foreach (var pair in owned)
            {
                try
                {
                    using (var process = Process.GetProcessById(pair.Key))
                    {
                        if (process.HasExited || CreationTicks(process.Id) != pair.Value) continue;
                        string path = ImagePath(process.Id);
                        if (!IsSessionPath(path) || (launcherOnly && !LauncherOnly(path, Launcher, Game))) continue;
                        string name = process.ProcessName;
                        process.Kill();
                        process.WaitForExit(500);
                        Log("cleanup", "关闭本轮进程 " + name + " PID=" + process.Id);
                    }
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception error) { Log("bridge", "启动器收尾失败：" + error.Message); }
            }
        }
        private static void RemoveLauncherOverlay(Dictionary<int, long> owned)
        {
            // Steam creates a UI context in both the launcher and the game. Retire only
            // duplicate overlay UI processes attached to our helper or owned launcher
            // once HTGame.exe has its own overlay UI ready, leaving NTEGame.exe running.
            try
            {
                var launcherUis = new List<int>();
                bool gameUiReady = false;
                string pattern = @"(?:^|\s)-gameid\s+" + ActiveAppId + @"(?:\s|$)";
                using (var searcher = new ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name='gameoverlayui64.exe'"))
                using (var rows = searcher.Get())
                    foreach (ManagementObject row in rows)
                        using (row)
                        {
                            string command = Convert.ToString(row["CommandLine"]);
                            if (!Regex.IsMatch(command, pattern)) continue;
                            var match = Regex.Match(command, @"(?:^|\s)-pid\s+(\d+)(?:\s|$)");
                            if (!match.Success) continue;
                            int target = Int32.Parse(match.Groups[1].Value);
                            int ui = Convert.ToInt32(row["ProcessId"]);
                            string path = ImagePath(target);
                            if (String.Equals(path, Game, StringComparison.OrdinalIgnoreCase)) gameUiReady = true;
                            else if (target == Process.GetCurrentProcess().Id && Detection.Same(path, App.RuntimeExe)) launcherUis.Add(ui);
                            else if (owned.ContainsKey(target))
                            {
                                using (var launcher = Process.GetProcessById(target))
                                    if (launcher.StartTime.ToUniversalTime().Ticks == owned[target] && LauncherOnly(path, Launcher, Game))
                                        launcherUis.Add(ui);
                            }
                        }
                if (!gameUiReady) return;
                foreach (int ui in launcherUis)
                    using (var process = Process.GetProcessById(ui))
                    {
                        if (process.ProcessName != "gameoverlayui64") continue;
                        process.Kill();
                        Log("bridge", "关闭启动器重复叠加层 PID=" + ui + "；保留《异环》叠加层和截图通知。");
                    }
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (UnauthorizedAccessException) { }
            catch (COMException) { }
            catch (ManagementException error) { Log("bridge", "叠加层状态检查失败：" + error.Message); }
            catch (System.ComponentModel.Win32Exception error) { Log("bridge", "叠加层收尾失败：" + error.Message); }
        }
        private static bool GameRunning()
        {
            int self; using (var current = Process.GetCurrentProcess()) self = current.Id;
            foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Game)))
                using (process)
                {
                    if (process.Id == self) continue;
                    if (String.Equals(ImagePath(process.Id), Game, StringComparison.OrdinalIgnoreCase)) return true;
                }
            return false;
        }
        private static string ImagePath(int processId)
        {
            IntPtr handle = OpenProcess(0x1000, false, processId);
            if (handle == IntPtr.Zero) return null;
            try
            {
                var path = new StringBuilder(2048);
                int length = path.Capacity;
                return QueryFullProcessImageName(handle, 0, path, ref length) ? path.ToString() : null;
            }
            finally { CloseHandle(handle); }
        }
        private static long CreationTicks(int processId)
        {
            IntPtr handle = OpenProcess(0x1000, false, processId);
            if (handle == IntPtr.Zero) return 0;
            try
            {
                long created, exited, kernel, user;
                return GetProcessTimes(handle, out created, out exited, out kernel, out user) ? DateTime.FromFileTimeUtc(created).Ticks : 0;
            }
            finally { CloseHandle(handle); }
        }
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(int access, bool inherit, int processId);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder path, ref int size);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        private static void Status(Request request, string state, string message)
        {
            WriteJson(StatusPath, new { id = request.Id, state = state });
            Log("assist", message);
        }
        private static string ReadShared(string path)
        {
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(input)) return reader.ReadToEnd();
        }
        private static void WriteJson(string path, object value)
        {
            string temp = path + ".tmp";
            File.WriteAllText(temp, Json.Serialize(value), new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
        }
        [Conditional("DEBUG")]
        private static void Log(string role, string message) { Debug.WriteLine(role + ": " + message); }
    }
}
