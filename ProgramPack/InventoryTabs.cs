// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace MCDesktop
{
    /// <summary>物品栏里的一个可拖拽物品条目（Block 或 Tool）。</summary>
    public sealed class InventoryItem
    {
        public string Type { get; set; } = "Block";
        public string Id { get; set; } = "";
        public Dictionary<string, string> State { get; set; }
    }

    /// <summary>物品栏标签页：Id/Name/Items，对应 InventoryTabs.json 的 Tabs 条目。</summary>
    public sealed class InventoryTab
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        /// <summary>原版样式标签按钮上显示的图标 id；未配置时使用该标签第一个物品。</summary>
        public string Icon { get; set; } = "";
        public string IconType { get; set; } = "Block";
        /// <summary>标签所在行：Top（面板上方，默认）或 Bottom（面板下方，原版物品分类行）。</summary>
        public string Row { get; set; } = "Top";
        public List<InventoryItem> Items { get; } = new List<InventoryItem>();
    }

    /// <summary>
    /// 读取 Package/ConfigPack/minecraft/InventoryTabs.json。
    /// 单个标签解析失败时跳过该标签并记录日志，不影响其它标签。
    /// </summary>
    public static class InventoryTabsLoader
    {
        public static List<InventoryTab> Load(string path)
        {
            var tabs = new List<InventoryTab>();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                Logger.Warn("Inventory", $"InventoryTabs.json not found: '{path}'.");
                return tabs;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !TryGetProperty(root, "Tabs", out JsonElement tabsElement) ||
                    tabsElement.ValueKind != JsonValueKind.Array)
                {
                    Logger.Warn("Inventory", $"InventoryTabs.json has no Tabs array: '{path}'.");
                    return tabs;
                }

                int order = 0;
                foreach (JsonElement tabElement in tabsElement.EnumerateArray())
                {
                    order++;
                    InventoryTab tab = ParseTab(tabElement, order, path);
                    if (tab != null)
                        tabs.Add(tab);
                }
                Logger.Info("Inventory", $"Loaded {tabs.Count} inventory tab(s) from '{path}'.");
            }
            catch (Exception ex)
            {
                Logger.Warn("Inventory", $"Failed to read InventoryTabs.json '{path}': {ex.Message}");
            }
            return tabs;
        }

        private static InventoryTab ParseTab(JsonElement element, int order, string path)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                Logger.Warn("Inventory", $"Skipping tab #{order} in '{path}': not an object.");
                return null;
            }

            string id = GetString(element, "Id")?.Trim();
            string name = GetString(element, "Name")?.Trim();
            if (string.IsNullOrEmpty(id) && string.IsNullOrEmpty(name))
            {
                Logger.Warn("Inventory", $"Skipping tab #{order} in '{path}': missing Id and Name.");
                return null;
            }
            if (string.IsNullOrEmpty(id)) id = "tab" + order;
            if (string.IsNullOrEmpty(name)) name = id;

            string defaultType = NormalizeType(GetString(element, "Type"));
            if (!TryGetProperty(element, "Blocks", out JsonElement blocksElement) ||
                blocksElement.ValueKind != JsonValueKind.Array)
            {
                Logger.Warn("Inventory", $"Skipping tab '{id}' in '{path}': missing Blocks array.");
                return null;
            }

            string icon = GetString(element, "Icon")?.Trim();
            string iconType = GetString(element, "IconType");
            string row = GetString(element, "Row")?.Trim();
            var tab = new InventoryTab
            {
                Id = id,
                Name = name,
                Icon = icon ?? string.Empty,
                IconType = string.IsNullOrWhiteSpace(iconType) ? defaultType : NormalizeType(iconType),
                Row = string.Equals(row, "Bottom", StringComparison.OrdinalIgnoreCase) ? "Bottom" : "Top",
            };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement itemElement in blocksElement.EnumerateArray())
            {
                string itemId = null;
                string itemType = defaultType;
                Dictionary<string, string> itemState = null;
                if (itemElement.ValueKind == JsonValueKind.String)
                {
                    itemId = itemElement.GetString();
                }
                else if (itemElement.ValueKind == JsonValueKind.Object)
                {
                    itemId = GetString(itemElement, "Id");
                    string type = GetString(itemElement, "Type");
                    if (!string.IsNullOrWhiteSpace(type))
                        itemType = NormalizeType(type);
                    if (TryGetProperty(itemElement, "State", out JsonElement stateElement) &&
                        stateElement.ValueKind == JsonValueKind.Object)
                    {
                        itemState = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (JsonProperty property in stateElement.EnumerateObject())
                        {
                            itemState[property.Name] = property.Value.ValueKind == JsonValueKind.String
                                ? property.Value.GetString()
                                : property.Value.ToString();
                        }
                        if (itemState.Count == 0)
                            itemState = null;
                    }
                }

                if (string.IsNullOrWhiteSpace(itemId))
                    continue;
                itemId = itemId.Trim();
                if (!seen.Add(itemId))
                    continue;
                tab.Items.Add(new InventoryItem
                {
                    Type = itemType,
                    Id = itemId,
                    State = itemState,
                });
            }
            if (string.IsNullOrEmpty(tab.Icon) && tab.Items.Count > 0)
            {
                tab.Icon = tab.Items[0].Id;
                tab.IconType = tab.Items[0].Type;
            }
            return tab;
        }

        private static string NormalizeType(string type)
        {
            if (string.Equals(type?.Trim(), "Tool", StringComparison.OrdinalIgnoreCase))
                return "Tool";
            return "Block";
        }

        private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
            value = default;
            return false;
        }

        private static string GetString(JsonElement element, string name)
        {
            if (!TryGetProperty(element, name, out JsonElement value))
                return null;
            return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
    }
}
