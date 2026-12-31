// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;

namespace MCDesktop
{
    public sealed class TooltipContent
    {
        public string Title { get; set; } = string.Empty;
        public List<string> Lines { get; set; } = new List<string>();
        /// <summary>名称下方的创造模式分类标签（原版蓝色斜体）。</summary>
        public List<string> Tags { get; set; } = new List<string>();
    }

    /// <summary>
    /// 物品 tooltip 内容解析：名称走 lang（block.*/item.* 双前缀回退），
    /// 额外属性走 {id}.desc 约定（如唱片歌曲名），不硬编码具体物品。
    /// 分类标签来自物品栏各标签页的成员关系，显示名走原版 itemGroup.* lang 键。
    /// </summary>
    public sealed class ItemTooltipResolver
    {
        private static readonly Dictionary<string, string> TabLangKeys =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["building"] = "itemGroup.buildingBlocks",
                ["colored"] = "itemGroup.coloredBlocks",
                ["natural"] = "itemGroup.natural",
                ["functional"] = "itemGroup.functional",
                ["redstone"] = "itemGroup.redstone",
                ["tools"] = "itemGroup.tools",
                ["combat"] = "itemGroup.combat",
                ["food"] = "itemGroup.foodAndDrink",
                ["ingredients"] = "itemGroup.ingredients",
                ["spawnEggs"] = "itemGroup.spawnEggs",
                ["operator"] = "itemGroup.op",
            };

        private readonly LangManager _lang;
        private readonly HashSet<string> _errorLogged =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<InventoryTab>> _tabsByItem =
            new Dictionary<string, List<InventoryTab>>(StringComparer.OrdinalIgnoreCase);

        public ItemTooltipResolver(LangManager lang)
        {
            _lang = lang ?? throw new ArgumentNullException(nameof(lang));
        }

        public void SetCreativeTabs(IEnumerable<InventoryTab> tabs)
        {
            _tabsByItem.Clear();
            if (tabs == null)
                return;
            foreach (InventoryTab tab in tabs)
            {
                if (tab == null || tab.Items == null)
                    continue;
                foreach (InventoryItem item in tab.Items)
                {
                    if (item == null || string.IsNullOrWhiteSpace(item.Id))
                        continue;
                    string key = NormalizeId(item.Id);
                    if (!_tabsByItem.TryGetValue(key, out List<InventoryTab> list))
                    {
                        list = new List<InventoryTab>();
                        _tabsByItem[key] = list;
                    }
                    if (!list.Contains(tab))
                        list.Add(tab);
                }
            }
        }

        private static string NormalizeId(string id)
        {
            string trimmed = id == null ? string.Empty : id.Trim();
            if (trimmed.Length == 0 || trimmed.IndexOf(':') >= 0)
                return trimmed;
            return "minecraft:" + trimmed;
        }

        public TooltipContent Resolve(string type, string id, Dictionary<string, string> state)
        {
            if (string.IsNullOrWhiteSpace(id) ||
                string.Equals(type?.Trim(), "Empty", StringComparison.OrdinalIgnoreCase))
                return null;

            try
            {
                return ResolveCore(type, id.Trim(), state);
            }
            catch (Exception ex)
            {
                if (_errorLogged.Add(id))
                    Logger.Info("Tooltip", $"解析 tooltip 失败 '{id}': {ex.Message}");
                return new TooltipContent { Title = id.Trim() };
            }
        }

        private TooltipContent ResolveCore(string type, string id, Dictionary<string, string> state)
        {
            if (ColorBlockParser.IsColorBlock(id))
            {
                string hex = id.Substring(ColorBlockParser.Prefix.Length).Trim();
                return new TooltipContent
                {
                    Title = string.IsNullOrEmpty(hex)
                        ? "纯色方块"
                        : "纯色方块 #" + hex.ToUpperInvariant(),
                };
            }

            if (!TryBuildTitleKeys(type, id, out string ns, out string name,
                    out string firstPrefix, out string secondPrefix,
                    out string firstKey, out string secondKey))
                return new TooltipContent { Title = id };

            string title;
            string titlePrefix;
            if (_lang.TryGet(firstKey, out string translated))
            {
                title = translated;
                titlePrefix = firstPrefix;
            }
            else if (_lang.TryGet(secondKey, out translated))
            {
                title = translated;
                titlePrefix = secondPrefix;
            }
            else
            {
                title = _lang.Get(firstKey);
                titlePrefix = firstPrefix;
            }

            var content = new TooltipContent { Title = title };
            AddDescLine(content.Lines, titlePrefix, ns, name);
            if (!string.Equals(titlePrefix, firstPrefix, StringComparison.OrdinalIgnoreCase))
                AddDescLine(content.Lines, firstPrefix, ns, name);
            else if (!string.Equals(titlePrefix, secondPrefix, StringComparison.OrdinalIgnoreCase))
                AddDescLine(content.Lines, secondPrefix, ns, name);
            AddCreativeTabTags(content.Tags, id);
            return content;
        }

        private static bool TryBuildTitleKeys(string type, string id,
            out string ns, out string name,
            out string firstPrefix, out string secondPrefix,
            out string firstKey, out string secondKey)
        {
            ns = "minecraft";
            name = id;
            int colon = id.IndexOf(':');
            if (colon >= 0)
            {
                if (colon > 0)
                    ns = id.Substring(0, colon);
                name = id.Substring(colon + 1);
            }
            firstPrefix = string.Empty;
            secondPrefix = string.Empty;
            firstKey = string.Empty;
            secondKey = string.Empty;
            if (string.IsNullOrEmpty(name))
                return false;

            bool isTool = string.Equals(type?.Trim(), "Tool", StringComparison.OrdinalIgnoreCase);
            firstPrefix = isTool ? "item" : "block";
            secondPrefix = isTool ? "block" : "item";
            firstKey = firstPrefix + "." + ns + "." + name;
            secondKey = secondPrefix + "." + ns + "." + name;
            return true;
        }

        /// <summary>
        /// 搜索用：按与 tooltip 完全一致的 key 拼法取当前语言显示名与 en_us 显示名。
        /// 缺失时按 LangManager 约定回退到 key 文本。
        /// </summary>
        public bool TryGetDisplayNames(string type, string id,
            out string currentName, out string englishName)
        {
            currentName = null;
            englishName = null;
            if (string.IsNullOrWhiteSpace(id) ||
                string.Equals(type?.Trim(), "Empty", StringComparison.OrdinalIgnoreCase))
                return false;

            string trimmed = id.Trim();
            try
            {
                if (ColorBlockParser.IsColorBlock(trimmed))
                {
                    currentName = trimmed;
                    englishName = trimmed;
                    return true;
                }
                if (!TryBuildTitleKeys(type, trimmed, out _, out _,
                        out _, out _, out string firstKey, out string secondKey))
                {
                    currentName = trimmed;
                    englishName = trimmed;
                    return true;
                }

                string titleKey;
                if (_lang.TryGet(firstKey, out string translated))
                {
                    currentName = translated;
                    titleKey = firstKey;
                }
                else if (_lang.TryGet(secondKey, out translated))
                {
                    currentName = translated;
                    titleKey = secondKey;
                }
                else
                {
                    titleKey = firstKey;
                    currentName = _lang.Get(firstKey);
                }

                if (_lang.TryGetInLanguage(LangManager.FallbackLanguage, titleKey,
                        out string english) && !string.IsNullOrEmpty(english))
                {
                    englishName = english;
                }
                else
                {
                    string altKey = string.Equals(titleKey, firstKey, StringComparison.Ordinal)
                        ? secondKey
                        : firstKey;
                    if (_lang.TryGetInLanguage(LangManager.FallbackLanguage, altKey,
                            out english) && !string.IsNullOrEmpty(english))
                        englishName = english;
                    else
                        englishName = titleKey;
                }
                return true;
            }
            catch (Exception)
            {
                currentName = trimmed;
                englishName = trimmed;
                return true;
            }
        }

        private void AddCreativeTabTags(List<string> tags, string id)
        {
            if (tags == null || _tabsByItem.Count == 0)
                return;
            if (!_tabsByItem.TryGetValue(NormalizeId(id), out List<InventoryTab> tabs))
                return;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (InventoryTab tab in tabs)
            {
                string label = ResolveTabLabel(tab);
                if (string.IsNullOrWhiteSpace(label) || !seen.Add(label))
                    continue;
                tags.Add(label);
            }
        }

        private string ResolveTabLabel(InventoryTab tab)
        {
            if (tab == null)
                return null;
            if (!string.IsNullOrWhiteSpace(tab.Id) &&
                TabLangKeys.TryGetValue(tab.Id, out string langKey) &&
                _lang.TryGet(langKey, out string translated) &&
                !string.IsNullOrWhiteSpace(translated))
            {
                return translated;
            }
            return tab.Name;
        }

        private void AddDescLine(List<string> lines, string prefix, string ns, string name)
        {
            if (lines.Count > 0)
                return;
            string descKey = prefix + "." + ns + "." + name + ".desc";
            if (!_lang.TryGet(descKey, out string desc))
                return;
            if (string.IsNullOrWhiteSpace(desc) ||
                string.Equals(desc, descKey, StringComparison.Ordinal))
                return;
            lines.Add(desc);
        }
    }
}
