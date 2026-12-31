// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace MCDesktop
{
    public readonly struct StructureMatch : IEquatable<StructureMatch>
    {
        public readonly string RuleId;
        public readonly StructureResult Result;

        public StructureMatch(string ruleId, StructureResult result)
        {
            RuleId = ruleId;
            Result = result;
        }

        public bool Equals(StructureMatch other) =>
            string.Equals(RuleId, other.RuleId, StringComparison.Ordinal)
            && string.Equals(Result?.Type, other.Result?.Type, StringComparison.Ordinal)
            && (Result?.Value ?? 0f) == (other.Result?.Value ?? 0f);

        public override bool Equals(object obj) => obj is StructureMatch other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(RuleId, Result?.Type, Result?.Value);
    }

    /// <summary>
    /// 结构匹配引擎：纯逻辑，不引用 IRenderContext / TextureCache / GL / GDI。
    /// Match 是纯函数，每次重算；倒排索引只用于失效通知。
    /// </summary>
    public sealed class StructureDetector
    {
        private readonly struct AnchorRef : IEquatable<AnchorRef>
        {
            public readonly string RuleId;
            public readonly int X;
            public readonly int Y;
            public readonly int Z;

            public AnchorRef(string ruleId, int x, int y, int z)
            {
                RuleId = ruleId;
                X = x;
                Y = y;
                Z = z;
            }

            public bool Equals(AnchorRef other) =>
                string.Equals(RuleId, other.RuleId, StringComparison.Ordinal)
                && X == other.X && Y == other.Y && Z == other.Z;

            public override bool Equals(object obj) => obj is AnchorRef other && Equals(other);

            public override int GetHashCode() => HashCode.Combine(RuleId, X, Y, Z);
        }

        private static readonly HashSet<string> Placeholders = new(StringComparer.Ordinal)
        {
            "EMPTY",
            "(door)",
            "(bed)",
        };

        private readonly World _world;
        private readonly Dictionary<string, List<StructureRule>> _rulesByAnchor =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, HashSet<AnchorRef>> _layerToAnchors = new();
        private readonly Dictionary<(int X, int Y, int Z), StructureMatch?> _lastResults = new();
        private readonly HashSet<string> _warnedTags = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _warnedMultiHit = new(StringComparer.OrdinalIgnoreCase);

        public StructureDetector(World world, List<StructureRule> rules)
        {
            _world = world;
            if (rules == null) return;

            foreach (StructureRule rule in rules)
            {
                if (!_rulesByAnchor.TryGetValue(rule.Anchor, out List<StructureRule> list))
                    _rulesByAnchor[rule.Anchor] = list = new List<StructureRule>();
                list.Add(rule);
            }
        }

        /// <summary>结果变化通知：(ruleId, x, y, z)。</summary>
        public event Action<string, int, int, int> StructureChanged;

        public int RuleCount
        {
            get
            {
                int count = 0;
                foreach (var list in _rulesByAnchor.Values) count += list.Count;
                return count;
            }
        }

        public int AnchorCount => _lastResults.Count;
        public double LastScanMs { get; private set; }

        // ---------------- 匹配 ----------------

        public StructureMatch? Match(string anchorId, int x, int y, int z)
        {
            if (string.IsNullOrEmpty(anchorId) || _world?.Layers == null) return null;
            if (!_rulesByAnchor.TryGetValue(anchorId, out List<StructureRule> rules)) return null;

            StructureMatch? hit = null;
            foreach (StructureRule rule in rules)
            {
                if (!MatchesRule(rule, x, y, z)) continue;

                if (hit == null)
                {
                    hit = new StructureMatch(rule.Id, rule.Result);
                }
                else if (_warnedMultiHit.Add(anchorId))
                {
                    Logger.Warn("Structures", $"{anchorId}@({x},{y},{z}) 多条规则同时命中，" +
                                              $"取第一条 {hit.Value.RuleId}（忽略 {rule.Id}）");
                }
            }
            return hit;
        }

        public StructureMatch? MatchAt(int x, int y, int z)
        {
            string id = GetAnchorIdAt(x, y, z);
            return id == null ? null : Match(id, x, y, z);
        }

        private bool MatchesRule(StructureRule rule, int x, int y, int z)
        {
            foreach (StructureOffset offset in rule.Offsets)
            {
                int nx = x + offset.Dx;
                int ny = y + offset.Dy;
                int nz = z + offset.Dz;

                if (nz < 0 || nz >= _world.Layers.Length) return false;
                if (!TryGetBlockId(nx, ny, nz, out string id)) return false;
                if (!Evaluate(offset.Expect, id)) return false;
            }
            return true;
        }

        private bool Evaluate(StructurePredicate predicate, string actualId)
        {
            if (predicate == null) return false;

            switch (predicate.Type)
            {
                case StructurePredicateType.BlockId:
                    return MatchesBlockId(actualId, predicate.Value);

                case StructurePredicateType.BlockIdPrefix:
                    return !string.IsNullOrEmpty(actualId)
                        && !Placeholders.Contains(actualId)
                        && actualId.StartsWith(predicate.Value ?? string.Empty, StringComparison.OrdinalIgnoreCase);

                case StructurePredicateType.BlockTag:
                    if (_warnedTags.Add(predicate.Value ?? string.Empty))
                    {
                        Logger.Warn("Structures", $"BlockTag 谓词尚未实现（tag='{predicate.Value}'），一律按不匹配处理");
                    }
                    return false;

                default:
                    return false;
            }
        }

        private static bool MatchesBlockId(string actualId, string expected)
        {
            if (string.IsNullOrEmpty(actualId) || Placeholders.Contains(actualId)) return false;
            if (expected == null) return false;

            if (string.Equals(actualId, expected, StringComparison.OrdinalIgnoreCase)) return true;

            // 世界里的 id 可能是无命名空间的裸名，与硬编码逻辑保持一致
            int separator = expected.IndexOf(':');
            string bare = separator >= 0 ? expected.Substring(separator + 1) : expected;
            return string.Equals(actualId, bare, StringComparison.OrdinalIgnoreCase);
        }

        private string GetAnchorIdAt(int x, int y, int z)
        {
            if (!TryGetBlockId(x, y, z, out string id)) return null;
            return Placeholders.Contains(id) ? null : id;
        }

        public bool TryGetBlockId(int x, int y, int z, out string id)
        {
            id = null;
            if (_world?.Layers == null || z < 0 || z >= _world.Layers.Length) return false;

            LayerData layer = _world.Layers[z];
            if (layer?.Blocks == null || x < 0 || x >= layer.Blocks.Length) return false;

            BlockEntry[] column = layer.Blocks[x];
            if (column == null || y < 0 || y >= column.Length) return false;

            id = column[y]?.Id;
            return !string.IsNullOrEmpty(id);
        }

        // ---------------- 倒排索引 ----------------

        /// <summary>全量扫描锚点并建立倒排索引（启动 / 世界重载）。</summary>
        public void Rebuild()
        {
            var watch = Stopwatch.StartNew();
            _layerToAnchors.Clear();
            _lastResults.Clear();

            if (_world?.Layers != null)
            {
                for (int z = 0; z < _world.Layers.Length; z++)
                    ScanLayerAnchors(z, registerResults: true);
            }

            watch.Stop();
            LastScanMs = watch.Elapsed.TotalMilliseconds;
            Logger.Info("Structures", $"全量锚点扫描完成：规则 {RuleCount} 条、锚点位置 {AnchorCount} 个、" +
                                      $"耗时 {LastScanMs:F2} ms");
        }

        /// <summary>层变化：重算受该层影响的锚点，结果变化则触发 StructureChanged。</summary>
        public void OnLayerChanged(int layer, List<BlockChange> changes)
        {
            if (_world?.Layers == null || layer < 0 || layer >= _world.Layers.Length) return;

            var affected = new HashSet<AnchorRef>();
            if (_layerToAnchors.TryGetValue(layer, out HashSet<AnchorRef> before))
                affected.UnionWith(before);

            RemoveAnchorsLocatedAt(layer);
            ScanLayerAnchors(layer, registerResults: false);

            if (_layerToAnchors.TryGetValue(layer, out HashSet<AnchorRef> after))
                affected.UnionWith(after);

            var fired = new List<(string RuleId, int X, int Y, int Z)>();
            bool trace = Environment.GetEnvironmentVariable("MCDESKTOP_STRUCT_TRACE") == "1";
            foreach (AnchorRef anchor in affected)
            {
                var key = (anchor.X, anchor.Y, anchor.Z);
                _lastResults.TryGetValue(key, out StructureMatch? previous);
                StructureMatch? current = MatchAt(anchor.X, anchor.Y, anchor.Z);
                if (trace)
                {
                    Logger.Info("Structures", $"trace {anchor.RuleId}@({anchor.X},{anchor.Y},{anchor.Z}) " +
                                              $"prev={previous?.RuleId ?? "<null>"} cur={current?.RuleId ?? "<null>"}");
                }
                if (Nullable.Equals(previous, current)) continue;

                _lastResults[key] = current;
                string ruleId = current?.RuleId ?? previous?.RuleId ?? anchor.RuleId;
                fired.Add((ruleId, anchor.X, anchor.Y, anchor.Z));
            }

            foreach ((string ruleId, int x, int y, int z) in fired)
            {
                Logger.Info("Structures", $"结构状态变化 {ruleId}@({x},{y},{z})");
                StructureChanged?.Invoke(ruleId, x, y, z);
            }
        }

        /// <summary>清空索引与结果缓存（世界重载）。</summary>
        public void Reset()
        {
            _layerToAnchors.Clear();
            _lastResults.Clear();
            _warnedTags.Clear();
            _warnedMultiHit.Clear();
        }

        private void ScanLayerAnchors(int z, bool registerResults)
        {
            LayerData layer = _world.Layers[z];
            if (layer?.Blocks == null) return;

            for (int x = 0; x < layer.Blocks.Length; x++)
            {
                BlockEntry[] column = layer.Blocks[x];
                if (column == null) continue;

                for (int y = 0; y < column.Length; y++)
                {
                    string id = column[y]?.Id;
                    if (string.IsNullOrEmpty(id) || Placeholders.Contains(id)) continue;
                    if (!_rulesByAnchor.TryGetValue(id, out List<StructureRule> rules)) continue;

                    foreach (StructureRule rule in rules)
                        RegisterAnchor(rule, x, y, z, registerResults);
                }
            }
        }

        private void RegisterAnchor(StructureRule rule, int x, int y, int z, bool registerResults)
        {
            for (int dz = rule.ZRangeMin; dz <= rule.ZRangeMax; dz++)
            {
                int layer = z + dz;
                if (layer < 0 || layer >= _world.Layers.Length) continue;

                if (!_layerToAnchors.TryGetValue(layer, out HashSet<AnchorRef> set))
                    _layerToAnchors[layer] = set = new HashSet<AnchorRef>();
                set.Add(new AnchorRef(rule.Id, x, y, z));
            }

            // 只有全量扫描才建立基线；层变化时不能覆盖基线，否则比较不出差异
            if (!registerResults) return;

            var key = (x, y, z);
            if (_lastResults.ContainsKey(key)) return;
            _lastResults[key] = MatchAt(x, y, z);
        }

        private void RemoveAnchorsLocatedAt(int layer)
        {
            foreach (HashSet<AnchorRef> set in _layerToAnchors.Values)
                set.RemoveWhere(anchor => anchor.Z == layer);
        }
    }
}
