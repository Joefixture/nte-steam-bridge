using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using System.Threading;

namespace NTESteamBridge
{
    // Filesystem transaction is separate from Steam/Task Scheduler for fixture tests.
    internal sealed class InstallFiles
    {
        private readonly string home;
        public string StatePath { get { return Path.Combine(home, "installation.json"); } }
        public InstallFiles(string dataDirectory) { home = dataDirectory; }
        internal static string BridgePath(string manifest)
        {
            return Path.Combine(Path.GetDirectoryName(manifest), "common", App.BridgeFolderName);
        }
        internal static bool ValidRelativeExecutable(string executable)
        {
            if (String.IsNullOrWhiteSpace(executable)) return false;
            string normalized = executable.Replace('/', '\\');
            if (normalized.StartsWith("\\") || normalized.EndsWith("\\") || normalized.Contains(":")) return false;
            if (Path.IsPathRooted(normalized)) return false;
            if (!normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
            if (normalized.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;
            string[] segments = normalized.Split('\\');
            foreach (string seg in segments)
            {
                if (String.IsNullOrEmpty(seg) || seg == "." || seg == "..") return false;
                if (seg.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
            }
            try
            {
                string anchor = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "nte-bridge-check"));
                string combined = Path.GetFullPath(Path.Combine(anchor, normalized));
                return combined.StartsWith(anchor + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch (ArgumentException) { return false; }
            catch (NotSupportedException) { return false; }
            catch (PathTooLongException) { return false; }
        }
        internal static string NormalizeExecutable(string executable)
        {
            return (executable ?? "").Trim().Replace('/', '\\').TrimStart('\\');
        }
        internal static string ExecutablePath(string bridgeDirectory, string executable)
        {
            string normalized = NormalizeExecutable(executable);
            if (!ValidRelativeExecutable(normalized)) throw App.WithHint(new InvalidDataException("无效的 Steam 启动文件路径：" + executable), "Steam 启动文件路径异常，请检查元数据。");
            string root = Path.GetFullPath(bridgeDirectory).TrimEnd('\\') + "\\";
            string target = Path.GetFullPath(Path.Combine(root, normalized));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw App.WithHint(new InvalidDataException("Steam 启动文件路径超出桥接目录。"), "Steam 启动文件路径异常，已停止操作。");
            return target;
        }
        private static Exception CannotRepair()
        {
            return App.WithHint(new IOException("无法确认旧安装，已保留原文件。请打开目录检查。"));
        }
        private static bool Linked(string path)
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        private static Dictionary<string, object> ReadRecord(string path, uint appId)
        {
            if (Linked(path)) throw CannotRepair();
            Dictionary<string, object> record;
            try { record = KeyValues.Child(KeyValues.Parse(File.ReadAllText(path)), "AppState"); }
            catch (InvalidDataException) { throw CannotRepair(); }
            if (KeyValues.String(record, "appid") != appId.ToString() || String.IsNullOrWhiteSpace(KeyValues.String(record, "installdir")))
                throw CannotRepair();
            return record;
        }
        internal static bool PointsToBridge(Dictionary<string, object> record)
        {
            return String.Equals(KeyValues.String(record, "installdir"), App.BridgeFolderName, StringComparison.OrdinalIgnoreCase);
        }
        internal static bool NeedsRepair(string manifest, uint appId)
        {
            return Directory.Exists(BridgePath(manifest)) || (File.Exists(manifest) && PointsToBridge(ReadRecord(manifest, appId)));
        }
        private static void CollectEntries(string root, List<string> dirs, List<string> files)
        {
            foreach (string entry in Directory.GetFileSystemEntries(root))
            {
                if (Linked(entry)) throw CannotRepair();
                if (Directory.Exists(entry))
                {
                    dirs.Add(entry);
                    CollectEntries(entry, dirs, files);
                }
                else
                {
                    files.Add(entry);
                }
            }
        }
        // Only the known marker and our own launcher executable (possibly in a subfolder) may be moved automatically.
        private static bool InspectFolder(string directory)
        {
            string common = Path.GetDirectoryName(directory);
            if (Directory.Exists(common) && Linked(common)) throw CannotRepair();
            if (!Directory.Exists(directory)) return false;
            if (Linked(directory)) throw CannotRepair();
            string marker = Path.Combine(directory, App.MarkerFileName);
            var dirs = new List<string>();
            var files = new List<string>();
            CollectEntries(directory, dirs, files);
            if (files.Count == 0 && dirs.Count == 0) return false;
            if (files.Count > 2) throw CannotRepair();
            bool hasMarker = false;
            string exe = null;
            foreach (string file in files)
            {
                if (Detection.Same(file, marker))
                {
                    hasMarker = true;
                }
                else if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && exe == null)
                {
                    exe = file;
                }
                else
                {
                    throw CannotRepair();
                }
            }
            Guid token;
            if (!hasMarker || new FileInfo(marker).Length != 32 || !Guid.TryParseExact(File.ReadAllText(marker), "N", out token) || token == Guid.Empty)
                throw CannotRepair();
            if (exe == null) return false;
            if (FileVersionInfo.GetVersionInfo(exe).ProductName != "NTE Steam Bridge") throw CannotRepair();
            return true;
        }
        // A Steam entry for the bridge is never an original international installation.
        internal string RepairOriginal(string directory, string manifest, ulong owner, uint appId)
        {
            bool confirmed = InspectFolder(directory);
            if (!File.Exists(manifest)) return null;
            var record = ReadRecord(manifest, appId);
            if (!PointsToBridge(record)) return manifest;
            if (owner == 0 || KeyValues.String(record, "LastOwner") != owner.ToString()) throw CannotRepair();
            string backups = Path.Combine(home, "backups"), match = null;
            bool possibleOriginal = false;
            if (Directory.Exists(backups))
            {
                if (Linked(backups)) throw CannotRepair();
                foreach (string folder in Directory.GetDirectories(backups))
                {
                    if (Linked(folder)) throw CannotRepair();
                    possibleOriginal |= File.Exists(Path.Combine(folder, "original.acf"));
                    string managed = Path.Combine(folder, "managed.acf");
                    if (!File.Exists(managed)) continue;
                    var saved = ReadRecord(managed, appId);
                    if (!PointsToBridge(saved) || new[] { "LastUpdated", "LastOwner", "buildid" }.Any(k =>
                        String.IsNullOrEmpty(KeyValues.String(saved, k)) || KeyValues.String(saved, k) != KeyValues.String(record, k))) continue;
                    if (match != null) throw CannotRepair();
                    match = folder;
                }
            }
            if (match == null)
            {
                if (!confirmed || possibleOriginal) throw CannotRepair();
                return null; // Preserve the orphan record in previous.acf for rollback only.
            }
            string original = Path.Combine(match, "original.acf");
            if (!File.Exists(original))
            {
                string previous = Path.Combine(match, "previous.acf");
                if (File.Exists(previous) && !PointsToBridge(ReadRecord(previous, appId))) throw CannotRepair();
                return null;
            }
            if (PointsToBridge(ReadRecord(original, appId))) throw CannotRepair();
            return original;
        }
        public Installation Prepare(string steam, string manifest, string exe, Metadata metadata, ulong owner, string channelId = null, bool repair = false)
        {
            if (File.Exists(StatePath)) throw App.WithHint(new InvalidOperationException("游戏已载入，请先点击“撤回载入国服”。"));
            uint appId = metadata.AppId != 0 ? metadata.AppId : App.DefaultAppId;
            if (!App.IsSupportedAppId(appId)) throw App.WithHint(new InvalidDataException("不支持的 Steam AppID：" + appId));
            string appName = !String.IsNullOrWhiteSpace(metadata.AppName) ? metadata.AppName : App.NameFor(appId);
            string relExe = NormalizeExecutable(metadata.Executable);
            if (!ValidRelativeExecutable(relExe)) throw App.WithHint(new InvalidDataException("Steam 启动文件已变化或无效，请更新工具后重试。"));
            string directory = BridgePath(manifest);
            string original = File.Exists(manifest) ? manifest : null;
            if (repair)
            {
                original = RepairOriginal(directory, manifest, owner, appId);
            }
            else if (Directory.Exists(directory)) throw App.WithHint(new IOException("检测到旧安装，请打开本工具尝试修复。"));
            string backup = Path.Combine(home, "backups", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(backup);
            var state = new Installation
            {
                AppId = appId,
                AppName = appName,
                ChannelId = GameChannel.Get(channelId).Id,
                Version = App.Version,
                SteamRoot = steam,
                ManifestPath = manifest,
                OriginalManifestBackup = Path.Combine(backup, "original.acf"),
                PreviousManifestBackup = Path.Combine(backup, "previous.acf"),
                ManagedManifestBackup = Path.Combine(backup, "managed.acf"),
                BridgeDirectory = directory,
                Token = Guid.NewGuid().ToString("N"),
                TaskName = App.TaskName,
                WasInstalled = original != null,
                Phase = "prepared",
                Executable = relExe
            };
            if (File.Exists(manifest)) File.Copy(manifest, state.PreviousManifestBackup);
            if (state.WasInstalled) File.Copy(original, state.OriginalManifestBackup);
            if (repair && Directory.Exists(directory))
            {
                state.RepairBackup = directory + ".backup-" + state.Token;
                Directory.Move(directory, state.RepairBackup);
            }
            try { App.Save(StatePath, state); }
            catch { UndoRepair(state); throw; }
            try
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, App.MarkerFileName), state.Token);
                string exeTarget = ExecutablePath(directory, state.Executable);
                Directory.CreateDirectory(Path.GetDirectoryName(exeTarget));
                File.Copy(exe, exeTarget);
                var depots = new Dictionary<string, object>();
                foreach (var depot in metadata.Depots) depots[depot.Key] = new Dictionary<string, object> { { "manifest", depot.Value }, { "size", "0" } };
                var appState = new Dictionary<string, object> {
                    { "appid", appId.ToString() }, { "Universe", "1" }, { "name", appName }, { "StateFlags", "4" },
                    { "installdir", Path.GetFileName(directory) }, { "LastUpdated", ((long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds).ToString() },
                    { "SizeOnDisk", new FileInfo(exe).Length.ToString() }, { "buildid", metadata.Build }, { "LastOwner", owner.ToString() },
                    { "UpdateResult", "0" }, { "BytesToDownload", "0" }, { "BytesDownloaded", "0" }, { "BytesToStage", "0" }, { "BytesStaged", "0" },
                    { "AutoUpdateBehavior", "1" }, { "AllowOtherDownloadsWhileRunning", "0" }, { "ScheduledAutoUpdate", "0" },
                    { "InstalledDepots", depots }, { "UserConfig", new Dictionary<string, object> { { "language", "schinese" } } },
                    { "MountedConfig", new Dictionary<string, object> { { "language", "schinese" } } }
                };
                File.WriteAllText(state.ManagedManifestBackup, KeyValues.Render(new Dictionary<string, object> { { "AppState", appState } }), new UTF8Encoding(false));
                return state;
            }
            catch { Rollback(state); throw; }
        }
        public void Commit(Installation state)
        {
            AtomicCopy(state.ManagedManifestBackup, state.ManifestPath);
            state.Phase = "enabled"; App.Save(StatePath, state);
        }
        private static void UndoRepair(Installation state)
        {
            if (state.RepairBackup != null && Directory.Exists(state.RepairBackup))
                Directory.Move(state.RepairBackup, state.BridgeDirectory);
        }
        public void Rollback(Installation state)
        {
            if (File.Exists(state.PreviousManifestBackup)) AtomicCopy(state.PreviousManifestBackup, state.ManifestPath);
            else if (File.Exists(state.ManifestPath)) File.Delete(state.ManifestPath);
            RemoveBridge(state);
            UndoRepair(state);
            if (File.Exists(StatePath)) File.Delete(StatePath);
        }
        public void Restore(Installation state)
        {
            ValidateState(state);
            if (File.Exists(state.ManifestPath))
            {
                bool alreadyRestored = state.Phase == "restoring" && state.WasInstalled &&
                    File.Exists(state.OriginalManifestBackup) && SameBytes(state.ManifestPath, state.OriginalManifestBackup);
                bool uncommitted = state.Phase == "prepared" && File.Exists(state.PreviousManifestBackup) &&
                    SameBytes(state.ManifestPath, state.PreviousManifestBackup);
                if (Linked(state.ManifestPath) || (!alreadyRestored && !uncommitted && !PointsToBridge(ReadRecord(state.ManifestPath, state.EffectiveAppId))))
                    throw App.WithHint(new InvalidOperationException("Steam 安装记录已变更，请保留备份并查看使用说明。"));
            }
            CheckRemoval(state);
            if (state.WasInstalled && !File.Exists(state.OriginalManifestBackup))
                throw App.WithHint(new IOException("找不到原始安装记录备份：" + state.OriginalManifestBackup), "找不到原始备份，请先检查备份文件。");
            state.Phase = "restoring"; App.Save(StatePath, state);
            if (state.WasInstalled) AtomicCopy(state.OriginalManifestBackup, state.ManifestPath);
            else if (File.Exists(state.ManifestPath)) File.Delete(state.ManifestPath);
            RemoveBridge(state);
        }
        public void FinishRestore() { if (File.Exists(StatePath)) File.Delete(StatePath); }
        // Steam steady-state flags that mean an update is queued, running or paused.
        private const uint UpdateFlags = 2 | 256 | 512 | 1024;
        public string Sync(Installation state, Metadata metadata, string frontend)
        {
            ValidateState(state);
            if (state.Phase != "enabled") throw App.WithHint(new InvalidOperationException("上次操作尚未完成，请先点击“撤回载入国服”。"));
            string metaExe = NormalizeExecutable(metadata.Executable);
            string stateExe = NormalizeExecutable(state.Executable);
            if (!String.Equals(metaExe, stateExe, StringComparison.OrdinalIgnoreCase))
                throw App.WithHint(new InvalidDataException("Steam 启动文件已变化，请撤回后重新载入。"));
            if (!File.Exists(state.ManifestPath)) throw App.WithHint(new IOException("找不到安装记录，请撤回后重新载入。"));
            var root = KeyValues.Parse(File.ReadAllText(state.ManifestPath));
            var acf = KeyValues.Child(root, "AppState");
            uint appId = state.EffectiveAppId;
            if (Linked(state.ManifestPath) || !PointsToBridge(acf) || KeyValues.String(acf, "appid") != appId.ToString())
                throw App.WithHint(new InvalidOperationException("Steam 安装记录已变更，请保留备份并查看使用说明。"));
            string marker = Path.Combine(state.BridgeDirectory, App.MarkerFileName);
            if (!Directory.Exists(state.BridgeDirectory) || (!Linked(state.BridgeDirectory) && !Directory.EnumerateFileSystemEntries(state.BridgeDirectory).Any()))
            {
                Guid token;
                if (!Guid.TryParseExact(state.Token, "N", out token) || token == Guid.Empty || !File.Exists(frontend) ||
                    !File.Exists(state.ManagedManifestBackup) || !PointsToBridge(ReadRecord(state.ManagedManifestBackup, appId)) ||
                    KeyValues.String(acf, "LastOwner") != KeyValues.String(ReadRecord(state.ManagedManifestBackup, appId), "LastOwner")) throw CannotRepair();
                InspectFolder(state.BridgeDirectory);
                Directory.CreateDirectory(state.BridgeDirectory);
                using (var writer = new StreamWriter(new FileStream(marker, FileMode.CreateNew, FileAccess.Write))) writer.Write(state.Token);
            }
            if (Linked(Path.GetDirectoryName(state.BridgeDirectory)) || Linked(state.BridgeDirectory) || !File.Exists(marker) || Linked(marker) || File.ReadAllText(marker) != state.Token)
                throw App.WithHint(new IOException("桥接目录标记不匹配，已停止修改：" + state.BridgeDirectory), "无法确认安装目录，已保留文件。请勿手动删除。");

            string previous = KeyValues.String(acf, "buildid");
            var depots = new Dictionary<string, object>();
            foreach (var depot in metadata.Depots) depots[depot.Key] = new Dictionary<string, object> { { "manifest", depot.Value }, { "size", "0" } };
            acf["buildid"] = metadata.Build; acf["InstalledDepots"] = depots; acf["StateFlags"] = "4"; acf["UpdateResult"] = "0";
            foreach (string key in new[] { "BytesToDownload", "BytesDownloaded", "BytesToStage", "BytesStaged", "ScheduledAutoUpdate" }) acf[key] = "0";
            acf.Remove("TargetBuildID"); acf.Remove("FullValidateAfterNextUpdate");
            acf["LastUpdated"] = ((long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds).ToString();
            string pending = state.ManifestPath + "." + Guid.NewGuid().ToString("N") + ".nte-new";
            File.WriteAllText(pending, KeyValues.Render(root), new UTF8Encoding(false));
            try
            {
                AtomicCopy(pending, state.ManifestPath);
                if (File.Exists(state.ManagedManifestBackup) && Path.GetFileName(state.ManagedManifestBackup) == "managed.acf" &&
                    Detection.Same(Path.GetDirectoryName(Path.GetDirectoryName(state.ManagedManifestBackup)), Path.Combine(home, "backups")) &&
                    !Linked(Path.GetDirectoryName(state.ManagedManifestBackup)) && !Linked(state.ManagedManifestBackup))
                    AtomicCopy(pending, state.ManagedManifestBackup);
            }
            finally { File.Delete(pending); }

            // Drop Steam's partial international download for this app only.
            string apps = Path.GetDirectoryName(state.ManifestPath), id = appId.ToString();
            string downloading = Path.Combine(apps, "downloading");
            if (Directory.Exists(Path.Combine(downloading, id))) Directory.Delete(Path.Combine(downloading, id), true);
            if (Directory.Exists(downloading)) foreach (string patch in Directory.GetFiles(downloading, "state_" + id + "_*.patch")) File.Delete(patch);
            if (Directory.Exists(Path.Combine(apps, "temp", id))) Directory.Delete(Path.Combine(apps, "temp", id), true);

            // A finished Steam update may already have replaced the bridge entry point.
            string exe = ExecutablePath(state.BridgeDirectory, state.Executable);
            bool repaired = false, haveFrontend = frontend != null && File.Exists(frontend);
            if (!File.Exists(exe) || (haveFrontend && !SameBytes(exe, frontend)))
            {
                if (!haveFrontend) throw App.WithHint(new IOException("Steam 更新覆盖了启动文件，请撤回后重新载入。"));
                VerifyParentChainNoReparse(state.BridgeDirectory, exe);
                Directory.CreateDirectory(Path.GetDirectoryName(exe));
                AtomicCopy(frontend, exe);
                repaired = true;
            }
            int extra = CountExtraFiles(state.BridgeDirectory, marker, exe);

            var message = new StringBuilder(previous == metadata.Build
                ? "Steam 缓存中的版本未变化（" + metadata.Build + "），已清除更新标记。若 Steam 仍提示更新，请先打开《异环》库页面等待片刻，再同步一次。"
                : "已同步到 Steam 版本 " + metadata.Build + "，无需下载国际服。");
            if (repaired) message.Append(" 已修复被覆盖的桥接程序。");
            if (extra > 0) message.Append(" 桥接目录中有 " + extra + " 项 Steam 下载的国际服文件，可手动删除：" + state.BridgeDirectory);
            return message.ToString();
        }
        private static int CountExtraFiles(string bridgeDir, string marker, string exe)
        {
            int count = 0;
            foreach (string entry in Directory.EnumerateFileSystemEntries(bridgeDir, "*", SearchOption.AllDirectories))
            {
                if (Directory.Exists(entry)) continue;
                if (Detection.Same(entry, marker) || Detection.Same(entry, exe)) continue;
                count++;
            }
            return count;
        }
        public static bool UpdateQueued(string manifest, out string target)
        {
            target = null;
            if (!File.Exists(manifest)) return false;
            var acf = KeyValues.Child(KeyValues.Parse(File.ReadAllText(manifest)), "AppState");
            if (acf == null) return false;
            target = KeyValues.String(acf, "TargetBuildID") ?? "";
            uint flags;
            if (UInt32.TryParse(KeyValues.String(acf, "StateFlags"), out flags) && (flags & UpdateFlags) != 0) return true;
            string bytes = KeyValues.String(acf, "BytesToDownload");
            return !String.IsNullOrEmpty(bytes) && bytes != "0";
        }
        public static bool UpdatePending(Installation state, string frontend, Metadata latest)
        {
            if (state == null || state.Phase != "enabled" || !File.Exists(state.ManifestPath)) return false;
            string target;
            if (UpdateQueued(state.ManifestPath, out target)) return true;
            var acf = KeyValues.Child(KeyValues.Parse(File.ReadAllText(state.ManifestPath)), "AppState");
            if (latest != null && !String.IsNullOrEmpty(latest.Build) && KeyValues.String(acf, "buildid") != latest.Build) return true;
            if (!ValidRelativeExecutable(state.Executable)) return true;
            string exe = ExecutablePath(state.BridgeDirectory, state.Executable);
            return frontend != null && File.Exists(frontend) && (!File.Exists(exe) || !SameBytes(exe, frontend));
        }
        private static bool SameBytes(string a, string b)
        {
            if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
            return File.ReadAllBytes(a).SequenceEqual(File.ReadAllBytes(b));
        }
        private static void AtomicCopy(string source, string target)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            string temp = Path.Combine(Path.GetDirectoryName(target), Path.GetRandomFileName());
            try
            {
                File.Copy(source, temp);
                if (File.Exists(target)) File.Replace(temp, target, null); else File.Move(temp, target);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        private static void ValidateState(Installation state)
        {
            uint appId = state.EffectiveAppId;
            string expected = Path.Combine(Path.GetDirectoryName(state.ManifestPath), "common", App.BridgeFolderName);
            if (!App.IsSupportedAppId(appId) ||
                !Detection.Same(state.BridgeDirectory, expected) ||
                Path.GetFileName(state.ManifestPath) != "appmanifest_" + appId + ".acf" ||
                !ValidRelativeExecutable(state.Executable))
                throw App.WithHint(new InvalidDataException("载入记录异常，已停止修改。请保留备份。"));
        }
        private static void VerifyParentChainNoReparse(string bridgeDirectory, string targetFile)
        {
            string bridgeRoot = Path.GetFullPath(bridgeDirectory).TrimEnd('\\');
            string dir = Path.GetDirectoryName(Path.GetFullPath(targetFile));
            while (!String.IsNullOrEmpty(dir) && dir.Length >= bridgeRoot.Length)
            {
                if (Directory.Exists(dir) && Linked(dir)) throw CannotRepair();
                if (Detection.Same(dir, bridgeRoot)) break;
                dir = Path.GetDirectoryName(dir);
            }
        }
        private static void CheckRemoval(Installation state)
        {
            ValidateState(state);
            if (!Directory.Exists(state.BridgeDirectory)) return;
            string marker = Path.Combine(state.BridgeDirectory, App.MarkerFileName);
            if (Linked(Path.GetDirectoryName(state.BridgeDirectory)) || Linked(state.BridgeDirectory)) throw CannotRepair();
            if (!Directory.EnumerateFileSystemEntries(state.BridgeDirectory).Any()) return;
            if (!File.Exists(marker) || Linked(marker) || File.ReadAllText(marker) != state.Token)
                throw App.WithHint(new IOException("桥接目录标记不匹配，已保留目录：" + state.BridgeDirectory), "无法确认安装目录，已保留文件。请勿手动删除。");
            string exe = ExecutablePath(state.BridgeDirectory, state.Executable);
            VerifyParentChainNoReparse(state.BridgeDirectory, exe);
            if (File.Exists(exe) && Linked(exe)) throw CannotRepair();
        }
        private static void RemoveBridge(Installation state)
        {
            CheckRemoval(state);
            if (!Directory.Exists(state.BridgeDirectory)) return;
            string marker = Path.Combine(state.BridgeDirectory, App.MarkerFileName);
            string exe = ExecutablePath(state.BridgeDirectory, state.Executable);
            if (File.Exists(marker))
            {
                if (File.Exists(exe)) File.Delete(exe);
                string parent = Path.GetDirectoryName(exe);
                string bridgeRoot = Path.GetFullPath(state.BridgeDirectory).TrimEnd('\\');
                while (!String.IsNullOrEmpty(parent) && !Detection.Same(parent, bridgeRoot) &&
                    parent.StartsWith(bridgeRoot + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    if (Directory.Exists(parent) && !Linked(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                    {
                        Directory.Delete(parent);
                        parent = Path.GetDirectoryName(parent);
                    }
                    else break;
                }
                File.Delete(marker);
            }
            if (Directory.GetFileSystemEntries(state.BridgeDirectory).Length == 0) Directory.Delete(state.BridgeDirectory);
        }
    }
    internal static class InstallService
    {
        public static void Enable(DetectionResult scan, Action<string> progress, Action<string> showConflict = null)
        {
            if (!Detection.Same(Detection.FindSteam(), scan.SteamRoot)) throw App.WithHint(new InvalidOperationException("Steam 位置已变更，请点击“重新检测”。"));
            var account = SteamAccount.ProbeIsolated(scan.SteamRoot);
            if (!account.Known || !account.Owned) throw App.WithHint(new InvalidOperationException(account.Error ?? "请先在 Steam 商店将《异环》免费添加入库。"));
            uint appId = account.AppId != 0 ? account.AppId : App.DefaultAppId;
            if (!App.IsSupportedAppId(appId)) throw App.WithHint(new InvalidOperationException("暂不支持此 Steam AppID：" + appId));
            bool ready;
            string clientStatus = Detection.ClientStatus(scan.Launcher, scan.Game, scan.ChannelId, out ready);
            if (!ready) throw App.WithHint(new InvalidOperationException(clientStatus));
            string manifest = FindManifest(scan.SteamRoot, appId);
            string directory = InstallFiles.BridgePath(manifest);
            var files = new InstallFiles(App.Home);
            if (File.Exists(App.StatePath)) throw App.WithHint(new IOException("游戏已载入，请先撤回载入。"));
            bool repair;
            try
            {
                repair = InstallFiles.NeedsRepair(manifest, appId);
                if (repair) files.RepairOriginal(directory, manifest, account.SteamId, appId);
            }
            catch (IOException)
            {
                if (showConflict == null) throw;
                showConflict(Directory.Exists(directory) ? directory : Path.GetDirectoryName(manifest));
                throw new OperationCanceledException();
            }
            EnsureGameClosed();
            using (var restart = SteamSession.Capture(scan.SteamRoot))
            {
                progress("正在正常退出 Steam…"); StopSteam(scan.SteamRoot);
                Metadata metadata;
                try
                {
                    if (!Detection.Same(manifest, FindManifest(scan.SteamRoot, appId)) || repair != InstallFiles.NeedsRepair(manifest, appId))
                        throw App.WithHint(new IOException("安装位置已变更，请重新检测。"));
                    metadata = Detection.ReadAppInfo(scan.SteamRoot, appId);
                }
                catch { restart.Start(); throw; }
                Installation state = null; bool taskCreated = false;
                try
                {
                    progress(repair ? "正在备份旧文件并重新载入…" : "正在备份并载入…");
                    Directory.CreateDirectory(Path.GetDirectoryName(App.RuntimeExe));
                    if (!Detection.Same(System.Reflection.Assembly.GetExecutingAssembly().Location, App.RuntimeExe))
                        File.Copy(System.Reflection.Assembly.GetExecutingAssembly().Location, App.RuntimeExe, true);
                    App.ExtractFrontend();
                    state = files.Prepare(scan.SteamRoot, manifest, App.FrontendExe, metadata, account.SteamId, scan.ChannelId, repair);
                    App.Save(App.ConfigPath, new RuntimeConfig
                    {
                        AppId = state.AppId,
                        ChannelId = state.ChannelId,
                        Launcher = Path.GetFullPath(scan.Launcher),
                        Game = Path.GetFullPath(scan.Game),
                        SteamRoot = scan.SteamRoot,
                        TaskName = state.TaskName,
                        BridgeExecutable = state.Executable
                    });
                    RegisterTask(state.TaskName); taskCreated = true;
                    ScheduledTasks.Register(WatchTaskName, WatchTaskXml(App.RuntimeExe, App.Home));
                    files.Commit(state);
                }
                catch
                {
                    try { if (taskCreated) { DeleteTask(WatchTaskName); DeleteTask(state.TaskName); } }
                    finally { if (state != null) files.Rollback(state); }
                    throw;
                }
                finally { restart.Start(); }
                try { ScheduledTasks.Run(WatchTaskName); } catch (InvalidOperationException) { }
                progress("已载入国服。请等待 Steam 启动完成，再从游戏库开始游戏。");
            }
        }
        public static void Restore(Action<string> progress)
        {
            var state = App.Load<Installation>(App.StatePath);
            if (state.TaskName != App.TaskName) throw App.WithHint(new InvalidOperationException("请用原来的 Windows 账号撤回载入。"));
            using (var restart = SteamSession.Capture(state.SteamRoot))
            {
                EnsureGameClosed(); progress("正在正常退出 Steam…"); StopSteam(state.SteamRoot);
                try
                {
                    var files = new InstallFiles(App.Home);
                    progress("正在还原 Steam 安装状态…"); files.Restore(state);
                    DeleteTask(state.TaskName); DeleteTask(WatchTaskName);
                    if (state.SteamStartup != null && state.SteamStartup.TaskName != state.SteamLaunchTaskName) DeleteTask(state.SteamStartup.TaskName);
                    if (!String.IsNullOrEmpty(state.SteamLaunchTaskName)) DeleteTask(state.SteamLaunchTaskName);
                    SteamWindowsSettings.RestoreStartup(state.SteamStartup, progress);
                    SteamWindowsSettings.RestoreCompatibility(state.SteamCompatibility, progress);
                    files.FinishRestore();
                    if (File.Exists(App.ConfigPath)) File.Delete(App.ConfigPath);
                }
                finally { restart.Start(); }
                progress(state.WasInstalled ? "已撤回国服载入，恢复原来的 Steam 客户端。" : "已撤回国服载入，Steam 将恢复为“安装”。");
            }
        }
        internal static string WatchTaskName { get { return App.TaskName + "-update-watch"; } }
        public static int Watch()
        {
            bool created;
            using (var mutex = new Mutex(true, @"Local\NTESteamBridgeUpdateWatch", out created))
            {
                if (!created) return 0;
                string attempted = null; var retry = DateTime.MinValue;
                while (File.Exists(App.StatePath))
                {
                    Thread.Sleep(3000);
                    try
                    {
                        var state = App.Load<Installation>(App.StatePath);
                        if (state.TaskName != App.TaskName) return 0;
                        string target;
                        if (state.Phase != "enabled" || !InstallFiles.UpdateQueued(state.ManifestPath, out target)) continue;
                        if (target == attempted || DateTime.UtcNow < retry || Busy()) continue;
                        attempted = target;
                        Sync(delegate(string message) { });
                    }
                    catch (Exception) { attempted = null; retry = DateTime.UtcNow.AddMinutes(10); }
                }
            }
            return 0;
        }
        private static bool Busy()
        {
            Mutex manager;
            if (Mutex.TryOpenExisting(@"Local\NTESteamBridgeManager", out manager)) { manager.Dispose(); return true; }
            foreach (string name in new[] { "HTGame", "NTELauncher", "NTEGame", "NTEUpdate" })
                foreach (var p in Process.GetProcessesByName(name)) using (p) return true;
            if (!SteamRunning()) return false;
            using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                return key != null && Convert.ToInt64(key.GetValue("RunningAppID") ?? 0) != 0;
        }
        internal static string WatchTaskXml(string executable, string workingDirectory)
        {
            string sid = System.Security.Principal.WindowsIdentity.GetCurrent().User.Value;
            return "<?xml version=\"1.0\" encoding=\"UTF-16\"?><Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\"><RegistrationInfo><Description>NTE Steam Bridge: keep Steam from downloading the international client after game updates.</Description></RegistrationInfo><Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + sid + "</UserId></LogonTrigger></Triggers><Principals><Principal id=\"Author\"><UserId>" + sid + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals><Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Priority>4</Priority><Enabled>true</Enabled></Settings><Actions Context=\"Author\"><Exec><Command>" + SecurityElement.Escape(executable) + "</Command><Arguments>--watch</Arguments><WorkingDirectory>" + SecurityElement.Escape(workingDirectory) + "</WorkingDirectory></Exec></Actions></Task>";
        }
        public static void Sync(Action<string> progress)
        {
            var state = App.Load<Installation>(App.StatePath);
            if (state.TaskName != App.TaskName) throw App.WithHint(new InvalidOperationException("请切换到原来的 Windows 账号再试。"));
            EnsureGameClosed();
            using (var restart = SteamSession.Capture(state.SteamRoot))
            {
                progress("正在正常退出 Steam…"); StopSteam(state.SteamRoot);
                string summary;
                try
                {
                    progress("正在读取 Steam 最新版本并更新安装记录…");
                    var metadata = Detection.ReadAppInfo(state.SteamRoot, state.EffectiveAppId);
                    summary = new InstallFiles(App.Home).Sync(state, metadata, App.FrontendExe);
                }
                finally { restart.Start(); }
                progress(summary);
            }
        }
        public static string FindManifest(string steam, uint appId)
        {
            string file = "appmanifest_" + appId + ".acf";
            var matches = Detection.Libraries(steam).Select(p => Path.Combine(p, "steamapps", file)).Where(File.Exists).ToArray();
            if (matches.Length > 1) throw App.WithHint(new IOException("检测到多份《异环》，请先在 Steam 中处理重复安装。"));
            return matches.Length == 1 ? matches[0] : Path.Combine(steam, "steamapps", file);
        }
        private static void EnsureGameClosed()
        {
            foreach (string name in new[] { "HTGame", "NTELauncher", "NTEGame", "NTEUpdate" })
                foreach (var p in Process.GetProcessesByName(name)) using (p)
                        throw App.WithHint(new InvalidOperationException("请先退出《异环》游戏，并在系统托盘退出异环启动器。"));
        }
        private static bool SteamRunning()
        {
            bool found = false; foreach (var p in Process.GetProcessesByName("steam")) using (p) found = true; return found;
        }
        private static void StopSteam(string steam)
        {
            if (!SteamRunning()) return;
            using (var p = Process.Start(new ProcessStartInfo(Path.Combine(steam, "steam.exe"), "-shutdown") { UseShellExecute = false })) { }
            var deadline = DateTime.UtcNow.AddSeconds(45);
            while (SteamRunning() && DateTime.UtcNow < deadline) Thread.Sleep(400);
            if (SteamRunning()) throw App.WithHint(new InvalidOperationException("请完全退出 Steam 后重试。"));
            Thread.Sleep(700);
        }
        private static void RegisterTask(string name)
        { ScheduledTasks.Register(name, AssistantTaskXml(App.RuntimeExe, App.Home)); }
        internal static string AssistantTaskXml(string executable, string workingDirectory)
        {
            string sid = System.Security.Principal.WindowsIdentity.GetCurrent().User.Value;
            return "<?xml version=\"1.0\" encoding=\"UTF-16\"?><Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\"><RegistrationInfo><Description>NTE Steam Bridge: official launcher assistant and session cleanup.</Description></RegistrationInfo><Triggers/><Principals><Principal id=\"Author\"><UserId>" + sid + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals><Settings><MultipleInstancesPolicy>Queue</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Priority>4</Priority><Enabled>true</Enabled></Settings><Actions Context=\"Author\"><Exec><Command>" + SecurityElement.Escape(executable) + "</Command><Arguments>--assist</Arguments><WorkingDirectory>" + SecurityElement.Escape(workingDirectory) + "</WorkingDirectory></Exec></Actions></Task>";
        }
        private static void DeleteTask(string name) { ScheduledTasks.Delete(name); }
    }
}
