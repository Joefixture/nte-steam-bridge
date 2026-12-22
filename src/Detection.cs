using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace NTESteamBridge
{
    internal static class Detection
    {
        public static string FindSteam()
        {
            // SteamPath can point at a leftover install after Steam was moved; the running client is authoritative.
            foreach (var process in System.Diagnostics.Process.GetProcessesByName("steam"))
                using (process)
                {
                    try { string exe = process.MainModule.FileName; if (File.Exists(exe)) return Path.GetDirectoryName(Path.GetFullPath(exe)); }
                    catch (System.ComponentModel.Win32Exception) { }
                    catch (InvalidOperationException) { }
                }
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
            {
                string path = key == null ? null : Convert.ToString(key.GetValue("SteamPath"));
                if (!String.IsNullOrEmpty(path) && File.Exists(Path.Combine(path, "steam.exe"))) return Path.GetFullPath(path);
            }
            throw App.WithHint(new InvalidOperationException("请先安装并登录 Steam。"));
        }
        public static List<string> Libraries(string steam)
        {
            var paths = new List<string> { steam };
            string file = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
            if (File.Exists(file))
            {
                var folders = KeyValues.Child(KeyValues.Parse(File.ReadAllText(file)), "libraryfolders");
                if (folders != null) foreach (var folder in folders)
                    {
                        uint id; if (!UInt32.TryParse(folder.Key, out id)) continue;
                        string path = KeyValues.String(folder.Value as Dictionary<string, object>, "path") ?? folder.Value as string;
                        if (!String.IsNullOrEmpty(path) && Directory.Exists(path) && !paths.Exists(p => Same(p, path))) paths.Add(Path.GetFullPath(path));
                    }
            }
            return paths;
        }
        public static Metadata ReadAppInfo(string steam, uint appId)
        {
            string file = Path.Combine(steam, "appcache", "appinfo.vdf");
            var shards = KeyValues.AppInfoShards(steam, appId);
            var sources = new List<string>(shards);
            if (File.Exists(file))
            {
                // After switching Steam between stable and beta the other format's cache stays behind; read the newer one.
                DateTime shardTime = shards.Count == 0 ? DateTime.MinValue : File.GetLastWriteTimeUtc(shards[0]);
                if (shardTime > File.GetLastWriteTimeUtc(file)) sources.Add(null); else sources.Insert(0, null);
            }
            var errors = new List<Exception>();
            foreach (string source in sources)
            {
                try { return source == null ? KeyValues.ReadAppInfo(file, appId) : KeyValues.ReadAppInfoShard(source, appId); }
                catch (FileNotFoundException error) { errors.Add(error); }
                catch (InvalidDataException error) { errors.Add(error); }
            }
            var missing = errors.OfType<FileNotFoundException>().FirstOrDefault();
            string message = missing != null ? missing.Message : errors.Count > 0 ? errors[0].Message
                : "Steam 尚未生成游戏元数据缓存：" + file + "。请在 Steam 中打开《异环》的库页面，完全退出 Steam 后重新打开，再重试。";
            throw App.WithHint(new FileNotFoundException(message + "\n\n" + AppInfoDiagnostics(steam), file, missing ?? (errors.Count > 0 ? errors[0] : null)),
                "请在 Steam 游戏库打开《异环》页面，再重新检测。");
        }
        internal static string AppInfoDiagnostics(string steam)
        {
            string cache = Path.Combine(steam, "appcache"), listing;
            try { listing = Directory.Exists(cache) ? String.Join("、", Directory.GetFileSystemEntries(cache).Select(Path.GetFileName).Take(12)) : "目录不存在"; }
            catch (Exception error) { listing = "无法读取（" + error.Message + "）"; }
            string shardDir = Path.Combine(cache, "appinfo"), shards;
            try
            {
                string[] files = Directory.Exists(shardDir) ? Directory.GetFiles(shardDir, "appinfo_*.vdf") : new string[0];
                shards = files.Length + " 个分片" + (files.Length == 0 ? "" : "（" + string.Join("、", files.Take(6).Select(Path.GetFileName)) + "）");
            }
            catch (Exception error) { shards = "无法读取（" + error.Message + "）"; }
            var registered = new List<string>();
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                if (key != null) registered.Add("SteamPath=" + key.GetValue("SteamPath"));
            foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
                using (var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                using (var key = root.OpenSubKey(@"SOFTWARE\Valve\Steam"))
                    if (key != null && key.GetValue("InstallPath") != null) registered.Add("InstallPath=" + key.GetValue("InstallPath"));
            return "诊断信息：appcache 内容：" + (listing.Length == 0 ? "空" : listing) +
                "；appinfo 目录：" + (Directory.Exists(cache) ? shards : "无 appcache") +
                "；Steam 测试版：" + (File.Exists(Path.Combine(steam, "package", "beta")) ? "是" : "否") +
                "；注册表：" + (registered.Count == 0 ? "无" : String.Join("，", registered.Distinct()));
        }
        public static bool Same(string a, string b)
        {
            return a != null && b != null && String.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
        public static string FindLauncher(string channelId)
        {
            var channel = GameChannel.Get(channelId);
            foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
                foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
                    using (var root = RegistryKey.OpenBaseKey(hive, view))
                    using (var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"))
                    {
                        if (key == null) continue;
                        foreach (string name in key.GetSubKeyNames()) using (var item = key.OpenSubKey(name))
                            {
                                if (item == null) continue;
                                bool match = String.Equals(name, "YH", StringComparison.OrdinalIgnoreCase)
                                    || String.Equals(Convert.ToString(item.GetValue("DisplayName")), "异环", StringComparison.OrdinalIgnoreCase);
                                if (!match) continue;
                                string icon = Convert.ToString(item.GetValue("DisplayIcon"));
                                if (!String.IsNullOrEmpty(icon))
                                {
                                    string cleanIcon = icon.Trim().Trim('"');
                                    int comma = cleanIcon.IndexOf(',');
                                    if (comma > 0) cleanIcon = cleanIcon.Substring(0, comma).Trim().Trim('"');
                                    if (GameChannel.IdentifyLauncher(cleanIcon) == channel.Id) return Path.GetFullPath(cleanIcon);
                                }
                                string location = Convert.ToString(item.GetValue("InstallLocation"));
                                if (!String.IsNullOrEmpty(location))
                                {
                                    foreach (string candidate in new[] {
                                        Path.Combine(location, "NTELauncher.exe"),
                                        Path.Combine(location, "NTELauncher", "NTEGame.exe"),
                                        Path.Combine(location, "NTELauncher", "NTELauncher.exe")
                                    })
                                    {
                                        if (GameChannel.IdentifyLauncher(candidate) == channel.Id) return Path.GetFullPath(candidate);
                                    }
                                }
                            }
                    }
            return null;
        }
        internal static string LauncherDirectory(string path)
        {
            if (String.IsNullOrEmpty(path)) return null;
            try
            {
                string full = Path.GetFullPath(path);
                string dir = Path.GetDirectoryName(full);
                if (dir == null) return null;
                if (File.Exists(Path.Combine(dir, "NTEGame.exe")) && File.Exists(Path.Combine(dir, "Config", "Config.ini")))
                    return dir;
                string sub = Path.Combine(dir, "NTELauncher");
                if (File.Exists(Path.Combine(sub, "NTEGame.exe")) && File.Exists(Path.Combine(sub, "Config", "Config.ini")))
                    return sub;
            }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
            catch (PathTooLongException) { }
            return null;
        }
        internal static string InstallRoot(string launcher)
        {
            string launcherDir = LauncherDirectory(launcher);
            if (launcherDir == null) return null;
            string name = Path.GetFileName(launcherDir.TrimEnd('\\', '/'));
            if (String.Equals(name, "NTELauncher", StringComparison.OrdinalIgnoreCase))
                return Path.GetDirectoryName(launcherDir.TrimEnd('\\', '/'));
            return launcherDir;
        }
        public static bool ValidLauncher(string path)
        {
            if (String.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            string file = Path.GetFileName(path);
            if (!file.Equals("NTELauncher.exe", StringComparison.OrdinalIgnoreCase) &&
                !file.Equals("NTEGame.exe", StringComparison.OrdinalIgnoreCase)) return false;
            return LauncherDirectory(path) != null;
        }
        public static bool ValidGame(string path)
        {
            try { return ValidGameFiles(path); }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (ArgumentException) { return false; }
        }
        private static bool ValidGameFiles(string path)
        {
            if (String.IsNullOrEmpty(path) || !File.Exists(path) || !Path.GetFileName(path).Equals("HTGame.exe", StringComparison.OrdinalIgnoreCase)) return false;
            string root = Path.GetDirectoryName(path);
            if (!File.Exists(Path.Combine(root, "HTGameBase.dll")) ||
                !File.Exists(Path.Combine(root, "WPLauncherSDK_64.dll")) ||
                !File.Exists(Path.Combine(root, "WPOneSDK_64.dll"))) return false;
            using (var r = new BinaryReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
            {
                if (r.BaseStream.Length < 64 || r.ReadUInt16() != 0x5a4d) return false;
                r.BaseStream.Position = 0x3c; int offset = r.ReadInt32();
                if (offset < 64 || offset + 6 > r.BaseStream.Length) return false;
                r.BaseStream.Position = offset; return r.ReadUInt32() == 0x4550 && r.ReadUInt16() == 0x8664;
            }
        }
        public static string ClientStatus(string launcher, string game, string channelId, out bool ready)
        {
            var channel = GameChannel.Get(channelId); ready = false;
            if (!ValidLauncher(launcher)) return "未找到" + channel.Name + "启动器，请手动选择 NTELauncher.exe 或 NTEGame.exe";
            string launcherChannel = GameChannel.IdentifyLauncher(launcher);
            if (launcherChannel != channel.Id) return launcherChannel == null ? "无法确认启动器区服，请选择异环官服启动器" : "区服不符，请选择" + channel.Name + "启动器";
            if (!ValidGame(game)) return "未检测到异环客户端，请选择 Client\\WindowsNoEditor\\HT\\Binaries\\Win64\\HTGame.exe";
            string gameChannel = GameChannel.IdentifyGame(game);
            if (gameChannel != channel.Id) return gameChannel == null ? "请在启动器中检查游戏文件" : "区服不符，请选择" + channel.Name + "客户端";
            ready = true; return channel.Name + "启动器与客户端匹配 · 文件结构可用";
        }
        internal static string DetectGameFromLauncher(string launcher)
        {
            if (!ValidLauncher(launcher)) return null;
            try
            {
                string channel = GameChannel.IdentifyLauncher(launcher);
                if (channel == null) return null;
                string root = InstallRoot(launcher);
                if (root == null) return null;
                string candidate = Path.Combine(root, "Client", "WindowsNoEditor", "HT", "Binaries", "Win64", "HTGame.exe");
                if (ValidGame(candidate) && GameChannel.IdentifyGame(candidate) == channel) return Path.GetFullPath(candidate);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
            catch (System.Security.SecurityException) { }
            return null;
        }
        internal static string ResolveGame(string providedGame, string configGame, bool sameChannel, string launcher)
        {
            // An explicit selection wins, so the UI can explain invalid files
            // instead of silently replacing the user's chosen path.
            if (!String.IsNullOrWhiteSpace(providedGame)) return providedGame;
            if (sameChannel && ValidGame(configGame)) return configGame;
            return DetectGameFromLauncher(launcher);
        }
        private static bool UpdatePending(Installation state, string steam)
        {
            if (state == null || state.Phase != "enabled") return false;
            Metadata latest = null;
            try { latest = ReadAppInfo(steam, state.EffectiveAppId); }
            catch (IOException) { }
            catch (InvalidDataException) { }
            try { return InstallFiles.UpdatePending(state, App.FrontendExe, latest); }
            catch (IOException) { return false; }
            catch (InvalidDataException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
        internal static RuntimeConfig SavedPaths(string path)
        {
            if (!File.Exists(path)) return null;
            try
            {
                var config = App.Load<RuntimeConfig>(path);
                if (config == null) return null;
                GameChannel.Get(config.ChannelId);
                return config;
            }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
            catch (InvalidDataException) { return null; }
            catch (FormatException) { return null; }
        }
        public static DetectionResult Scan(string launcher, string game, string channelId = null)
        {
            var result = new DetectionResult();
            try
            {
                if (File.Exists(App.StatePath)) result.Installation = App.Load<Installation>(App.StatePath);
                result.SteamRoot = FindSteam();
                result.Account = SteamAccount.ProbeIsolated(result.SteamRoot);
                if (result.Installation != null && result.Installation.AppId != 0)
                    result.AppId = result.Installation.AppId;
                else if (result.Account != null && result.Account.Owned && result.Account.AppId != 0)
                    result.AppId = result.Account.AppId;
                else
                    result.AppId = App.DefaultAppId;
                RuntimeConfig config = SavedPaths(App.ConfigPath);
                var channel = GameChannel.Get(channelId ?? (config == null ? null : config.ChannelId));
                result.ChannelId = channel.Id;
                bool sameChannel = config != null && GameChannel.Get(config.ChannelId).Id == channel.Id;
                result.Launcher = launcher ?? (sameChannel && ValidLauncher(config.Launcher) ? config.Launcher : FindLauncher(channel.Id));
                result.Game = ResolveGame(game, config == null ? null : config.Game, sameChannel, result.Launcher);
                result.GameStatus = ClientStatus(result.Launcher, result.Game, channel.Id, out result.ClientReady);
                result.UpdatePending = UpdatePending(result.Installation, result.SteamRoot);
            }
            catch (Exception e) { result.Error = App.UserMessage(e); }
            return result;
        }
    }
}
