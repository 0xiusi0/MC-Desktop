// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace MCDesktop
{
    /// <summary>
    /// 方块音效播放器。
    /// 事件 ID 来自 <see cref="BlockRegistry"/> 的 TagSoundEvents（tag → Break/Place/…）；
    /// 事件 → 声音名 → 磁盘文件由 TexturePack 里的 Sound/sounds.json 决定
    /// （原版事件名可以直接写进 TagSoundEvents，如 minecraft:block.stone.break）。
    /// 方块不属于任何 tag 时回退到默认组（默认 Stone）。
    /// 解码用 NVorbis，播放用 winmm waveOut，全部在后台线程完成，渲染线程只做几次字典查找。
    /// </summary>
    public class AudioManager : IDisposable
    {
        /// <summary>同时发声的最大路数；拖动放置时超出的请求直接丢弃，避免堆积到几百毫秒后才响。</summary>
        private const int MaxVoices = 8;

        /// <summary>解码缓存上限（原始解码结果是 float，单个音效约 100–400KB）。</summary>
        private const long MaxCachedBytes = 32L * 1024 * 1024;

        private readonly string _texturePackRoot;
        private readonly Dictionary<string, string> _namespaceTextures;
        private readonly Dictionary<string, string> _namespaceFallbacks;
        private readonly BlockRegistry _registry;

        private readonly Dictionary<string, RawSound> _decoded =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _decodedFromDisk =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly object _cacheLock = new object();
        private long _cachedBytes;

        // 每个命名空间一份 sounds.json 表（加载失败也缓存空表，避免反复读盘）
        private readonly Dictionary<string, SoundLibrary> _libraries =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly object _libraryLock = new object();

        /// <summary>type=event 的重定向最多跟几层（防止异常数据造成死循环）。</summary>
        private const int MaxEventDepth = 8;

        private readonly SemaphoreSlim _voices = new SemaphoreSlim(MaxVoices, MaxVoices);
        private readonly HashSet<string> _reported = new HashSet<string>(StringComparer.Ordinal);
        private readonly object _reportLock = new object();
        private readonly CancellationTokenSource _shutdown = new CancellationTokenSource();
        private readonly Random _rng = new Random();

        private volatile bool _enabled = true;
        private volatile bool _disposed;

        public AudioManager(
            string texturePackRoot,
            Dictionary<string, string> namespaceTextures,
            Dictionary<string, string> namespaceFallbacks,
            BlockRegistry registry,
            bool enabled = true)
        {
            _texturePackRoot = texturePackRoot;
            _namespaceTextures = CopyPackMap(namespaceTextures);
            _namespaceFallbacks = CopyPackMap(namespaceFallbacks);
            _registry = registry;
            _enabled = enabled;
        }

        /// <summary>对应 GlobalConfig 的 UseBlockSounds，运行期可热切换。</summary>
        public bool Enabled
        {
            get => _enabled;
            set => _enabled = value;
        }

        /// <summary>当前已缓存的解码音效数量（供状态查询与验收）。</summary>
        public int CachedSoundCount
        {
            get { lock (_cacheLock) return _decoded.Count; }
        }

        /// <summary>其中来自磁盘缓存（.cache.wav）的数量。</summary>
        public int CachedSoundFromDiskCount
        {
            get { lock (_cacheLock) return _decodedFromDisk.Count; }
        }

        /// <summary>
        /// 播放方块在指定动作下的音效。action 取值与 Blocks.json 的 TagSoundEvents 一致（Break / Place / …）。
        /// 不阻塞调用线程；找不到配置、文件缺失、设备不可用都只是静默跳过。
        /// </summary>
        public void PlayBlock(string blockId, string action)
        {
            if (!_enabled || _disposed || _registry == null || string.IsNullOrEmpty(action)) return;

            string bare = BareId(blockId);
            if (bare.Length == 0) return;
            // 门/床的配对占位符不是真实方块，没有音效
            if (bare[0] == '(') return;

            try
            {
                string eventId = _registry.GetSoundEvent(blockId, action);
                bool usedDefault = false;

                if (string.IsNullOrEmpty(eventId))
                {
                    eventId = _registry.GetDefaultSoundEvent(action);
                    usedDefault = !string.IsNullOrEmpty(eventId);
                }

                if (string.IsNullOrEmpty(eventId)) return;

                if (usedDefault)
                {
                    LogOnce($"default:{bare}:{action}", "Audio",
                        $"no sound tag for '{bare}' ({action}), using default group " +
                        $"'{_registry.SoundDefaultTag}'");
                }

                Enqueue(eventId, NextPitch(action), bare);
            }
            catch (Exception ex)
            {
                LogOnce("error", "Audio", $"PlayBlock failed: {ex.Message}");
            }
        }

        /// <summary>播放一个事件（不关心是哪个方块触发的）。</summary>
        public void PlayEvent(string eventId, float pitch = 1f)
        {
            if (!_enabled || _disposed || string.IsNullOrEmpty(eventId)) return;
            Enqueue(eventId, pitch <= 0f ? 1f : pitch, null);
        }

        // ---------- 播放调度 ----------

        private void Enqueue(string eventId, float pitch, string blockId)
        {
            if (!_voices.Wait(0))
            {
                LogOnce("voices", "Audio", $"all {MaxVoices} voices busy, dropping {eventId}");
                return;
            }

            CancellationToken token = _shutdown.Token;

            Task.Run(() =>
            {
                try
                {
                    PlayResolved(eventId, pitch, blockId, token);
                }
                catch (Exception ex)
                {
                    LogOnce("error", "Audio", $"playback failed: {ex.Message}");
                }
                finally
                {
                    _voices.Release();
                }
            }, token);
        }

        private void PlayResolved(string eventId, float pitch, string blockId,
            CancellationToken token)
        {
            ResolvedSound resolved = ResolveSound(eventId);

            if (resolved.Path == null)
            {
                // 事件本身没有可用文件：退回默认组对应的同一动作，再试一次
                string action = ActionOfEvent(eventId);
                string fallbackEvent = string.IsNullOrEmpty(action)
                    ? null
                    : _registry.GetDefaultSoundEvent(action);

                if (!string.IsNullOrEmpty(fallbackEvent) &&
                    !string.Equals(fallbackEvent, eventId, StringComparison.Ordinal))
                {
                    LogOnce($"missing:{eventId}", "Audio",
                        $"no playable file for '{eventId}', using '{fallbackEvent}'");
                    resolved = ResolveSound(fallbackEvent);
                    if (resolved.Path != null) eventId = fallbackEvent;
                }
            }

            if (resolved.Path == null || token.IsCancellationRequested) return;

            RawSound raw = GetOrDecode(resolved.Path, out bool sourceFromCache);
            if (raw == null) return;

            // 原版语义：sounds.json 条目的 pitch 与调用方给的随机 pitch 相乘；volume 是增益
            // （引擎最终增益上限是 1.0，>1 的条目按 1.0 播，避免削波）。
            float entryPitch = resolved.Pitch > 0f ? resolved.Pitch : 1f;
            float finalPitch = pitch * entryPitch;
            float gain = Math.Clamp(resolved.Volume, 0f, 1f);

            DecodedSound sound = SoundDecoder.ConvertToOutput(
                raw.Samples, raw.Channels, raw.SampleRate, finalPitch, gain);
            if (sound == null) return;

            int durationMs =
                (int)((long)sound.Samples.Length / sound.Channels * 1000 / sound.SampleRate);

            Logger.Info("Audio",
                $"{(string.IsNullOrEmpty(blockId) ? string.Empty : blockId + " ")}{eventId} -> " +
                $"{ShortSoundPath(resolved.Path)} pitch={finalPitch:F3} vol={gain:F2} " +
                $"({durationMs}ms{(sourceFromCache ? ", cache" : ", ogg")})");

            if (!WaveOutPlayer.Play(sound.Samples, sound.SampleRate, sound.Channels,
                    token, out string error))
            {
                LogOnce("device:" + error, "Audio", $"playback unavailable: {error}");
            }
        }

        /// <summary>日志里显示的文件名：去掉包路径，只留 Sound/ 之后的部分（如 dig/stone1.ogg）。</summary>
        private static string ShortSoundPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return string.Empty;

            string marker = "Sound" + Path.DirectorySeparatorChar;
            int index = path.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
            return index >= 0 ? path.Substring(index + marker.Length) : Path.GetFileName(path);
        }

        /// <summary>事件 ID 里的动作部分：minecraft:block.stone.break → Break。</summary>
        private static string ActionOfEvent(string eventId)
        {
            if (string.IsNullOrEmpty(eventId)) return null;

            int dot = eventId.LastIndexOf('.');
            if (dot < 0 || dot + 1 >= eventId.Length) return null;

            string action = eventId.Substring(dot + 1);
            return action.Length == 0
                ? null
                : char.ToUpperInvariant(action[0]) + action.Substring(1);
        }

        /// <summary>
        /// 一次事件解析的结果：落到哪个文件，以及 sounds.json 里该条目的 volume / pitch（原版语义）。
        /// Path 为 null 表示没找到可用文件（Volume/Pitch 此时无意义）。
        /// </summary>
        private readonly struct ResolvedSound
        {
            public readonly string Path;
            public readonly float Volume;
            public readonly float Pitch;

            public ResolvedSound(string path, float volume, float pitch)
            {
                Path = path;
                Volume = volume;
                Pitch = pitch;
            }

            public static ResolvedSound Missing => new ResolvedSound(null, 1f, 1f);
        }

        /// <summary>
        /// 事件 → 磁盘文件 + 该条目的 volume / pitch。优先查 TexturePack 里的 Sound/sounds.json
        /// （原版命名，按 weight 加权随机）；表里没有该事件时，退回按事件 ID 推导单一路径
        /// （Sound/block/stone/break.ogg，音量与音调按 1.0）。全部找不到时 Path 为 null。
        /// </summary>
        private ResolvedSound ResolveSound(string eventId)
        {
            string namespaceName = GetNamespace(eventId);
            string bare = BareEventId(eventId);

            SoundLibrary library = GetSoundLibrary(namespaceName);
            if (library.TryGetEvent(bare, out SoundEvent soundEvent))
            {
                ResolvedSound fromLibrary = ResolveFromLibrary(namespaceName, library,
                    soundEvent, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { bare });
                if (fromLibrary.Path != null) return fromLibrary;
            }

            // 表里没有：按事件 ID 推导单一路径
            string path = EventIdToPath(eventId);
            return path == null ? ResolvedSound.Missing : new ResolvedSound(path, 1f, 1f);
        }

        /// <summary>按命名空间取 sounds.json 表；文件缺失/损坏时得到空表（只探测一次）。</summary>
        private SoundLibrary GetSoundLibrary(string namespaceName)
        {
            lock (_libraryLock)
            {
                if (_libraries.TryGetValue(namespaceName, out SoundLibrary cached))
                    return cached;
            }

            string path = ResolveSoundPath(namespaceName, "Sound/sounds.json");
            SoundLibrary loaded = path == null ? new SoundLibrary() : SoundLibrary.Load(path);

            lock (_libraryLock)
            {
                if (_libraries.TryGetValue(namespaceName, out SoundLibrary existing))
                    return existing;
                _libraries[namespaceName] = loaded;
                return loaded;
            }
        }

        /// <summary>
        /// 在 sounds.json 的事件里挑一个能落地的条目：
        /// 先按 weight 加权随机挑起点，挑中的文件不存在就按顺序试其余条目；
        /// type=event 的条目会跟到被指向的事件（带深度上限与已访问集合防环），
        /// 最终带回该条目自己的 volume / pitch。
        /// </summary>
        private ResolvedSound ResolveFromLibrary(string namespaceName, SoundLibrary library,
            SoundEvent soundEvent, int depth, HashSet<string> visited)
        {
            List<SoundEntry> entries = soundEvent?.Sounds;
            if (entries == null || entries.Count == 0) return ResolvedSound.Missing;

            int count = entries.Count;
            int first = 0;

            int totalWeight = 0;
            for (int i = 0; i < count; i++)
                totalWeight += Math.Max(1, entries[i].Weight);

            if (totalWeight > 1)
            {
                int roll = _rng.Next(totalWeight);
                int accumulated = 0;
                for (int i = 0; i < count; i++)
                {
                    accumulated += Math.Max(1, entries[i].Weight);
                    if (roll < accumulated)
                    {
                        first = i;
                        break;
                    }
                }
            }

            for (int step = 0; step < count; step++)
            {
                SoundEntry entry = entries[(first + step) % count];

                if (entry.IsEvent)
                {
                    if (depth >= MaxEventDepth) continue;

                    string alias = BareEventId(entry.Name);
                    if (string.IsNullOrEmpty(alias) || !visited.Add(alias)) continue;

                    if (library.TryGetEvent(alias, out SoundEvent target))
                    {
                        ResolvedSound resolved = ResolveFromLibrary(namespaceName, library,
                            target, depth + 1, visited);
                        if (resolved.Path != null) return resolved;
                    }
                    continue;
                }

                string relative = SoundEntryRelativePath(entry.Name);
                if (relative == null) continue;

                string full = ResolveSoundPath(namespaceName, relative);
                if (full != null)
                    return new ResolvedSound(full, entry.Volume, entry.Pitch);
            }

            return ResolvedSound.Missing;
        }

        /// <summary>sounds.json 的声音名 → 相对命名空间根目录的路径（Sound/&lt;name&gt;.ogg）。</summary>
        private static string SoundEntryRelativePath(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;

            string text = name.Trim().Replace('\\', '/');
            int colon = text.IndexOf(':');
            if (colon >= 0) text = text.Substring(colon + 1);   // 目前均无前缀；有也没关系
            if (text.Length == 0) return null;

            if (!text.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase))
                text += ".ogg";

            return "Sound/" + text;
        }

        private static string BareEventId(string eventId)
        {
            if (string.IsNullOrEmpty(eventId)) return string.Empty;
            int colon = eventId.IndexOf(':');
            return (colon >= 0 ? eventId.Substring(colon + 1) : eventId).Trim();
        }

        private float NextPitch(string action)
        {
            _registry.GetSoundPitchRange(action, out float min, out float max);

            if (max < min) (min, max) = (max, min);
            if (Math.Abs(max - min) < 0.0001f) return min;

            lock (_reportLock)
                return min + (float)_rng.NextDouble() * (max - min);
        }

        private RawSound GetOrDecode(string path, out bool fromDiskCache)
        {
            fromDiskCache = false;

            lock (_cacheLock)
            {
                if (_decoded.TryGetValue(path, out RawSound cached))
                {
                    fromDiskCache = _decodedFromDisk.Contains(path);
                    return cached;
                }
            }

            string cachePath = SoundCache.PathFor(path);
            RawSound decoded = null;

            // 1. 磁盘缓存：上次解码结果，源文件没更新就直接用
            if (SoundCache.IsCurrent(path, cachePath))
            {
                decoded = SoundCache.Read(cachePath);
                if (decoded != null)
                {
                    fromDiskCache = true;
                }
                else
                {
                    // 损坏或格式不符：删掉，回车重新解码
                    try { File.Delete(cachePath); } catch { }
                }
            }

            // 2. 首次遇到这个文件：解码并写缓存，下次启动直接读
            if (decoded == null)
            {
                decoded = SoundDecoder.DecodeRaw(path);
                if (decoded != null && SoundCache.Write(cachePath, decoded))
                {
                    Logger.Info("Audio",
                        $"decoded & cached {Path.GetFileName(path)} " +
                        $"({decoded.SampleRate}Hz {decoded.Channels}ch, " +
                        $"{decoded.ByteCount / 1024}KB pcm)");
                }
            }

            if (decoded == null) return null;

            lock (_cacheLock)
            {
                if (_decoded.TryGetValue(path, out RawSound existing))
                {
                    fromDiskCache = _decodedFromDisk.Contains(path);
                    return existing;
                }

                if (_cachedBytes + decoded.ByteCount > MaxCachedBytes && _decoded.Count > 0)
                {
                    _decoded.Clear();
                    _decodedFromDisk.Clear();
                    _cachedBytes = 0;
                }

                _decoded[path] = decoded;
                _cachedBytes += decoded.ByteCount;
                if (fromDiskCache) _decodedFromDisk.Add(path);
                else _decodedFromDisk.Remove(path);
                return decoded;
            }
        }

        /// <summary>同类提示只打一次，避免缺文件时刷屏。</summary>
        private void LogOnce(string key, string partner, string message)
        {
            lock (_reportLock)
            {
                if (!_reported.Add(key)) return;
            }
            Logger.Info(partner, message);
        }

        // ---------- 路径解析 ----------

        private static string BareId(string blockId)
        {
            if (string.IsNullOrEmpty(blockId)) return string.Empty;
            int colon = blockId.IndexOf(':');
            return (colon >= 0 ? blockId.Substring(colon + 1) : blockId).Trim();
        }

        private string EventIdToPath(string eventId)
        {
            if (string.IsNullOrEmpty(eventId)) return null;

            string namespaceName = GetNamespace(eventId);
            int separator = eventId.IndexOf(':');
            string bare = separator >= 0 ? eventId.Substring(separator + 1) : eventId;
            if (bare.Length == 0) return null;

            // minecraft:block.wood.break -> Sound/block/wood/break.ogg
            string relativePath = Path.Combine("Sound",
                bare.Replace('.', Path.DirectorySeparatorChar) + ".ogg");
            return ResolveSoundPath(namespaceName, relativePath);
        }

        private string ResolveSoundPath(string namespaceName, string relativePath)
        {
            if (!IsValidPathSegment(namespaceName) ||
                string.IsNullOrWhiteSpace(relativePath) ||
                Path.IsPathRooted(relativePath))
                return null;

            string currentPack = GetPackSelection(_namespaceTextures, namespaceName);
            string fallbackPack = GetPackSelection(_namespaceFallbacks, namespaceName);
            string currentPath = BuildSoundPath(currentPack, namespaceName, relativePath);
            if (currentPath == null)
                return null;
            if (File.Exists(currentPath) ||
                string.Equals(currentPack, fallbackPack, StringComparison.OrdinalIgnoreCase))
                return File.Exists(currentPath) ? currentPath : null;

            string fallbackPath = BuildSoundPath(fallbackPack, namespaceName, relativePath);
            return fallbackPath != null && File.Exists(fallbackPath) ? fallbackPath : null;
        }

        private string BuildSoundPath(string pack, string namespaceName, string relativePath)
        {
            if (!IsValidPathSegment(pack))
                return null;

            string namespaceRoot = Path.GetFullPath(Path.Combine(
                _texturePackRoot, pack, "assets", namespaceName));
            string candidate = Path.GetFullPath(Path.Combine(namespaceRoot, relativePath));
            string rootPrefix = namespaceRoot.TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                Path.DirectorySeparatorChar;
            return candidate.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)
                ? candidate
                : null;
        }

        private static string GetNamespace(string id)
        {
            int separator = id?.IndexOf(':') ?? -1;
            return separator > 0 ? id.Substring(0, separator) : "minecraft";
        }

        private static string GetPackSelection(
            Dictionary<string, string> selections, string namespaceName)
        {
            if (selections.TryGetValue(namespaceName, out string pack))
                return pack;
            if (selections.TryGetValue("*", out pack))
                return pack;
            return "Default";
        }

        private static Dictionary<string, string> CopyPackMap(
            Dictionary<string, string> source)
        {
            var copy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (source != null)
            {
                foreach (var pair in source)
                {
                    if ((pair.Key != "*" && !IsValidPathSegment(pair.Key)) ||
                        !IsValidPathSegment(pair.Value))
                        throw new ArgumentException("Invalid namespace texture pack mapping.");
                    copy[pair.Key] = pair.Value;
                }
            }
            if (!copy.ContainsKey("*"))
                copy["*"] = "Default";
            return copy;
        }

        private static bool IsValidPathSegment(string value)
        {
            return !string.IsNullOrWhiteSpace(value) &&
                value != "." && value != ".." &&
                value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
                !value.Contains("/") && !value.Contains("\\") &&
                string.Equals(Path.GetFileName(value), value, StringComparison.Ordinal);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try { _shutdown.Cancel(); } catch { }

            lock (_cacheLock)
            {
                _decoded.Clear();
                _decodedFromDisk.Clear();
                _cachedBytes = 0;
            }

            _shutdown.Dispose();
        }
    }
}
