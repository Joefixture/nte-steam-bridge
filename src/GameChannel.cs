using System;
using System.IO;
using System.Text;

namespace NTESteamBridge
{
    internal sealed class GameChannel
    {
        public static readonly GameChannel Official = new GameChannel("official", "官服（完美世界）", "1289", "com.hottagames.yh", "wanmei");
        public static readonly GameChannel[] All = new[] { Official };
        public readonly string Id, Name, GameId, PackageName, Publisher;
        private GameChannel(string id, string name, string gameId, string packageName, string publisher)
        {
            Id = id;
            Name = name;
            GameId = gameId;
            PackageName = packageName;
            Publisher = publisher;
        }
        public static GameChannel Get(string id)
        {
            if (String.IsNullOrEmpty(id) || id == Official.Id) return Official;
            throw App.WithHint(new InvalidDataException("不支持的服务器类型：" + id), "当前仅支持异环国服官服（完美世界）。");
        }
        public override string ToString() { return Name; }
        public static string IdentifyLauncher(string path)
        {
            if (!Detection.ValidLauncher(path)) return null;
            string launcherDir = Detection.LauncherDirectory(path);
            if (launcherDir == null) return null;
            string configPath = Path.Combine(launcherDir, "Config", "Config.ini");
            if (!File.Exists(configPath)) return null;
            string text;
            try { text = ReadSharedText(configPath); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            foreach (var channel in All)
            {
                bool matchesGame = ContainsKeyValue(text, "GameID", channel.GameId)
                    || ContainsKeyValue(text, "OneAppId", channel.GameId)
                    || ContainsKeyValue(text, "PackageName", channel.PackageName);
                bool matchesPublisher = ContainsKeyValue(text, "Publisher", channel.Publisher);
                if (matchesGame && matchesPublisher) return channel.Id;
            }
            return null;
        }
        public static string IdentifyGame(string path)
        {
            if (!Detection.ValidGame(path)) return null;
            return Official.Id;
        }
        internal static bool ContainsKeyValue(string iniText, string key, string expectedValue)
        {
            if (String.IsNullOrEmpty(iniText) || String.IsNullOrEmpty(key) || String.IsNullOrEmpty(expectedValue)) return false;
            string prefix = key + "=";
            foreach (string rawLine in iniText.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (line.StartsWith(";") || line.StartsWith("#") || line.StartsWith("[")) continue;
                if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                string value = line.Substring(prefix.Length).Trim();
                if (String.Equals(value, expectedValue, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
        private static string ReadSharedText(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length > 1024 * 1024) return "";
                using (var reader = new StreamReader(stream, Encoding.UTF8, true)) return reader.ReadToEnd();
            }
        }
    }
}
