#!/usr/bin/env python3
"""extract_assets.py — 从 Minecraft 客户端/资源包提取方块/粒子贴图与音效（框架版）。

用法（原版客户端）：
    python extract_assets.py --mc-root "D:\\.minecraft" ^
        --version "26.3-Fabric 0.19.5" --out Package/TexturePack/Default/assets --dry-run

用法（资源包 zip 或解压目录，只提贴图）：
    python extract_assets.py --pack "Soartex Forever.zip" ^
        --out "Package/TexturePack/Soartex Forever" --dry-run
    --out 在 --pack 模式下是材质包根目录（贴图写 <out>/assets/minecraft/Texture/…，
    Animated.json 写 <out>/Animated.json）；缺省按包名取：<包所在目录>/Package/TexturePack/<包名>。
    材质包模式还会把 *.png.mcmeta 平铺拷到贴图目录，并读带动画的 mcmeta 生成 Animated.json；
    原版模式（--mc-root）不读/不拷 .mcmeta、不生成 Animated.json。

数据来源（Minecraft 26.3 正式版的目录约定）：
  * 贴图：versions/<version>/<version>.jar 里的
          assets/minecraft/textures/{block,particle}/*.png
  * 音效：assets 散列存储 —— assets/indexes/<id>.json 把逻辑路径映射到 sha1，
          真实内容在 assets/objects/<hash[:2]>/<hash>。jar 里没有音效，不要去 jar 里找。

只提三类资产：textures/block、textures/particle、sounds（含 sounds.json）。
语言文件、字体、shader、advancements 等一律跳过。

返回码：
  0  全部成功
  1  --mc-root 无效，或 jar 路径不存在（含 --pack 与 --mc-root 同时给）
  2  版本不存在 / 未指定 --version（已列出可选版本）
  3  没有可提取资产（jar 没匹配贴图，assets 没匹配音效）
  4  部分失败（有 WARN，但主要资产已提取）
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import shutil
import sys
import time
import zipfile
from dataclasses import dataclass, field
from pathlib import Path

# ---------------------------------------------------------------- 返回码 ----

EXIT_OK = 0
EXIT_BAD_ROOT = 1
EXIT_NO_VERSION = 2
EXIT_NOTHING = 3
EXIT_PARTIAL = 4

# ---------------------------------------------------------------- 输出布局 ----
# 相对 --out 的目标目录。--out 传纹理包的 assets 目录（如 Package/TexturePack/Default/assets），
# 输出直接是 minecraft/…，不再额外套一层 assets/（贴图包里的 -default- 等目录与它平级）。
# 不再保留 jar 里 block / blocks 的差异。

OUT_TEXTURE_BLOCKS = "minecraft/Texture/Blocks"
OUT_TEXTURE_PARTICLES = "minecraft/Texture/Particles"
OUT_SOUND_DIR = "minecraft/Sound"
OUT_SOUNDS_JSON = "minecraft/Sound/sounds.json"

# TODO: 提取白名单改为外部 JSON 配置，方便后续加 textures/item、textures/entity
#       现在 JAR_TEXTURE_RULES / SOUND_KEY_PREFIX / SOUNDS_JSON_KEY 是硬编码常量；
#       后续把这三项挪进 extract_assets.rules.json（或 --rules <path>），
#       由 resolve_rules() 读入并校验（前缀必须是 jar/index 内的相对路径，不允许 ".."）。

# jar 内条目前缀 → 输出目录。只有 .png 才会被提。
JAR_TEXTURE_RULES = (
    ("assets/minecraft/textures/block/", OUT_TEXTURE_BLOCKS),
    ("assets/minecraft/textures/particle/", OUT_TEXTURE_PARTICLES),
    ("assets/minecraft/textures/blocks/", OUT_TEXTURE_BLOCKS),   # 1.13 及以前的复数目录
)

SOUND_KEY_PREFIX = "minecraft/sounds/"
SOUNDS_JSON_KEY = "minecraft/sounds.json"

# 同一类告警最多原样打印这么多条，其余折叠成 "(N more)"
MAX_WARNS_PER_KIND = 5


# ---------------------------------------------------------------- 数据结构 ----

@dataclass
class Stats:
    matched: int = 0
    written: int = 0
    skipped: int = 0
    failed: int = 0
    nested: int = 0          # 命中前缀但位于子目录里的条目（平铺输出装不下，只统计不提取）


@dataclass
class McPaths:
    """resolve_mc_paths() 的探测结果：实际选中的每条路径，以及解析过程中的提示。"""
    mc_root: Path
    version: str
    version_dir: Path
    jar: Path | None = None
    version_json: Path | None = None
    assets_root: Path | None = None
    assets_isolated: bool = False
    index_id: str | None = None
    index_path: Path | None = None
    objects_dir: Path | None = None
    notes: list[str] = field(default_factory=list)


@dataclass
class PackPaths:
    """resolve_pack_paths() 的探测结果：资源包来源、包名、输出目录（材质包根目录）。"""
    archive: Path
    name: str
    out_root: Path


@dataclass
class AnimatedResult:
    """材质包 Animated.json 的生成统计。"""
    textures: int = 0          # 带动画的 .png.mcmeta 数量
    entries: int = 0           # 生成的动画条目数（一个贴图可能命中多个方块 key）
    mapped_textures: int = 0   # 成功反查到方块的贴图数
    unmapped: int = 0          # 反查不到方块、被跳过的贴图数
    non_animation: int = 0     # 没有 animation 字段的 mcmeta（如 mipmap_strategy）
    written: bool = False
    skipped_existing: bool = False


class WarningLog:
    """按类型去重的告警收集器：同一类原因最多原样打印 N 条，其余折叠成 "(N more)"。"""

    def __init__(self, limit: int = MAX_WARNS_PER_KIND) -> None:
        self._limit = limit
        self._counts: dict[str, int] = {}
        self._shown: dict[str, list[str]] = {}
        self._order: list[str] = []

    def add(self, kind: str, detail: str) -> None:
        if kind not in self._counts:
            self._counts[kind] = 0
            self._shown[kind] = []
            self._order.append(kind)
        self._counts[kind] += 1
        if len(self._shown[kind]) < self._limit:
            self._shown[kind].append(detail)

    @property
    def total(self) -> int:
        return sum(self._counts.values())

    def emit(self) -> None:
        for kind in self._order:
            for detail in self._shown[kind]:
                print(f"WARN: {kind}: {detail}")
            extra = self._counts[kind] - len(self._shown[kind])
            if extra > 0:
                print(f"WARN: ({extra} more {kind})")


# ---------------------------------------------------------------- 工具函数 ----

def safe_join(base: Path, *parts: str) -> Path | None:
    """把不可信来源的相对路径拼到 base 下；任何可疑形式都返回 None。

    拒绝：空片段、绝对路径（/ 或 \\ 开头）、盘符（C:foo）、含 .. 或 . 的片段、
          以及拼出来之后不在 base 之内的结果。jar 条目与 asset index 的键都算不可信输入，
          即使原版包本身可信也照样检查。
    """
    if base is None:
        return None

    for part in parts:
        if part is None:
            return None
        text = str(part).replace("\\", "/")
        if not text or text.startswith("/"):
            return None
        if len(text) >= 2 and text[1] == ":":
            return None          # 盘符（C:foo / C:/foo）
        if ":" in text:
            return None
        for segment in text.split("/"):
            if segment in ("", ".", ".."):
                return None

    try:
        base_resolved = base.resolve()
        target = base.joinpath(*parts).resolve()
    except OSError:
        return None

    if target != base_resolved and base_resolved not in target.parents:
        return None
    return target


def sha1_of_file(path: Path, chunk_size: int = 1 << 20) -> str:
    """返回文件的 SHA1 十六进制串。读失败会抛 OSError，由调用方记 warn。"""
    digest = hashlib.sha1()
    with open(path, "rb") as handle:
        while True:
            chunk = handle.read(chunk_size)
            if not chunk:
                break
            digest.update(chunk)
    return digest.hexdigest()


def write_bytes_atomic(target: Path, data: bytes) -> bool:
    """先写 <name>.tmp 再 os.replace，失败时清掉临时文件。"""
    temp = target.with_name(target.name + ".tmp")
    try:
        target.parent.mkdir(parents=True, exist_ok=True)
        with open(temp, "wb") as handle:
            handle.write(data)
        os.replace(temp, target)
        return True
    except OSError:
        _remove_quietly(temp)
        return False


def copy_file_atomic(source: Path, target: Path) -> bool:
    """先拷到 <name>.tmp 再 os.replace，避免留下半截音效文件。"""
    temp = target.with_name(target.name + ".tmp")
    try:
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(source, temp)
        os.replace(temp, target)
        return True
    except OSError:
        _remove_quietly(temp)
        return False


def _remove_quietly(path: Path) -> None:
    try:
        if path.exists():
            path.unlink()
    except OSError:
        pass


# ---------------------------------------------------------------- 路径解析 ----

def list_versions(mc_root: Path) -> list[str]:
    """versions/ 下的所有子目录名（按名字排序）。"""
    versions_dir = mc_root / "versions"
    if not versions_dir.is_dir():
        return []
    try:
        return sorted(p.name for p in versions_dir.iterdir() if p.is_dir())
    except OSError:
        return []


def resolve_mc_paths(mc_root: Path, version: str) -> McPaths:
    """按 §3 的顺序定位 jar / assets / assetIndex / indexes / objects。

    顺序：
      jar      <mc-root>/versions/<version>/<version>.jar
      assets   <mc-root>/versions/<version>/assets/（版本隔离），否则 <mc-root>/assets/
      index id versions/<version>/<version>.json 里的 assetIndex.id；
               没有 json（或没这个字段）时，在 assets/indexes/ 里取最近修改的 *.json
      indexes  <assets>/indexes/<id>.json
      objects  <assets>/objects/
    """
    version_dir = mc_root / "versions" / version
    paths = McPaths(mc_root=mc_root, version=version, version_dir=version_dir)

    jar = version_dir / f"{version}.jar"
    if jar.is_file():
        paths.jar = jar

    version_json = version_dir / f"{version}.json"
    if version_json.is_file():
        paths.version_json = version_json

    # assets：先看版本隔离目录，再看共享目录
    isolated = version_dir / "assets"
    shared = mc_root / "assets"
    if isolated.is_dir():
        paths.assets_root = isolated
        paths.assets_isolated = True
    elif shared.is_dir():
        paths.assets_root = shared

    # TODO: 版本隔离探测更精细（某些启动器的 assets 路径变体）
    #       目前只有 "versions/<v>/assets" 与 "根/assets" 两种。若遇到启动器把
    #       assets 放在 <mc-root>/assets-<version>/ 或 shared 与 isolated 混用
    #       （index 在 shared、objects 在 isolated），需要在这里分别探测
    #       indexes_dir 与 objects_dir，而不是共用一个 assets_root。

    indexes_dir = (paths.assets_root / "indexes") if paths.assets_root else None

    index_id: str | None = None
    if paths.version_json is not None:
        try:
            meta = json.loads(paths.version_json.read_text(encoding="utf-8"))
            asset_index = meta.get("assetIndex") if isinstance(meta, dict) else None
            if isinstance(asset_index, dict) and asset_index.get("id"):
                index_id = str(asset_index["id"])
        except (OSError, ValueError) as exc:
            paths.notes.append(f"读取 {paths.version_json.name} 失败：{exc}")

    if index_id is None and indexes_dir is not None and indexes_dir.is_dir():
        try:
            candidates = sorted(indexes_dir.glob("*.json"),
                                key=lambda p: p.stat().st_mtime, reverse=True)
        except OSError:
            candidates = []
        if candidates:
            index_id = candidates[0].stem
            paths.notes.append(
                f"version json 里没有 assetIndex.id，改用 indexes 下最新的 {candidates[0].name}")

    paths.index_id = index_id

    if index_id and indexes_dir is not None:
        index_path = safe_join(indexes_dir, f"{index_id}.json")
        if index_path is None:
            paths.notes.append(f"assetIndex.id 不安全，已忽略：{index_id!r}")
        elif index_path.is_file():
            paths.index_path = index_path
        else:
            paths.notes.append(f"找不到索引文件：{index_path}")

    if paths.assets_root is not None:
        objects_dir = paths.assets_root / "objects"
        if objects_dir.is_dir():
            paths.objects_dir = objects_dir

    return paths


def resolve_pack_paths(pack_zip: Path, out: str | None) -> PackPaths:
    """定位资源包的输出目录（材质包根目录）。

    包名取 zip 文件名（去掉 .zip）或目录名，例如 "Soartex Forever.zip" → "Soartex Forever"。
    --out 缺省时按包名落到 <来源所在目录>/Package/TexturePack/<包名>，
    与 TextureCache 的 <纹理包根>/<包名>/assets/<命名空间>/... 布局一致：
    贴图写 <out>/assets/minecraft/Texture/…，Animated.json 写 <out>/Animated.json。
    """
    name = pack_zip.stem if pack_zip.is_file() else pack_zip.name
    if out:
        out_root = Path(out).expanduser()
    else:
        out_root = pack_zip.parent / "Package" / "TexturePack" / name
    return PackPaths(archive=pack_zip, name=name, out_root=out_root)


class SourceArchive:
    """统一 zip 文件与解压目录的只读访问：names() 给相对路径（/ 分隔），read() 取字节。"""

    def __init__(self, path: Path) -> None:
        self.path = path
        self._zip: zipfile.ZipFile | None = None
        self._root: Path | None = None
        if path.is_dir():
            self._root = path
        else:
            self._zip = zipfile.ZipFile(path, "r")

    def names(self) -> list[str]:
        if self._zip is not None:
            return [i.filename for i in self._zip.infolist() if not i.is_dir()]
        result: list[str] = []
        if self._root is not None:
            for dirpath, _dirnames, filenames in os.walk(self._root):
                for filename in filenames:
                    rel = (Path(dirpath) / filename).relative_to(self._root)
                    result.append(rel.as_posix())
        return sorted(result)

    def read(self, name: str) -> bytes:
        if self._zip is not None:
            return self._zip.read(name)
        return (self._root / name).read_bytes()

    def close(self) -> None:
        if self._zip is not None:
            self._zip.close()
            self._zip = None

    def __enter__(self) -> "SourceArchive":
        return self

    def __exit__(self, *exc: object) -> None:
        self.close()


# ---------------------------------------------------------------- 贴图提取 ----

def match_texture_rule(entry: str) -> tuple[str, str] | None:
    """判断 jar 条目是不是要提的贴图，返回 (输出相对目录, 文件名)；不是则返回 None。

    jar 里的 block / particle 目录目前是平铺的，子目录保守跳过（避免把嵌套名字压平）。
    # TODO: 支持 1.14 之前的 textures/blocks 复数前缀（如果当前只处理单数，明确标注）
    #       复数前缀已列入 JAR_TEXTURE_RULES；但旧版还有 textures/blocks/<子目录>/*.png，
    #       现在的 "/" in basename 判断会跳过它们。需要时在这里放开嵌套并把相对路径透传下去。
    """
    for prefix, out_dir in JAR_TEXTURE_RULES:
        if not entry.startswith(prefix) or not entry.lower().endswith(".png"):
            continue
        basename = entry[len(prefix):]
        if not basename or "/" in basename:
            continue
        return out_dir, basename
    return None


def is_nested_texture_entry(entry: str) -> bool:
    """命中贴图前缀、但路径还带着子目录的条目（例如资源包里的 textures/block/anvil/base.png）。

    输出目录是平铺的 Texture/Blocks/<basename>，子目录贴图没法保留层级（还会撞名），
    所以只统计不提取。
    """
    for prefix, _ in JAR_TEXTURE_RULES:
        if entry.startswith(prefix) and entry.lower().endswith(".png"):
            return "/" in entry[len(prefix):]
    return False


def extract_textures_from_source(archive_path: Path, out_root: Path, *, force: bool,
                                 dry_run: bool, warnings: WarningLog,
                                 kind: str = "jar") -> Stats:
    """从一个 zip（客户端 jar 或资源包）或解压目录里提取 textures/block 与 textures/particle 的 png。

    两者目录结构完全一样（assets/minecraft/textures/{block,particle}/*.png），
    区别只在来源，所以共用这一份实现；kind 只影响告警里的措辞。
    """
    stats = Stats()

    try:
        source = SourceArchive(archive_path)
    except (OSError, zipfile.BadZipFile) as exc:
        warnings.add(kind, f"无法打开 {archive_path}: {exc}")
        stats.failed += 1
        return stats

    with source:
        for name in source.names():
            rule = match_texture_rule(name)
            if rule is None:
                if is_nested_texture_entry(name):
                    stats.nested += 1
                continue

            out_dir, basename = rule
            stats.matched += 1

            target = safe_join(out_root, out_dir, basename)
            if target is None:
                stats.failed += 1
                warnings.add("unsafe texture path", name)
                continue

            if target.exists() and not force:
                stats.skipped += 1
                continue

            if dry_run:
                stats.written += 1       # 干跑：记为"将写入"
                continue

            try:
                data = source.read(name)
            except (OSError, zipfile.BadZipFile, RuntimeError) as exc:
                stats.failed += 1
                warnings.add("read archive entry", f"{name}: {exc}")
                continue

            if write_bytes_atomic(target, data):
                stats.written += 1
            else:
                stats.failed += 1
                warnings.add("write failed", str(target))

            # TODO: 进度输出（每 200 个文件打一行，或 --quiet 静默）
            #       放在这里：先扫一遍 namelist 统计总条目数，再在循环里
            #       if stats.matched % 200 == 0: print(f"[textures] {stats.matched}/{total}", end="\r")
            #       加 --quiet 参数时跳过所有 print。

    return stats


def extract_textures_from_jar(jar: Path, out_root: Path, *, force: bool,
                              dry_run: bool, warnings: WarningLog) -> Stats:
    """从客户端 jar 提取 textures/block 与 textures/particle 的 png。"""
    return extract_textures_from_source(jar, out_root, force=force, dry_run=dry_run,
                                        warnings=warnings, kind="jar")


def extract_textures_from_pack(pack: Path, out_root: Path, *, force: bool,
                               dry_run: bool, warnings: WarningLog) -> Stats:
    """从资源包（zip 或解压目录）提取贴图（只认 minecraft 命名空间，布局与 jar 一致）。"""
    return extract_textures_from_source(pack, out_root, force=force, dry_run=dry_run,
                                        warnings=warnings, kind="pack")


def match_mcmeta_rule(entry: str) -> tuple[str, str] | None:
    """判断条目是不是贴图的 .png.mcmeta，返回 (输出相对目录, 文件名)；不是则返回 None。"""
    if not entry.lower().endswith(".png.mcmeta"):
        return None
    for prefix, out_dir in JAR_TEXTURE_RULES:
        if not entry.startswith(prefix):
            continue
        basename = entry[len(prefix):]
        if not basename or "/" in basename:
            continue
        return out_dir, basename
    return None


def extract_mcmeta_from_source(archive_path: Path, out_root: Path, *, force: bool,
                               dry_run: bool, warnings: WarningLog) -> Stats:
    """把材质包里的 *.png.mcmeta 平铺拷到 Texture/Blocks 或 Texture/Particles。

    C# 不读这些文件（动画参数走 Animated.json），拷贝只为保持材质包原样、方便对照。
    原版模式（--mc-root）不调用它：原版 jar 的 mcmeta 主要是 mipmap_strategy 之类，项目用不上。
    """
    stats = Stats()

    try:
        source = SourceArchive(archive_path)
    except (OSError, zipfile.BadZipFile) as exc:
        warnings.add("pack", f"无法打开 {archive_path}: {exc}")
        stats.failed += 1
        return stats

    with source:
        for name in source.names():
            rule = match_mcmeta_rule(name)
            if rule is None:
                continue

            out_dir, basename = rule
            stats.matched += 1

            target = safe_join(out_root, out_dir, basename)
            if target is None:
                stats.failed += 1
                warnings.add("unsafe mcmeta path", name)
                continue

            if target.exists() and not force:
                stats.skipped += 1
                continue

            if dry_run:
                stats.written += 1
                continue

            try:
                data = source.read(name)
            except (OSError, zipfile.BadZipFile, RuntimeError) as exc:
                stats.failed += 1
                warnings.add("read archive entry", f"{name}: {exc}")
                continue

            if write_bytes_atomic(target, data):
                stats.written += 1
            else:
                stats.failed += 1
                warnings.add("write failed", str(target))

    return stats


# ---------------------------------------------------------------- 动画配置 ----

PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"
TICKS_PER_SECOND = 20.0


def _bare_id(name: str) -> str:
    return name.split(":", 1)[1] if ":" in name else name


def _read_json_file(path: Path) -> dict:
    """读一份配置 JSON；缺失或损坏按空表处理（不影响贴图提取）。"""
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {}
    return data if isinstance(data, dict) else {}


def read_png_size(data: bytes) -> tuple[int, int] | None:
    """从 PNG 头里取 (宽, 高)；不是 PNG 或太短则返回 None。"""
    if len(data) < 24 or data[:8] != PNG_SIGNATURE:
        return None
    width = int.from_bytes(data[16:20], "big")
    height = int.from_bytes(data[20:24], "big")
    if width <= 0 or height <= 0:
        return None
    return width, height


def build_texture_block_index(config_dir: Path) -> dict[str, list[str]]:
    """贴图名（不带命名空间）→ 候选方块 key（带命名空间）的反查表。

    顺序：
      1) 全局 Animated.json 里 Texture 正好等于该贴图的方块（主贴图，最可信）
      2) RenderRules.json 的 Textures：方块 → 面 → 贴图（只收全局动画表里没有的方块）
      3) Blocks.json 的 Whole：贴图名 = 方块名（同样只收全局动画表里没有的方块）
    图片名反查不到时（例如某方块的第 2/3 面贴图，或粒子贴图）就不写进 Animated.json。
    """
    index: dict[str, list[str]] = {}
    global_animated = _read_json_file(config_dir / "Animated.json")

    def add(key: str, texture: str) -> None:
        bare = _bare_id(texture)
        if not bare:
            return
        keys = index.setdefault(bare, [])
        if key not in keys:
            keys.append(key)

    for key, entry in global_animated.items():
        if not isinstance(entry, dict):
            continue
        texture = entry.get("Texture")
        if isinstance(texture, str) and texture:
            add(key, texture)

    known = {_bare_id(str(k)).lower() for k in global_animated}

    render_rules = _read_json_file(config_dir / "RenderRules.json")
    textures = render_rules.get("Textures")
    if isinstance(textures, dict):
        for key, faces in textures.items():
            if _bare_id(str(key)).lower() in known:
                continue
            if isinstance(faces, str):
                add(key, faces)
            elif isinstance(faces, dict):
                for value in faces.values():
                    if isinstance(value, str):
                        add(key, value)

    blocks = _read_json_file(config_dir / "Blocks.json")
    whole = blocks.get("Whole")
    if isinstance(whole, list):
        for name in whole:
            if not isinstance(name, str) or _bare_id(name).lower() in known:
                continue
            add(f"minecraft:{name}", f"minecraft:{name}")

    return index


def build_animated_json(archive_path: Path, pack_root: Path, config_dir: Path, *,
                        force: bool, dry_run: bool, warnings: WarningLog) -> AnimatedResult:
    """读材质包的 *.png.mcmeta，按原版参数生成 <pack_root>/Animated.json。

    字段映射（以项目 Animated.json 的真实字段为准，key 是方块 id）：
      key         = 贴图名反查到的方块 id（见 build_texture_block_index）
      Frames      = 贴图高 / 帧高（缺省每帧是正方形 → png 高 / png 宽；
                    有 width/height 时按 height 校验并除）
      Framerate   = 20 / frametime（mcmeta 的 frametime 是 tick/帧，项目里 Framerate 是 帧/秒）
      Loop        = true（mcmeta 没有 loop 概念，原版动画都循环）
      Interpolate = 只在 mcmeta 明确写 interpolate:true 时写 true（否则不写，沿用默认/全局值）
      Texture     = "minecraft:<贴图名>"
    frames 数组（重排/回放帧）项目没有对应字段：帧数仍按 png 尺寸算，忽略播放顺序。
    """
    result = AnimatedResult()
    target_json = safe_join(pack_root, "Animated.json")
    if target_json is None:
        warnings.add("unsafe animated path", str(pack_root))
        return result

    index = build_texture_block_index(config_dir)
    entries: dict[str, dict] = {}

    try:
        source = SourceArchive(archive_path)
    except (OSError, zipfile.BadZipFile) as exc:
        warnings.add("pack", f"无法打开 {archive_path}: {exc}")
        return result

    with source:
        for name in source.names():
            rule = match_mcmeta_rule(name)
            if rule is None:
                continue
            out_dir, basename = rule
            if out_dir != OUT_TEXTURE_BLOCKS:
                continue        # Animated.json 只表达方块动画（粒子贴图没有方块 key）

            try:
                mcmeta = json.loads(source.read(name).decode("utf-8-sig"))
            except (OSError, zipfile.BadZipFile, RuntimeError, UnicodeDecodeError, ValueError) as exc:
                warnings.add("read mcmeta", f"{name}: {exc}")
                continue
            if not isinstance(mcmeta, dict):
                continue

            animation = mcmeta.get("animation")
            if not isinstance(animation, dict):
                result.non_animation += 1      # 如 {"texture":{"mipmap_strategy":...}}
                continue

            result.textures += 1
            tex_name = basename[:-len(".png.mcmeta")]

            try:
                png = source.read(name[:-len(".mcmeta")])
            except (OSError, zipfile.BadZipFile, RuntimeError) as exc:
                warnings.add("read mcmeta png", f"{name}: {exc}")
                continue
            size = read_png_size(png)
            if size is None:
                warnings.add("bad mcmeta png", f"{name}: 找不到同名的 .png 或不是 PNG")
                continue
            png_w, png_h = size

            frame_w = animation.get("width")
            frame_h = animation.get("height")
            if frame_w is not None and (not isinstance(frame_w, int) or isinstance(frame_w, bool)
                                        or frame_w <= 0):
                warnings.add("bad mcmeta", f"{name}: width 非法 ({frame_w!r})")
                continue
            if frame_h is not None and (not isinstance(frame_h, int) or isinstance(frame_h, bool)
                                        or frame_h <= 0):
                warnings.add("bad mcmeta", f"{name}: height 非法 ({frame_h!r})")
                continue
            if frame_w is None:
                frame_w = png_w
            if frame_h is None:
                frame_h = png_w
            if png_w != frame_w or png_h % frame_h != 0:
                warnings.add("mcmeta size mismatch",
                             f"{name}: png {png_w}x{png_h} 与帧尺寸 {frame_w}x{frame_h} 对不上")
                continue
            frames = png_h // frame_h
            if frames <= 0:
                warnings.add("bad mcmeta", f"{name}: 帧数 <= 0")
                continue

            frametime = animation.get("frametime", 1)
            if isinstance(frametime, bool) or not isinstance(frametime, (int, float)) \
                    or frametime <= 0:
                warnings.add("bad mcmeta", f"{name}: frametime 非法 ({frametime!r})")
                continue
            framerate = round(TICKS_PER_SECOND / float(frametime), 4)

            entry: dict = {"Frames": frames, "Framerate": framerate, "Loop": True}
            if animation.get("interpolate") is True:
                entry["Interpolate"] = True
            entry["Texture"] = f"minecraft:{tex_name}"

            keys = index.get(tex_name, [])
            if not keys:
                result.unmapped += 1
                print(f"INFO: 动画贴图 '{tex_name}' 反查不到对应方块，已跳过")
                continue
            result.mapped_textures += 1
            for key in keys:
                entries[key] = dict(entry)

    result.entries = len(entries)
    if not entries:
        print("INFO: 材质包没有能落到方块的带动画 .png.mcmeta，不生成 Animated.json")
        return result

    if target_json.exists() and not force:
        result.skipped_existing = True
        print(f"INFO: {target_json} 已存在，跳过（--force 才覆盖）")
        return result

    payload = json.dumps(dict(sorted(entries.items())), indent=4, ensure_ascii=False) + "\n"
    if dry_run:
        result.written = True        # 干跑：记为"将写入"
        return result
    if write_bytes_atomic(target_json, payload.encode("utf-8")):
        result.written = True
    else:
        warnings.add("write failed", str(target_json))
    return result


# ---------------------------------------------------------------- 音效提取 ----

def extract_sounds_from_assets(index_path: Path, objects_dir: Path, out_root: Path, *,
                               force: bool, dry_run: bool, warnings: WarningLog) -> Stats:
    """按 asset index 从 objects/<hash[:2]>/<hash> 拷音效与 sounds.json 到 Sound/。"""
    stats = Stats()

    try:
        index = json.loads(index_path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as exc:
        warnings.add("asset index", f"无法读取 {index_path}: {exc}")
        stats.failed += 1
        return stats

    objects = index.get("objects") if isinstance(index, dict) else None
    if not isinstance(objects, dict):
        warnings.add("asset index", f"{index_path} 里没有 objects 表")
        stats.failed += 1
        return stats

    for key in sorted(objects):
        entry = objects[key]
        if not isinstance(entry, dict):
            continue

        if key == SOUNDS_JSON_KEY:
            out_rel = OUT_SOUNDS_JSON
        elif key.startswith(SOUND_KEY_PREFIX) and key.lower().endswith(".ogg"):
            out_rel = f"{OUT_SOUND_DIR}/{key[len(SOUND_KEY_PREFIX):]}"
        else:
            continue

        stats.matched += 1
        _extract_one_object(entry, key, out_rel, objects_dir, out_root,
                            stats, force=force, dry_run=dry_run, warnings=warnings)

        # TODO: 进度输出（每 200 个文件打一行，或 --quiet 静默）
        #       放在这里：if stats.matched % 200 == 0: print(f"[sounds] {stats.matched}/{len(objects)}", end="\r")

    return stats


def _extract_one_object(entry: dict, key: str, out_rel: str, objects_dir: Path,
                        out_root: Path, stats: Stats, *, force: bool, dry_run: bool,
                        warnings: WarningLog) -> None:
    """处理 index 里的一条记录：定位散列文件 → 校验 sha1 → 拷到目标路径。"""
    digest = entry.get("hash")
    if not isinstance(digest, str) or len(digest) < 3:
        stats.failed += 1
        warnings.add("bad index entry", f"{key}: hash 缺失或格式不对")
        return

    source = safe_join(objects_dir, digest[:2], digest)
    if source is None:
        stats.failed += 1
        warnings.add("unsafe object hash", f"{key}: {digest!r}")
        return

    if not source.is_file():
        stats.failed += 1
        warnings.add("missing object", f"{source} (for {key})")
        return

    try:
        actual = sha1_of_file(source)
    except OSError as exc:
        stats.failed += 1
        warnings.add("read object", f"{source}: {exc}")
        return

    if actual.lower() != digest.lower():
        stats.failed += 1
        warnings.add("sha1 mismatch", f"{source} (expected {digest}, got {actual})")
        return

    target = safe_join(out_root, out_rel)
    if target is None:
        stats.failed += 1
        warnings.add("unsafe sound path", key)
        return

    if target.exists() and not force:
        stats.skipped += 1
        return

    if dry_run:
        stats.written += 1
        return

    if copy_file_atomic(source, target):
        stats.written += 1
    else:
        stats.failed += 1
        warnings.add("copy failed", str(target))


# ---------------------------------------------------------------- 统计输出 ----

def format_stats_line(name: str, stats: Stats, dry_run: bool) -> str:
    """[textures] matched=... written=... skipped=... failed=... 对齐格式。"""
    label = f"[{name}]".ljust(11)
    line = (f"{label} matched={stats.matched:<5} written={stats.written:<5} "
            f"skipped={stats.skipped:<5} failed={stats.failed:<5}")
    return line + "  (dry-run)" if dry_run else line


def report(textures: Stats | None, sounds: Stats | None, warnings: WarningLog,
           elapsed: float, dry_run: bool) -> None:
    """打印两类资产的统计、去重后的告警、总耗时。"""
    # TODO: 失败文件列表输出到 --report-json <path>，供安装程序读取
    #       目前只在 stats 里记了 failed 计数。要落盘就把每个失败项
    #       （kind + path + 原因）在 warnings.add 的地方记进 list，在这里写 JSON。

    if textures is not None:
        print(format_stats_line("textures", textures, dry_run))
        if textures.nested:
            print(f"[textures] nested={textures.nested:<5} "
                  f"(未提取：输出目录是平铺的 Texture/Blocks，子目录贴图放不下)")
    if sounds is not None:
        print(format_stats_line("sounds", sounds, dry_run))

    warnings.emit()
    print(f"Total: {elapsed:.1f}s")


# ---------------------------------------------------------------- 参数与入口 ----

def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        prog="extract_assets.py",
        description="从 Minecraft 客户端/资源包提取方块/粒子贴图与音效（只读本地文件，不联网）。",
    )
    parser.add_argument("--mc-root", default=None, metavar="PATH",
                        help=".minecraft 目录（含 versions/ 与 assets/）；与 --pack 二选一")
    parser.add_argument("--pack", default=None, metavar="PATH",
                        help="资源包来源（zip 文件或解压后的目录，minecraft 命名空间，布局同 jar）；"
                             "与 --mc-root 二选一，只提贴图 + 拷 .mcmeta + 生成 Animated.json")
    parser.add_argument("--version", default=None, metavar="NAME",
                        help="版本名（versions/ 下的目录名）；缺省时列出可选版本并以返回码 2 退出")
    parser.add_argument("--out", default=None, metavar="PATH",
                        help="输出目录：--mc-root 模式是纹理包的 assets 目录"
                             "（如 Package/TexturePack/Default/assets）；"
                             "--pack 模式是材质包根目录（贴图写 <out>/assets/minecraft/Texture/…，"
                             "Animated.json 写 <out>/Animated.json），缺省为 "
                             "<来源所在目录>/Package/TexturePack/<包名>")
    parser.add_argument("--force", action="store_true",
                        help="覆盖已存在的文件（默认跳过）")
    parser.add_argument("--only", choices=("textures", "sounds"), default=None,
                        help="只提取某一类，默认两类都提（--pack 模式只支持 textures）")
    parser.add_argument("--dry-run", action="store_true",
                        help="只统计并打印将要做什么，不写盘")
    return parser.parse_args(argv)


def find_config_pack_dir(out_root: Path) -> Path:
    """找全局 ConfigPack/minecraft（生成 Animated.json 时反查贴图→方块要用它）。

    顺序：脚本所在仓库根 → 输出目录逐级往上（<repo>/Package/TexturePack/<包名> 的 repo 层）。
    """
    script_dir = Path(__file__).resolve().parent
    candidates = [script_dir / "Package" / "ConfigPack" / "minecraft"]
    resolved = out_root.resolve()
    for parent in resolved.parents:
        candidates.append(parent / "Package" / "ConfigPack" / "minecraft")
        if (parent / "Package").is_dir():
            break
    for candidate in candidates:
        if candidate.is_dir():
            return candidate
    return candidates[0]


def run_pack_mode(args: argparse.Namespace, started: float) -> int:
    """--pack 模式：从资源包（zip 或解压目录）提贴图 + 拷 .mcmeta + 生成 Animated.json。

    输出是材质包根目录：贴图写 <out>/assets/minecraft/Texture/…，Animated.json 写 <out>/Animated.json。
    """
    pack_path = Path(args.pack).expanduser()
    if not pack_path.exists():
        print(f"ERROR: --pack 路径不存在：{pack_path}")
        return EXIT_BAD_ROOT
    if pack_path.is_file() and not zipfile.is_zipfile(pack_path):
        print(f"ERROR: --pack 不是 zip 归档也不是目录：{pack_path}")
        return EXIT_BAD_ROOT
    if args.only == "sounds":
        print("ERROR: 资源包模式只提贴图，不支持 --only sounds。")
        return EXIT_BAD_ROOT

    paths = resolve_pack_paths(pack_path, args.out)
    assets_root = paths.out_root / "assets"
    print(f"pack:       {paths.archive}")
    print(f"pack name:  {paths.name}")
    print(f"out:        {paths.out_root}")
    print(f"assets:     {assets_root}")
    if args.dry_run:
        print("mode:       dry-run（不写盘）")

    warnings = WarningLog()
    textures_stats = extract_textures_from_pack(
        paths.archive, assets_root,
        force=args.force, dry_run=args.dry_run, warnings=warnings)
    mcmeta_stats = extract_mcmeta_from_source(
        paths.archive, assets_root,
        force=args.force, dry_run=args.dry_run, warnings=warnings)
    config_dir = find_config_pack_dir(paths.out_root)
    animated = build_animated_json(
        paths.archive, paths.out_root, config_dir,
        force=args.force, dry_run=args.dry_run, warnings=warnings)

    elapsed = time.perf_counter() - started
    print(format_stats_line("textures", textures_stats, args.dry_run))
    if textures_stats.nested:
        print(f"[textures] nested={textures_stats.nested:<5} "
              f"(未提取：输出目录是平铺的 Texture/Blocks，子目录贴图放不下)")
    print(format_stats_line("mcmeta", mcmeta_stats, args.dry_run))
    if animated.entries:
        if args.dry_run:
            state = "dry-run"
        elif animated.written:
            state = "written"
        elif animated.skipped_existing:
            state = "skipped(existing)"
        else:
            state = "none"
        print(f"[animated]  entries={animated.entries:<5} {state}  "
              f"(mcmeta={animated.textures} mapped={animated.mapped_textures} "
              f"unmapped={animated.unmapped} non-animation={animated.non_animation})")
    warnings.emit()
    print(f"Total: {elapsed:.1f}s")

    if textures_stats.matched + mcmeta_stats.matched == 0 and animated.entries == 0:
        return EXIT_NOTHING
    if textures_stats.failed > 0 or mcmeta_stats.failed > 0 or warnings.total > 0:
        return EXIT_PARTIAL
    return EXIT_OK


def main(argv: list[str] | None = None) -> int:
    started = time.perf_counter()
    args = parse_args(argv)

    if args.pack is not None:
        if args.mc_root is not None:
            print("ERROR: --pack 与 --mc-root 只能给一个。")
            return EXIT_BAD_ROOT
        return run_pack_mode(args, started)

    if args.mc_root is None:
        print("ERROR: 需要 --mc-root（原版客户端）或 --pack（资源包 zip/目录）。")
        return EXIT_BAD_ROOT
    if args.out is None:
        print("ERROR: 缺少 --out（输出目录，例如 Package/TexturePack/Default/assets）。")
        return EXIT_BAD_ROOT

    mc_root = Path(args.mc_root).expanduser()
    if not mc_root.is_dir():
        print(f"ERROR: --mc-root 不是有效目录：{mc_root}")
        return EXIT_BAD_ROOT

    versions = list_versions(mc_root)
    if args.version not in versions:
        if args.version:
            print(f"ERROR: 版本 '{args.version}' 不存在于 {mc_root / 'versions'}。")
        else:
            print("ERROR: 未指定 --version。")
        if versions:
            print(f"{mc_root / 'versions'} 下的可选版本：")
            for name in versions:
                print(f"  {name}")
        else:
            print(f"  （{mc_root / 'versions'} 下没有任何版本目录）")
        return EXIT_NO_VERSION

    paths = resolve_mc_paths(mc_root, args.version)
    for note in paths.notes:
        print(f"WARN: {note}")

    print(f"version:    {args.version}")
    print(f"jar:        {paths.jar if paths.jar else '（缺失）'}")
    assets_label = str(paths.assets_root) if paths.assets_root else "（缺失）"
    if paths.assets_root is not None:
        assets_label += "  [版本隔离]" if paths.assets_isolated else "  [共享 assets]"
    print(f"assets:     {assets_label}")
    print(f"index:      {paths.index_path if paths.index_path else '（缺失）'}")
    print(f"objects:    {paths.objects_dir if paths.objects_dir else '（缺失）'}")
    print(f"out:        {Path(args.out).expanduser()}")
    # §3.4 原版来源不读/不拷 .png.mcmeta、不生成 Animated.json（动画参数走全局 ConfigPack）
    print("animated:   原版来源，跳过 Animated.json 生成（不读/不拷 .mcmeta）")
    if args.dry_run:
        print("mode:       dry-run（不写盘）")

    if paths.jar is None:
        print(f"ERROR: 找不到 jar：{paths.version_dir / (args.version + '.jar')}")
        return EXIT_BAD_ROOT

    out_root = Path(args.out).expanduser()
    warnings = WarningLog()

    textures_stats: Stats | None = None
    sounds_stats: Stats | None = None

    # TODO: --only sounds 时跳过 jar 解析（性能优化，框架版可先全走）
    #       这里已经不需要打开 jar 了（下面那个 if 挡住了），但 main() 开头仍会
    #       做 jar 存在性校验。若希望 --only sounds 在缺 jar 时也能跑，
    #       把上面的 "if paths.jar is None" 判断挪进下面的 if 里。

    if args.only != "sounds":
        textures_stats = extract_textures_from_jar(
            paths.jar, out_root, force=args.force, dry_run=args.dry_run, warnings=warnings)

    if args.only != "textures":
        if paths.index_path is None or paths.objects_dir is None:
            warnings.add("asset index", "没有可用的 asset index 或 objects 目录，跳过音效")
            sounds_stats = Stats()
        else:
            sounds_stats = extract_sounds_from_assets(
                paths.index_path, paths.objects_dir, out_root,
                force=args.force, dry_run=args.dry_run, warnings=warnings)

    elapsed = time.perf_counter() - started
    report(textures_stats, sounds_stats, warnings, elapsed, args.dry_run)

    total_matched = ((textures_stats.matched if textures_stats else 0)
                     + (sounds_stats.matched if sounds_stats else 0))
    total_failed = ((textures_stats.failed if textures_stats else 0)
                    + (sounds_stats.failed if sounds_stats else 0))

    if total_matched == 0:
        return EXIT_NOTHING
    if total_failed > 0 or warnings.total > 0:
        return EXIT_PARTIAL
    return EXIT_OK


if __name__ == "__main__":
    sys.exit(main())
