using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace MyLaunchpad.Core
{
    /// <summary>Loads and saves config.json. Writes go to a temp file first, then replace the original.</summary>
    public static class ConfigStore
    {
        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            PropertyNameCaseInsensitive = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        };

        public static string DataDir { get; private set; } = "";
        public static string IconDir => Path.Combine(DataDir, "icons");
        public static string ConfigPath => Path.Combine(DataDir, "config.json");
        public static bool IsPortable { get; private set; }

        public static void Init()
        {
            string exeDir = AppContext.BaseDirectory;
            // Portable mode: an empty file named "portable" next to the exe keeps all data beside it.
            if (File.Exists(Path.Combine(exeDir, "portable")))
            {
                IsPortable = true;
                DataDir = Path.Combine(exeDir, "data");
            }
            else
            {
                DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MyLaunchpad");
            }
            Directory.CreateDirectory(DataDir);
            Directory.CreateDirectory(IconDir);
        }

        public static Config Load()
        {
            foreach (var path in new[] { ConfigPath, ConfigPath + ".bak" })
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    var cfg = JsonSerializer.Deserialize<Config>(File.ReadAllText(path), JsonOptions);
                    if (cfg != null)
                    {
                        cfg.Settings ??= new Settings();
                        cfg.Pages ??= new List<Page>();
                        if (cfg.Pages.Count == 0) cfg.Pages.Add(new Page());
                        foreach (var p in cfg.Pages) p.Items ??= new List<LaunchItem>();
                        return cfg;
                    }
                }
                catch (Exception ex)
                {
                    Log.Write("Load config failed: " + path + " " + ex.Message);
                }
            }
            return new Config();
        }

        public static void Save(Config cfg)
        {
            string json = JsonSerializer.Serialize(cfg, JsonOptions);
            string tmp = ConfigPath + ".tmp";
            File.WriteAllText(tmp, json);
            if (File.Exists(ConfigPath))
                File.Replace(tmp, ConfigPath, ConfigPath + ".bak", ignoreMetadataErrors: true);
            else
                File.Move(tmp, ConfigPath);
        }

        // ---------- Backup: one JSON file holding the config plus every icon as base64 ----------

        private sealed class Backup
        {
            public int BackupVersion { get; set; } = 1;
            public Config Config { get; set; } = new();
            public Dictionary<string, string> Icons { get; set; } = new();
        }

        public static void ExportBackup(Config cfg, string file)
        {
            var b = new Backup { Config = cfg };
            foreach (var it in cfg.Everything())
            {
                if (string.IsNullOrEmpty(it.Icon) || b.Icons.ContainsKey(it.Icon)) continue;
                var p = Path.Combine(IconDir, it.Icon);
                if (File.Exists(p)) b.Icons[it.Icon] = Convert.ToBase64String(File.ReadAllBytes(p));
            }
            File.WriteAllText(file, JsonSerializer.Serialize(b, JsonOptions));
        }

        public static Config ImportBackup(string file)
        {
            var b = JsonSerializer.Deserialize<Backup>(File.ReadAllText(file), JsonOptions)
                    ?? throw new InvalidDataException("備份檔格式不正確");
            if (b.Config == null) throw new InvalidDataException("備份檔裡沒有設定");
            foreach (var kv in b.Icons)
            {
                var name = Path.GetFileName(kv.Key); // never write outside the icon folder
                File.WriteAllBytes(Path.Combine(IconDir, name), Convert.FromBase64String(kv.Value));
            }
            b.Config.Settings ??= new Settings();
            if (b.Config.Pages == null || b.Config.Pages.Count == 0) b.Config.Pages = new List<Page> { new Page() };
            foreach (var p in b.Config.Pages) p.Items ??= new List<LaunchItem>();
            return b.Config;
        }

        /// <summary>Deletes icon files no item refers to any more.</summary>
        public static void CleanupIcons(Config cfg)
        {
            try
            {
                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var it in cfg.Everything()) if (!string.IsNullOrEmpty(it.Icon)) used.Add(it.Icon);
                foreach (var f in Directory.GetFiles(IconDir, "*.png"))
                    if (!used.Contains(Path.GetFileName(f))) File.Delete(f);
            }
            catch (Exception ex) { Log.Write("Cleanup icons: " + ex.Message); }
        }
    }

    public static class Log
    {
        private static readonly object Gate = new();
        public static void Write(string msg)
        {
            try
            {
                lock (Gate)
                {
                    var path = Path.Combine(ConfigStore.DataDir.Length > 0 ? ConfigStore.DataDir : Path.GetTempPath(), "log.txt");
                    var fi = new FileInfo(path);
                    if (fi.Exists && fi.Length > 512 * 1024) fi.Delete();
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + msg + Environment.NewLine);
                }
            }
            catch { }
        }
    }
}
