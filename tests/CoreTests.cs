using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace NTESteamBridge
{
    internal static class CoreTests
    {
        private static int passed;
        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("FAIL: " + message);
            passed++;
        }
        private static void Throws<T>(Action action, string message) where T : Exception
        {
            try { action(); }
            catch (T) { passed++; return; }
            throw new InvalidOperationException("FAIL (expected " + typeof(T).Name + "): " + message);
        }

        private static byte[] MakeBinaryObject(Dictionary<string, object> obj, List<string> keyTable)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms, Encoding.UTF8))
            {
                WriteObject(w, obj, keyTable);
                return ms.ToArray();
            }
        }
        private static void WriteObject(BinaryWriter w, Dictionary<string, object> obj, List<string> keyTable)
        {
            foreach (var pair in obj)
            {
                var sub = pair.Value as Dictionary<string, object>;
                if (sub != null)
                {
                    w.Write((byte)0);
                    WriteKey(w, pair.Key, keyTable);
                    WriteObject(w, sub, keyTable);
                }
                else if (pair.Value is string)
                {
                    w.Write((byte)1);
                    WriteKey(w, pair.Key, keyTable);
                    w.Write(Encoding.UTF8.GetBytes((string)pair.Value));
                    w.Write((byte)0);
                }
                else if (pair.Value is uint)
                {
                    w.Write((byte)2);
                    WriteKey(w, pair.Key, keyTable);
                    w.Write((uint)pair.Value);
                }
            }
            w.Write((byte)8);
        }
        private static void WriteKey(BinaryWriter w, string key, List<string> keyTable)
        {
            if (keyTable != null)
            {
                int idx = keyTable.IndexOf(key);
                if (idx < 0) { idx = keyTable.Count; keyTable.Add(key); }
                w.Write((uint)idx);
            }
            else
            {
                w.Write(Encoding.UTF8.GetBytes(key));
                w.Write((byte)0);
            }
        }
        private static void WriteAppInfoV29(string path, uint appId, Dictionary<string, object> appinfo)
        {
            var keys = new List<string>();
            byte[] payload = MakeBinaryObject(new Dictionary<string, object> { { "appinfo", appinfo } }, keys);
            using (var fs = File.Create(path))
            using (var w = new BinaryWriter(fs, Encoding.UTF8))
            {
                w.Write((uint)0x07564429);
                w.Write((uint)1); // universe
                long tableOffsetPos = fs.Position;
                w.Write((long)0);
                w.Write(appId);
                w.Write((uint)(60 + payload.Length));
                w.Write(new byte[60]);
                w.Write(payload);
                w.Write((uint)0); // terminator
                long tablePos = fs.Position;
                w.Write(keys.Count);
                foreach (string k in keys) { w.Write(Encoding.UTF8.GetBytes(k)); w.Write((byte)0); }
                fs.Position = tableOffsetPos;
                w.Write(tablePos);
            }
        }
        private static void WriteShard(string path, uint appId, Dictionary<string, object> appinfo)
        {
            var keys = new List<string>();
            byte[] payload = MakeBinaryObject(new Dictionary<string, object> { { "appinfo", appinfo } }, keys);
            byte[] tableBytes;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms, Encoding.UTF8))
            {
                foreach (string k in keys) { w.Write(Encoding.UTF8.GetBytes(k)); w.Write((byte)0); }
                tableBytes = ms.ToArray();
            }
            using (var fs = File.Create(path))
            using (var w = new BinaryWriter(fs, Encoding.UTF8))
            {
                w.Write((uint)((0x075644 << 8) | 42));
                w.Write((uint)1); w.Write((uint)0); w.Write((uint)256); // universe, shard index, shard count
                w.Write((uint)1); // apps
                w.Write((uint)16); // indexSize
                w.Write((uint)keys.Count);
                w.Write((uint)tableBytes.Length);
                w.Write((uint)(20 + payload.Length)); // dataSize
                w.Write((uint)0); w.Write((uint)0); // CRCs
                // index entry
                w.Write(appId);
                w.Write((uint)0); // offset
                w.Write((uint)(20 + payload.Length)); // size
                w.Write((uint)0); // summary
                // string table
                w.Write(tableBytes);
                // record data (20-byte SHA1 placeholder + binary object)
                w.Write(new byte[20]);
                w.Write(payload);
            }
        }
        private static void WriteFakePe64(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            byte[] data = new byte[256];
            data[0] = 0x4D; data[1] = 0x5A; // MZ
            BitConverter.GetBytes(0x40).CopyTo(data, 0x3C);
            data[0x40] = 0x50; data[0x41] = 0x45; // PE\0\0
            data[0x44] = 0x64; data[0x45] = 0x86; // AMD64 (0x8664)
            File.WriteAllBytes(path, data);
        }

        private static Dictionary<string, object> MakeAppInfo(string launchExe, string buildId, string manifestGid, string depotId = "4508341", string appName = null)
        {
            var info = new Dictionary<string, object>
            {
                { "config", new Dictionary<string, object> {
                    { "launch", new Dictionary<string, object> {
                        { "0", new Dictionary<string, object> {
                            { "executable", "mac/NTE.app" },
                            { "config", new Dictionary<string, object> { { "oslist", "macos" } } }
                        } },
                        { "1", new Dictionary<string, object> {
                            { "executable", launchExe },
                            { "config", new Dictionary<string, object> { { "oslist", "windows" } } }
                        } }
                    } }
                } },
                { "depots", new Dictionary<string, object> {
                    { "branches", new Dictionary<string, object> {
                        { "public", new Dictionary<string, object> { { "buildid", buildId } } }
                    } },
                    { depotId, new Dictionary<string, object> {
                        { "manifests", new Dictionary<string, object> {
                            { "public", new Dictionary<string, object> { { "gid", manifestGid } } }
                        } }
                    } }
                } }
            };
            if (!String.IsNullOrEmpty(appName))
                info["common"] = new Dictionary<string, object> { { "name", appName } };
            return info;
        }

        public static void Main(string[] args)
        {
            string temp = Path.Combine(Path.GetTempPath(), "nte-bridge-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                KeyValuesTests(temp);
                RelativeExecutableTests();
                InstallLifecycleTests(temp);
                DetectionTests(temp);
                BridgeHelperTests();
                WindowsSettingsTests();
                Console.WriteLine("PASS " + passed + " CoreTests assertions");
            }
            finally
            {
                try { Directory.Delete(temp, true); } catch (IOException) { }
            }
        }

        private static void KeyValuesTests(string temp)
        {
            var parsed = KeyValues.Parse("\"AppState\"\n{\n\"appid\"\t\"4508340\"\n\"installdir\"\t\"NTE Steam CN Bridge\"\n}");
            var acf = KeyValues.Child(parsed, "AppState");
            Check(KeyValues.String(acf, "appid") == "4508340", "KV parse appid");
            Check(KeyValues.String(acf, "installdir") == "NTE Steam CN Bridge", "KV parse installdir");
            string rendered = KeyValues.Render(parsed);
            var reparsed = KeyValues.Parse(rendered);
            Check(KeyValues.String(KeyValues.Child(reparsed, "AppState"), "appid") == "4508340", "KV roundtrip");

            string appInfoPath = Path.Combine(temp, "appinfo.vdf");
            WriteAppInfoV29(appInfoPath, App.GlobalAppId, MakeAppInfo("NTEGlobal/NTEGlobalLauncher.exe", "123456", "9876543210", "4508341", "NTE: Neverness to Everness"));
            var meta = KeyValues.ReadAppInfo(appInfoPath, App.GlobalAppId);
            Check(meta.AppId == App.GlobalAppId, "appinfo v29 appid 4508340");
            Check(meta.AppName == "NTE: Neverness to Everness", "appinfo v29 app name");
            Check(meta.Build == "123456", "appinfo v29 buildid");
            Check(meta.Executable == @"NTEGlobal\NTEGlobalLauncher.exe", "appinfo v29 picks windows entry and normalizes slash: " + meta.Executable);
            Check(meta.Depots.ContainsKey("4508341") && meta.Depots["4508341"] == "9876543210", "appinfo v29 depot");

            string shardPath = Path.Combine(temp, "appinfo_80.vdf");
            WriteShard(shardPath, App.DefaultAppId, MakeAppInfo("NTETW/NTETWLauncher.exe", "27403604", "4561094533378129102", "4706891", "異環"));
            var shardMeta = KeyValues.ReadAppInfoShard(shardPath, App.DefaultAppId);
            Check(shardMeta.AppId == App.DefaultAppId, "shard appid 4706890");
            Check(shardMeta.AppName == "異環", "shard app name 異環");
            Check(shardMeta.Build == "27403604", "shard buildid");
            Check(shardMeta.Executable == @"NTETW\NTETWLauncher.exe", "shard nested exe NTETW");
            Check(shardMeta.Depots["4706891"] == "4561094533378129102", "shard depot 4706891");
        }

        private static void RelativeExecutableTests()
        {
            Check(InstallFiles.ValidRelativeExecutable("NTELauncher.exe"), "flat exe valid");
            Check(InstallFiles.ValidRelativeExecutable(@"NTEGlobal\NTEGlobalLauncher.exe"), "nested exe valid");
            Check(InstallFiles.ValidRelativeExecutable("Client/WindowsNoEditor/HT/Binaries/Win64/HTGame.exe"), "deep slash exe valid");
            Check(!InstallFiles.ValidRelativeExecutable(""), "empty rejected");
            Check(!InstallFiles.ValidRelativeExecutable(@"C:\Windows\notepad.exe"), "rooted path rejected");
            Check(!InstallFiles.ValidRelativeExecutable(@"\NTE\foo.exe"), "leading slash rejected");
            Check(!InstallFiles.ValidRelativeExecutable(@"..\escape.exe"), "traversal rejected");
            Check(!InstallFiles.ValidRelativeExecutable(@"NTE\..\escape.exe"), "nested traversal rejected");
            Check(!InstallFiles.ValidRelativeExecutable(@"NTE\.\foo.exe"), "dot segment rejected");
            Check(!InstallFiles.ValidRelativeExecutable(@"NTE\readme.txt"), "non-exe rejected");
        }

        private static void InstallLifecycleTests(string temp)
        {
            string frontend = Path.Combine(temp, "NTEBridge.exe");
            File.WriteAllBytes(frontend, Encoding.UTF8.GetBytes("FAKE-BRIDGE-V1"));
            string frontendV2 = Path.Combine(temp, "NTEBridgeV2.exe");
            File.WriteAllBytes(frontendV2, Encoding.UTF8.GetBytes("FAKE-BRIDGE-V2"));

            // Test nested executable (NTETW\NTETWLauncher.exe) on 4706890
            RunLifecycleCase(Path.Combine(temp, "tw4706890"), frontend, frontendV2, @"NTETW\NTETWLauncher.exe", App.DefaultAppId, "4706891", "異環");
            // Test nested executable (NTEGlobal\NTEGlobalLauncher.exe) on 4508340
            RunLifecycleCase(Path.Combine(temp, "nested"), frontend, frontendV2, @"NTEGlobal\NTEGlobalLauncher.exe", App.GlobalAppId, "4508341", "NTE: Neverness to Everness");
            // Test flat executable (NTELauncher.exe) on 4508340
            RunLifecycleCase(Path.Combine(temp, "flat"), frontend, frontendV2, "NTELauncher.exe", App.GlobalAppId, "4508341", "NTE: Neverness to Everness");

            // Test symlink/extra unknown file safety
            string badCase = Path.Combine(temp, "conflict");
            string badApps = Path.Combine(badCase, "steam", "steamapps");
            string badBridge = Path.Combine(badApps, "common", App.BridgeFolderName);
            Directory.CreateDirectory(badBridge);
            File.WriteAllText(Path.Combine(badBridge, "unknown.dat"), "keep me");
            var badFiles = new InstallFiles(Path.Combine(badCase, "home"));
            string badManifest = Path.Combine(badApps, "appmanifest_4706890.acf");
            Throws<IOException>(() => badFiles.RepairOriginal(badBridge, badManifest, 76561198000000001UL, App.DefaultAppId), "unknown file blocks repair");
            Check(File.Exists(Path.Combine(badBridge, "unknown.dat")), "unknown file preserved");
        }

        private static void RunLifecycleCase(string caseDir, string frontend, string frontendV2, string relExe, uint appId, string depotId, string appName)
        {
            string home = Path.Combine(caseDir, "home");
            string steam = Path.Combine(caseDir, "steam");
            string apps = Path.Combine(steam, "steamapps");
            Directory.CreateDirectory(apps);
            string manifest = Path.Combine(apps, "appmanifest_" + appId + ".acf");
            string originalAcf = "\"AppState\"\n{\n\t\"appid\"\t\"" + appId + "\"\n\t\"installdir\"\t\"" + appName + "\"\n\t\"buildid\"\t\"100\"\n}\n";
            File.WriteAllText(manifest, originalAcf, new UTF8Encoding(false));

            var files = new InstallFiles(home);
            var meta = new Metadata { AppId = appId, AppName = appName, Build = "200", Executable = relExe };
            meta.Depots[depotId] = "111";

            var state = files.Prepare(steam, manifest, frontend, meta, 76561198000000001UL, "official", false);
            Check(state.AppId == appId, "prepared state stores appid " + appId);
            string exePath = InstallFiles.ExecutablePath(state.BridgeDirectory, relExe);
            Check(File.Exists(exePath), "prepared exe exists: " + relExe);
            Check(File.Exists(Path.Combine(state.BridgeDirectory, App.MarkerFileName)), "marker exists");

            files.Commit(state);
            Check(InstallFiles.PointsToBridge(KeyValues.Child(KeyValues.Parse(File.ReadAllText(manifest)), "AppState")), "manifest points to bridge");
            Check(!InstallFiles.UpdatePending(state, frontend, meta), "no update pending right after commit");

            // Simulate new build & replaced exe
            var metaV2 = new Metadata { AppId = appId, AppName = appName, Build = "300", Executable = relExe };
            metaV2.Depots[depotId] = "222";
            Check(InstallFiles.UpdatePending(state, frontend, metaV2), "update pending when build changes");
            File.WriteAllBytes(exePath, Encoding.UTF8.GetBytes("OVERWRITTEN"));
            string summary = files.Sync(state, metaV2, frontendV2);
            Check(summary.Contains("300"), "sync reports new build");
            Check(File.ReadAllBytes(exePath).SequenceEqual(File.ReadAllBytes(frontendV2)), "sync repairs exe");
            Check(!InstallFiles.UpdatePending(state, frontendV2, metaV2), "no update pending after sync");

            // Sync rejects changed executable path
            var metaChanged = new Metadata { AppId = appId, AppName = appName, Build = "301", Executable = "Different.exe" };
            metaChanged.Depots[depotId] = "223";
            Throws<InvalidDataException>(() => files.Sync(state, metaChanged, frontendV2), "sync rejects changed executable");

            // Restore cleans up exe, subdirs, marker, bridge dir and restores original manifest
            files.Restore(state);
            files.FinishRestore();
            Check(!Directory.Exists(state.BridgeDirectory), "bridge directory removed after restore: " + relExe);
            Check(File.ReadAllText(manifest) == originalAcf, "original manifest restored");
        }

        private static void DetectionTests(string temp)
        {
            string root = Path.Combine(temp, "NTE");
            string launcherDir = Path.Combine(root, "NTELauncher");
            string configDir = Path.Combine(launcherDir, "Config");
            string gameDir = Path.Combine(root, "Client", "WindowsNoEditor", "HT", "Binaries", "Win64");
            Directory.CreateDirectory(configDir);
            Directory.CreateDirectory(gameDir);

            string rootLauncher = Path.Combine(root, "NTELauncher.exe");
            string subLauncher = Path.Combine(launcherDir, "NTEGame.exe");
            string gameExe = Path.Combine(gameDir, "HTGame.exe");
            File.WriteAllText(rootLauncher, "stub");
            File.WriteAllText(subLauncher, "stub");
            File.WriteAllText(Path.Combine(configDir, "Config.ini"),
                "[General]\r\nGameID=1289\r\nPackageName=com.hottagames.yh\r\n[Game]\r\nPublisher=wanmei\r\n");
            WriteFakePe64(gameExe);
            File.WriteAllText(Path.Combine(gameDir, "HTGameBase.dll"), "stub");
            File.WriteAllText(Path.Combine(gameDir, "WPLauncherSDK_64.dll"), "stub");
            File.WriteAllText(Path.Combine(gameDir, "WPOneSDK_64.dll"), "stub");

            Check(Detection.ValidLauncher(rootLauncher), "root NTELauncher.exe valid");
            Check(Detection.ValidLauncher(subLauncher), "subfolder NTEGame.exe valid");
            Check(GameChannel.IdentifyLauncher(rootLauncher) == "official", "identify root launcher");
            Check(GameChannel.IdentifyLauncher(subLauncher) == "official", "identify sub launcher");
            Check(Detection.ValidGame(gameExe), "HTGame.exe valid");
            Check(GameChannel.IdentifyGame(gameExe) == "official", "identify game");
            Check(Detection.Same(Detection.DetectGameFromLauncher(rootLauncher), gameExe), "auto-detect game from root launcher");
            Check(Detection.Same(Detection.DetectGameFromLauncher(subLauncher), gameExe), "auto-detect game from NTEGame.exe");

            bool ready;
            string status = Detection.ClientStatus(rootLauncher, gameExe, "official", out ready);
            Check(ready && status.Contains("匹配"), "client status ready");
            Check(Detection.Same(Detection.ResolveGame(null, null, false, rootLauncher), gameExe), "ResolveGame auto-fills");
            Check(Detection.ResolveGame(@"C:\invalid\HTGame.exe", gameExe, true, rootLauncher) == @"C:\invalid\HTGame.exe", "ResolveGame honors explicit path");
        }

        private static void BridgeHelperTests()
        {
            Check(BridgeRuntime.AcceptSteamLaunch("4706890", null, false, App.DefaultAppId), "accept SteamAppId 4706890");
            Check(BridgeRuntime.AcceptSteamLaunch("4508340", null, false, App.GlobalAppId), "accept SteamAppId 4508340");
            Check(BridgeRuntime.AcceptSteamLaunch(null, "4508340", false, App.GlobalAppId), "accept SteamGameId 4508340");
            Check(BridgeRuntime.AcceptSteamLaunch(null, null, true, App.DefaultAppId), "accept installed bridge");
            Check(!BridgeRuntime.AcceptSteamLaunch("4732690", "4732690", false, App.DefaultAppId), "reject Endfield AppId");
            Check(!BridgeRuntime.AcceptSteamLaunch("4508340", null, false, App.DefaultAppId), "reject mismatched NTE AppId");

            Check(BridgeRuntime.IsExpectedBridgeProcess("NTESteamBridge", @"NTEGlobal\NTEGlobalLauncher.exe"), "accept manager process");
            Check(BridgeRuntime.IsExpectedBridgeProcess("NTEGlobalLauncher", @"NTEGlobal\NTEGlobalLauncher.exe"), "accept nested bridge exe name");
            Check(!BridgeRuntime.IsExpectedBridgeProcess("Endfield", @"NTEGlobal\NTEGlobalLauncher.exe"), "reject unrelated process");

            string launcher = @"C:\Games\Neverness To Everness\NTELauncher.exe";
            string game = @"C:\Games\Neverness To Everness\Client\WindowsNoEditor\HT\Binaries\Win64\HTGame.exe";
            // SessionPath uses InstallRoot which checks disk, so test LauncherOnly false on game & unrelated
            Check(!BridgeRuntime.LauncherOnly(game, launcher, game), "HTGame.exe is never LauncherOnly");
            Check(!BridgeRuntime.LauncherOnly(@"C:\Windows\explorer.exe", launcher, game), "unrelated exe is not LauncherOnly");

            string assistXml = InstallService.AssistantTaskXml(@"C:\app\NTESteamBridge.exe", @"C:\app");
            Check(assistXml.Contains("--assist") && assistXml.Contains("HighestAvailable"), "assist task XML");
            string watchXml = InstallService.WatchTaskXml(@"C:\app\NTESteamBridge.exe", @"C:\app");
            Check(watchXml.Contains("--watch") && watchXml.Contains("LogonTrigger"), "watch task XML");
        }

        private static void WindowsSettingsTests()
        {
            Check(SteamWindowsSettings.MayRestore("RUNASADMIN", "RUNASADMIN", null), "may restore applied");
            Check(SteamWindowsSettings.MayRestore("HIGHDPIAWARE", "RUNASADMIN", "HIGHDPIAWARE"), "may restore original");
            Check(!SteamWindowsSettings.MayRestore("WIN8RTM", "RUNASADMIN", "HIGHDPIAWARE"), "skip modified value");
        }
    }
}
