// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.IO;

namespace MCDesktop
{
    /// <summary>
    /// 启动时加载 Structures.json、建立倒排索引、订阅层变化。
    /// 纯逻辑：不引用渲染相关类型。
    /// </summary>
    public static class StructureBootstrap
    {
        private static World _world;
        private static WorldManager _manager;
        private static Action<int, List<BlockChange>> _layerChangedHandler;
        private static Action _worldReloadedHandler;

        /// <summary>供渲染/粒子层查询的当前检测器；未初始化时为 null。</summary>
        public static StructureDetector Detector { get; private set; }

        public static void Configure(World world, WorldManager manager, string configPackDir)
        {
            if (world == null) return;
            if (ReferenceEquals(_world, world) && Detector != null) return;

            Unsubscribe();

            _world = world;
            _manager = manager;

            List<StructureRule> rules = StructureRules.Load(configPackDir);
            Detector = new StructureDetector(world, rules);
            Detector.StructureChanged += OnStructureChanged;
            Detector.Rebuild();

            Logger.Info("Structures", $"结构检测已就绪：规则 {Detector.RuleCount} 条，" +
                                      $"锚点 {Detector.AnchorCount} 个，扫描 {Detector.LastScanMs:F2} ms");

            if (manager != null)
            {
                _layerChangedHandler = (layer, changes) => Detector?.OnLayerChanged(layer, changes);
                _worldReloadedHandler = () =>
                {
                    Detector?.Reset();
                    Detector?.Rebuild();
                };
                manager.LayerChanged += _layerChangedHandler;
                manager.WorldReloaded += _worldReloadedHandler;
            }
        }

        public static void Reset()
        {
            Unsubscribe();
            if (Detector != null) Detector.StructureChanged -= OnStructureChanged;
            Detector = null;
            _world = null;
            _manager = null;
        }

        private static void Unsubscribe()
        {
            if (_manager == null) return;
            if (_layerChangedHandler != null) _manager.LayerChanged -= _layerChangedHandler;
            if (_worldReloadedHandler != null) _manager.WorldReloaded -= _worldReloadedHandler;
            _layerChangedHandler = null;
            _worldReloadedHandler = null;
        }

        private static void OnStructureChanged(string ruleId, int x, int y, int z)
        {
            Logger.Info("Structures", $"-> {ruleId}@({x},{y},{z})");
        }

        // ---------------- 单测 ----------------

        private const string TestRulesJson = @"{
  ""Structures"": {
    ""campfire_hay"": {
      ""Anchor"": ""minecraft:campfire"",
      ""Offsets"": [ { ""dx"": 0, ""dy"": -1, ""dz"": 0,
                      ""Expect"": { ""Type"": ""BlockId"", ""Value"": ""minecraft:hay_block"" } } ],
      ""Dependencies"": { ""ZRange"": [0, 0], ""XYRange"": [0, 0] },
      ""Result"": { ""Type"": ""ParticleHeight"", ""Value"": 1 }
    },
    ""cross_layer"": {
      ""Anchor"": ""minecraft:campfire"",
      ""Offsets"": [ { ""dx"": 0, ""dy"": 0, ""dz"": -1,
                      ""Expect"": { ""Type"": ""BlockId"", ""Value"": ""minecraft:hay_block"" } } ],
      ""Dependencies"": { ""ZRange"": [-1, 0], ""XYRange"": [0, 0] },
      ""Result"": { ""Type"": ""ParticleHeight"", ""Value"": 2 }
    },
    ""bad_anchor_missing"": {
      ""Offsets"": [],
      ""Dependencies"": { ""ZRange"": [0, 0], ""XYRange"": [0, 0] },
      ""Result"": { ""Type"": ""ParticleHeight"", ""Value"": 9 }
    },
    ""bad_predicate"": {
      ""Anchor"": ""minecraft:stone"",
      ""Offsets"": [ { ""dx"": 0, ""dy"": -1, ""dz"": 0,
                      ""Expect"": { ""Type"": ""RegionAll"", ""Value"": ""x"" } } ],
      ""Dependencies"": { ""ZRange"": [0, 0], ""XYRange"": [0, 0] },
      ""Result"": { ""Type"": ""ParticleHeight"", ""Value"": 9 }
    },
    ""bad_dependencies"": {
      ""Anchor"": ""minecraft:stone"",
      ""Offsets"": [],
      ""Dependencies"": { ""ZRange"": [0] },
      ""Result"": { ""Type"": ""ParticleHeight"", ""Value"": 9 }
    }
  }
}";

        /// <summary>返回 null 表示全部通过。由 Program 在 MCDESKTOP_STRUCT_SELFTEST=1 时调用。</summary>
        public static string SelfTest()
        {
            List<StructureRule> parsed = StructureRules.Parse(TestRulesJson, "selftest");
            if (parsed.Count != 2)
                return $"配置容错：期望加载 2 条有效规则，实际 {parsed.Count}";

            // 1) 单层场景：中央篝火
            World world = BuildWorld(3, 3, 1);
            SetBlock(world, 1, 1, 0, "minecraft:campfire");
            var detector = new StructureDetector(world, parsed);
            detector.Rebuild();

            SetBlock(world, 1, 0, 0, "minecraft:hay_block");
            StructureMatch? hit = detector.MatchAt(1, 1, 0);
            if (hit == null || hit.Value.RuleId != "campfire_hay")
                return "干草块在下方时应命中 campfire_hay";
            if (hit.Value.Result?.Type != "ParticleHeight" || Math.Abs(hit.Value.Result.Value - 1f) > 0.001f)
                return "命中结果应为 ParticleHeight=1";

            SetBlock(world, 1, 0, 0, "minecraft:air");
            if (detector.MatchAt(1, 1, 0) != null) return "下方空气时不应命中";

            SetBlock(world, 1, 0, 0, "minecraft:stone");
            if (detector.MatchAt(1, 1, 0) != null) return "下方石头时不应命中";

            // 2) 越界：篝火在 y=0（下方越界）
            World bottomWorld = BuildWorld(3, 3, 1);
            SetBlock(bottomWorld, 1, 0, 0, "minecraft:campfire");
            var bottomDetector = new StructureDetector(bottomWorld, parsed);
            bottomDetector.Rebuild();
            if (bottomDetector.MatchAt(1, 0, 0) != null) return "下方越界时应返回未匹配";

            // 3) 跨层：篝火 z=2，干草块 z=1（规则 dz=-1，ZRange [-1,0]）
            World multi = BuildWorld(3, 3, 3);
            SetBlock(multi, 1, 1, 2, "minecraft:campfire");
            SetBlock(multi, 1, 1, 1, "minecraft:hay_block");
            var multiDetector = new StructureDetector(multi, parsed);
            multiDetector.Rebuild();
            StructureMatch? cross = multiDetector.MatchAt(1, 1, 2);
            if (cross == null || cross.Value.RuleId != "cross_layer")
                return "跨层 dz=-1 规则应命中 cross_layer";

            // 4) 失效通知：放置 -> 命中，移除 -> 失配，无关方块变化 -> 不触发
            int fired = 0;
            var firedRules = new List<string>();
            multiDetector.StructureChanged += (ruleId, x, y, z) => { fired++; firedRules.Add(ruleId); };

            SetBlock(multi, 1, 1, 1, "minecraft:air");
            multiDetector.OnLayerChanged(1, new List<BlockChange>());
            if (fired != 1 || firedRules[0] != "cross_layer")
                return $"移除依赖方块应触发 1 次，实际 {fired} 次";

            SetBlock(multi, 1, 1, 1, "minecraft:hay_block");
            multiDetector.OnLayerChanged(1, new List<BlockChange>());
            if (fired != 2)
                return $"重新放置依赖方块应再触发 1 次，实际累计 {fired} 次";

            SetBlock(multi, 0, 0, 1, "minecraft:dirt");
            multiDetector.OnLayerChanged(1, new List<BlockChange>());
            if (fired != 2)
                return $"无关方块变化不应触发，实际累计 {fired} 次";

            // 5) 谓词边界：EMPTH / (door) / (bed) 一律不匹配
            var predicateProbe = new StructureDetector(world, parsed);
            foreach (string placeholder in new[] { "EMPTY", "(door)", "(bed)" })
            {
                SetBlock(world, 1, 0, 0, placeholder);
                if (predicateProbe.Match("minecraft:campfire", 1, 1, 0) != null)
                    return $"谓词不应匹配占位符 {placeholder}";
            }
            if (predicateProbe.MatchAt(1, 1, 0) != null) return "锚点为占位符时应直接返回未匹配";

            Logger.Info("Structures", "SelfTest passed: 配置容错 2/5、命中/未匹配、越界、跨层、失效 3 场景、占位符 3 例");
            return null;
        }

        private static World BuildWorld(int sizeX, int sizeY, int layers)
        {
            var world = new World
            {
                Name = "selftest",
                SizeX = sizeX,
                SizeY = sizeY,
                LayerCount = layers,
                Layers = new LayerData[layers],
            };

            for (int z = 0; z < layers; z++)
            {
                var columns = new BlockEntry[sizeX][];
                for (int x = 0; x < sizeX; x++)
                {
                    columns[x] = new BlockEntry[sizeY];
                    for (int y = 0; y < sizeY; y++)
                        columns[x][y] = new BlockEntry { Id = "minecraft:air" };
                }
                world.Layers[z] = new LayerData { LayerName = "z" + z, Blocks = columns };
            }
            return world;
        }

        private static void SetBlock(World world, int x, int y, int z, string id)
        {
            world.Layers[z].Blocks[x][y] = new BlockEntry { Id = id };
        }
    }
}
