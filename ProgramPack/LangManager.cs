// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace MCDesktop
{
    /// <summary>
    /// 多语言文本管理（纯逻辑）：加载 UI/Lang/*.json，按当前语言查键，
    /// 缺失时回退 en_us，再缺失返回 key 本身并按 key 去重记一次 Info。
    /// 第一版当前语言固定 zh_cn；SetLanguage 接口预留但不接 UI。
    /// </summary>
    public sealed class LangManager
    {
        public const string DefaultLanguage = "zh_cn";
        public const string FallbackLanguage = "en_us";

        private readonly object _sync = new object();
        private readonly Dictionary<string, Dictionary<string, string>> _languages =
            new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _missingLogged =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _warnedFiles =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private string _langDir = string.Empty;

        public string CurrentLanguage { get; private set; }
        public bool LogMissingKeys { get; set; } = true;

        public LangManager() : this(DefaultLanguage)
        {
        }

        public LangManager(string language)
        {
            CurrentLanguage = NormalizeLanguage(language) ?? DefaultLanguage;
        }

        /// <summary>加载指定目录下所有 *.json 语言文件，替换之前加载的内容。</summary>
        public void Load(string langDir)
        {
            Load(langDir, null);
        }

        /// <summary>
        /// 加载主材质包语言目录，并与 fallback 目录合并：
        /// fallback 作为基础，主目录同名语言的同名键覆盖 fallback。
        /// </summary>
        public void Load(string langDir, string fallbackLangDir)
        {
            string primary = NormalizeDirectory(langDir);
            string fallback = NormalizeDirectory(fallbackLangDir);
            var loaded = new Dictionary<string, Dictionary<string, string>>(
                StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrEmpty(fallback) &&
                !string.Equals(fallback, primary, StringComparison.OrdinalIgnoreCase))
                LoadInto(fallback, loaded);
            if (!string.IsNullOrEmpty(primary))
                LoadInto(primary, loaded);

            lock (_sync)
            {
                _languages.Clear();
                foreach (KeyValuePair<string, Dictionary<string, string>> pair in loaded)
                    _languages[pair.Key] = pair.Value;
                _langDir = primary;
            }

            if (!string.IsNullOrEmpty(primary) || !string.IsNullOrEmpty(fallback))
            {
                Logger.Info("Lang",
                    $"Loaded {loaded.Count} language file(s): primary='{(string.IsNullOrEmpty(primary) ? "<none>" : primary)}', " +
                    $"fallback='{(string.IsNullOrEmpty(fallback) ? "<none>" : fallback)}'.");
            }
        }

        public void SetLanguage(string langCode)
        {
            string normalized = NormalizeLanguage(langCode);
            if (string.IsNullOrEmpty(normalized))
                return;
            if (string.Equals(CurrentLanguage, normalized, StringComparison.OrdinalIgnoreCase))
                return;
            CurrentLanguage = normalized;
            Logger.Info("Lang", $"Current language set to '{CurrentLanguage}'.");
        }

        /// <summary>尝试取译文；缺失返回 false，不记录缺失日志。</summary>
        public bool TryGet(string key, out string value)
        {
            value = null;
            if (string.IsNullOrEmpty(key))
                return false;

            lock (_sync)
            {
                if (TryGetInLanguage(CurrentLanguage, key, out value))
                    return true;
                if (!string.Equals(CurrentLanguage, FallbackLanguage, StringComparison.OrdinalIgnoreCase) &&
                    TryGetInLanguage(FallbackLanguage, key, out value))
                    return true;
            }
            value = null;
            return false;
        }

        /// <summary>当前语言 → en_us → key 本身；缺失时按 key 去重记一次 Info。</summary>
        public string Get(string key)
        {
            if (string.IsNullOrEmpty(key))
                return key ?? string.Empty;
            if (TryGet(key, out string value))
                return value;

            if (LogMissingKeys)
                LogMissingOnce(key);
            return key;
        }

        public bool TryGetInLanguage(string language, string key, out string value)
        {
            value = null;
            if (string.IsNullOrEmpty(language) ||
                !_languages.TryGetValue(language, out Dictionary<string, string> map) ||
                map == null)
                return false;
            if (!map.TryGetValue(key, out value) || value == null)
            {
                value = null;
                return false;
            }
            return true;
        }

        private void LogMissingOnce(string key)
        {
            lock (_sync)
            {
                if (!_missingLogged.Add(key))
                    return;
            }
            Logger.Info("Lang",
                $"Missing lang key '{key}' (current={CurrentLanguage}, fallback={FallbackLanguage}), using key itself.");
        }

        private void LoadInto(string langDir, Dictionary<string, Dictionary<string, string>> target)
        {
            if (!Directory.Exists(langDir))
            {
                LogOnceForFile("dir:" + langDir,
                    "Lang directory not found: '" + langDir + "'.");
                return;
            }

            List<string> files;
            try
            {
                files = Directory.EnumerateFiles(langDir, "*.json", SearchOption.TopDirectoryOnly)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                       ex is ArgumentException)
            {
                Logger.Warn("Lang", $"Failed to enumerate lang directory '{langDir}': {ex.Message}");
                return;
            }

            foreach (string file in files)
            {
                string language = NormalizeLanguage(Path.GetFileNameWithoutExtension(file));
                if (string.IsNullOrEmpty(language))
                    continue;

                try
                {
                    byte[] bytes = File.ReadAllBytes(file);
                    Dictionary<string, string> parsed = ParseLanguage(bytes);
                    if (parsed == null)
                    {
                        WarnFileOnce(file, $"Skipping invalid lang JSON '{file}'.");
                        continue;
                    }
                    if (!target.TryGetValue(language, out Dictionary<string, string> map))
                    {
                        map = new Dictionary<string, string>(StringComparer.Ordinal);
                        target[language] = map;
                    }
                    foreach (KeyValuePair<string, string> pair in parsed)
                        map[pair.Key] = pair.Value;
                }
                catch (JsonException ex)
                {
                    WarnFileOnce(file, $"Skipping invalid lang JSON '{file}': {ex.Message}");
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                           ex is ArgumentException || ex is NotSupportedException)
                {
                    WarnFileOnce(file, $"Failed to read lang file '{file}': {ex.Message}");
                }
            }
        }

        private static Dictionary<string, string> ParseLanguage(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
                return null;
            using JsonDocument doc = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (JsonProperty property in doc.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String)
                    result[property.Name] = property.Value.GetString() ?? string.Empty;
            }
            return result;
        }

        private static string NormalizeLanguage(string language)
        {
            if (string.IsNullOrWhiteSpace(language))
                return null;
            return language.Trim().ToLowerInvariant().Replace('-', '_');
        }

        private static string NormalizeDirectory(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;
            try
            {
                return Path.GetFullPath(path.Trim());
            }
            catch (Exception)
            {
                return path.Trim();
            }
        }

        private void LogOnceForFile(string key, string message)
        {
            bool log;
            lock (_sync)
                log = _warnedFiles.Add(key);
            if (log)
                Logger.Info("Lang", message);
        }

        private void WarnFileOnce(string key, string message)
        {
            bool log;
            lock (_sync)
                log = _warnedFiles.Add(key);
            if (log)
                Logger.Warn("Lang", message);
        }
    }
}
