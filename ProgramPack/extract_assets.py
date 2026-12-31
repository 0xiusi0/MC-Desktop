#!/usr/bin/env python3
# Designed & Programmed By Theseus_Xiusi
"""extract_assets.py — 从 Minecraft 客户端/资源包提取方块/粒子贴图与音效（框架版）。

用法（原版客户端）：
    python extract_assets.py --mc-root "D:\\.minecraft" ^
        --version "26.3-Fabric 0.19.5" --out Package/TexturePack/Default/assets --dry-run

输出目录（相对 assets 根目录 / 材质包 assets 根目录）：
    minecraft/Texture/Blocks/       方块贴图（平铺）
    minecraft/Texture/Particles/    粒子贴图（平铺）
    minecraft/Texture/UI/           textures/gui（保留子目录）
    minecraft/Texture/{Font,Items,Entities,Environment,Misc,Map,Painting,MobEffect,
                       Trims,Colormap,Effect,Palettes}/  其他贴图（保留子目录）
    minecraft/UI/{Atlases,Font,Lang,Texts}/              UI 数据文件（保留相对路径）
    minecraft/Sound/                                    音效与 sounds.json

用法（资源包 zip 或解压目录，只提贴图及游戏资源）：
    python extract_assets.py --pack "Soartex Forever.zip" ^
        --out "Package/TexturePack/Soartex Forever" --dry-run
    --out 在 --pack 模式下是材质包根目录（贴图写 <out>/assets/minecraft/Texture/…，
    Animated.json 写 <out>/Animated.json）；缺省按包名取：<包所在目录>/Package/TexturePack/<包名>。
    材质包模式还会把 *.png.mcmeta 平铺拷到贴图目录，并读带动画的 mcmeta 生成 Animated.json，
    并按包内 blockstates → models → textures 把子目录/旧名贴图按 <方块id>.png 复制一份
    （解决 block/leaves/big_oak.png 这类贴图被子目录跳过、渲染端回退到原版的问题；
    别名来源贴图带动画时也会带上其 .mcmeta 并写入 Animated.json，供拼合模型等按贴图取帧），
    还会把旧版 entity/bed/<颜色>.png 图集转换成 1.21.9 的扁平 block/<颜色>_bed_*.png；
    原版模式（--mc-root）不读/不拷 .mcmeta、不生成 Animated.json、不生成别名、不做床转换。

数据来源（Minecraft 26.3 正式版的目录约定）：
  * 贴图：versions/<version>/<version>.jar 里的
          assets/minecraft/textures/{block,particle}/*.png
  * 音效：assets 散列存储 —— assets/indexes/<id>.json 把逻辑路径映射到 sha1，
          真实内容在 assets/objects/<hash[:2]>/<hash>。jar 里没有音效，不要去 jar 里找。

提取内容：
  * 方块/粒子贴图：textures/block、textures/particle、textures/blocks（平铺，保持旧布局）
  * 其他游戏资源贴图：GUI、字体、物品、实体、环境、杂项、地图、画、药水效果、
    盔甲纹饰、调色板、生物群系色图等，保留来源子目录
  * UI 数据资源：assets/minecraft/{font,atlases,texts}/，保留相对路径；
    语言文件只提取 zh_cn.json / en_us.json（jar 内 en_us，其余语言如 zh_cn 来自 asset index 对象），
    输出到 UI/Lang/，且不受 --only textures|sounds 影响
  * legacy_unicode 字体：assets/minecraft/font/glyph_sizes.bin → UI/Font/，
    assets/minecraft/{textures/,}font/unicode_page_*.png → Texture/Font/；
    现代版本 jar 已改用 asset index 的 unifont.zip（unihex），jar 内没有这两项时
    自动从 versions/ 下其它带完整 legacy_unicode 字体的已安装版本 jar 补提
  * 音效：assets index 映射的 sounds 与 sounds.json
shader、advancements 等不在此脚本处理。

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
import zlib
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
OUT_TEXTURE_UI = "minecraft/Texture/UI"
OUT_SOUND_DIR = "minecraft/Sound"
OUT_SOUNDS_JSON = "minecraft/Sound/sounds.json"

# TODO: 提取白名单改为外部 JSON 配置，方便后续继续扩展；
#       现在 JAR_TEXTURE_RULES / EXTRA_TEXTURE_CATEGORY_DIRS / UI_DATA_RULES /
#       SOUND_KEY_PREFIX / SOUNDS_JSON_KEY 是硬编码常量；
#       后续把这几项挪进 extract_assets.rules.json（或 --rules <path>），
#       由 resolve_rules() 读入并校验（前缀必须是 jar/index 内的相对路径，不允许 ".."）。

# jar 内条目前缀 → 输出目录。只有 .png 才会被提（旧版平铺逻辑）。
JAR_TEXTURE_RULES = (
    ("assets/minecraft/textures/block/", OUT_TEXTURE_BLOCKS),
    ("assets/minecraft/textures/particle/", OUT_TEXTURE_PARTICLES),
    ("assets/minecraft/textures/blocks/", OUT_TEXTURE_BLOCKS),   # 1.13 及以前的复数目录
)

# 其他游戏资源贴图：保留来源子目录结构，避免 GUI/实体/纹饰等子目录里的同名贴图互相覆盖。
# 未列出的新分类会落到 minecraft/Texture/Other/<原始分类名>/。
EXTRA_TEXTURE_ROOT_PREFIX = "assets/minecraft/textures/"
EXTRA_TEXTURE_CATEGORY_DIRS = {
    "gui": OUT_TEXTURE_UI,
    "font": "minecraft/Texture/Font",
    "item": "minecraft/Texture/Items",
    "entity": "minecraft/Texture/Entities",
    "environment": "minecraft/Texture/Environment",
    "misc": "minecraft/Texture/Misc",
    "map": "minecraft/Texture/Map",
    "painting": "minecraft/Texture/Painting",
    "mob_effect": "minecraft/Texture/MobEffect",
    "trims": "minecraft/Texture/Trims",
    "colormap": "minecraft/Texture/Colormap",
    "effect": "minecraft/Texture/Effect",
    "palettes": "minecraft/Texture/Palettes",
}
EXTRA_TEXTURE_EXCLUDED_TOP = frozenset({"block", "blocks", "particle"})
EXTRA_TEXTURE_SUFFIXES = (".png", ".mcmeta", ".json", ".tga")

# UI 相关数据文件：原样保留相对目录（font 的 glyph 定义、atlas 映射、texts 文案）。
# lang 单独由 extract_lang_* 处理：原版其余语言文件在 asset index 的散列对象里，不在 jar 内。
UI_DATA_RULES = (
    ("assets/minecraft/atlases/", "minecraft/UI/Atlases"),
    ("assets/minecraft/font/", "minecraft/UI/Font"),
    ("assets/minecraft/texts/", "minecraft/UI/Texts"),
)

# 语言文件：第一版只提取 zh_cn / en_us，输出到与现有包一致的 UI/Lang/。
OUT_LANG_DIR = "minecraft/UI/Lang"
LANG_JAR_PREFIX = "assets/minecraft/lang/"
LANG_INDEX_PREFIX = "minecraft/lang/"
LANG_FILES = frozenset({"zh_cn.json", "en_us.json"})

# 旧版 legacy_unicode 字体：unicode_page_XX.png 图集 + glyph_sizes.bin 字形尺寸表。
# 1.20.2+ 的原版 jar 改用 asset index 里的 unifont.zip（unihex），jar 内不再自带这两项；
# --mc-root 模式在选定版本缺这两项时，会从其它已安装版本 jar 里找一份完整的补提。
LEGACY_UNICODE_SIZES_ENTRY = "assets/minecraft/font/glyph_sizes.bin"
LEGACY_UNICODE_PAGE_PREFIXES = (
    "assets/minecraft/textures/font/",   # 1.13–1.16：贴图目录
    "assets/minecraft/font/",            # 旧布局兜底
)
LEGACY_UNICODE_PAGE_FILENAME_PREFIX = "unicode_page_"
OUT_FONT_TEXTURE_DIR = "minecraft/Texture/Font"
OUT_FONT_DATA_DIR = "minecraft/UI/Font"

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


# ------------------------------------------------------ 其他游戏/UI 资源 ----

def match_extra_texture_rule(entry: str) -> tuple[str, str] | None:
    """匹配 block/particle 之外的贴图，返回 (输出相对目录, 保留子目录的相对路径)。"""
    if match_legacy_unicode_rule(entry) is not None:
        return None       # legacy_unicode 字体由专门的提取步骤处理
    if not entry.startswith(EXTRA_TEXTURE_ROOT_PREFIX):
        return None
    rel = entry[len(EXTRA_TEXTURE_ROOT_PREFIX):]
    if not rel or rel.endswith("/"):
        return None
    parts = rel.split("/")
    if len(parts) < 2:
        return None
    top = parts[0].lower()
    if top in EXTRA_TEXTURE_EXCLUDED_TOP:
        return None
    name = parts[-1]
    if not name.lower().endswith(EXTRA_TEXTURE_SUFFIXES):
        return None
    out_dir = EXTRA_TEXTURE_CATEGORY_DIRS.get(top, f"minecraft/Texture/Other/{top}")
    return out_dir, "/".join(parts[1:])


def match_legacy_unicode_rule(entry: str) -> tuple[str, str] | None:
    """匹配 legacy_unicode 字体文件，返回 (输出相对目录, 输出文件名)。"""
    if entry == LEGACY_UNICODE_SIZES_ENTRY:
        return OUT_FONT_DATA_DIR, "glyph_sizes.bin"
    for prefix in LEGACY_UNICODE_PAGE_PREFIXES:
        if not entry.startswith(prefix):
            continue
        name = entry[len(prefix):]
        low = name.lower()
        if ("/" not in name and low.startswith(LEGACY_UNICODE_PAGE_FILENAME_PREFIX)
                and low.endswith(".png")):
            return OUT_FONT_TEXTURE_DIR, name
    return None


def match_ui_data_rule(entry: str) -> tuple[str, str] | None:
    """匹配 UI 相关数据文件，返回 (输出相对目录, 保留子目录的相对路径)。"""
    if entry.endswith("/"):
        return None
    if match_legacy_unicode_rule(entry) is not None:
        return None       # legacy_unicode 字体由专门的提取步骤处理
    for prefix, out_dir in UI_DATA_RULES:
        if entry.startswith(prefix):
            rel = entry[len(prefix):]
            if rel:
                return out_dir, rel
    return None


def _extract_preserved_from_source(
    archive_path: Path,
    out_root: Path,
    match_rule,
    *,
    force: bool,
    dry_run: bool,
    warnings: WarningLog,
    kind: str,
    warn_unsafe: str,
) -> Stats:
    """按规则保留相对子目录提取文件；jar 与资源包共用。"""
    stats = Stats()
    try:
        source = SourceArchive(archive_path)
    except (OSError, zipfile.BadZipFile) as exc:
        warnings.add(kind, f"无法打开 {archive_path}: {exc}")
        stats.failed += 1
        return stats

    with source:
        for name in source.names():
            rule = match_rule(name)
            if rule is None:
                continue
            out_dir, rel_path = rule
            stats.matched += 1

            target = safe_join(out_root, out_dir, rel_path)
            if target is None:
                stats.failed += 1
                warnings.add(warn_unsafe, name)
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


def extract_extra_textures_from_source(archive_path: Path, out_root: Path, *,
                                       force: bool, dry_run: bool, warnings: WarningLog,
                                       kind: str = "jar") -> Stats:
    """提取 UI/字体/物品/实体等其余游戏贴图，保留分类与子目录。"""
    return _extract_preserved_from_source(
        archive_path, out_root, match_extra_texture_rule,
        force=force, dry_run=dry_run, warnings=warnings, kind=kind,
        warn_unsafe="unsafe extra texture path")


def extract_ui_data_from_source(archive_path: Path, out_root: Path, *,
                               force: bool, dry_run: bool, warnings: WarningLog,
                               kind: str = "jar") -> Stats:
    """提取 font/atlases/texts 等 UI 数据资源，保留相对路径。"""
    return _extract_preserved_from_source(
        archive_path, out_root, match_ui_data_rule,
        force=force, dry_run=dry_run, warnings=warnings, kind=kind,
        warn_unsafe="unsafe ui data path")


def match_lang_rule(entry: str) -> tuple[str, str] | None:
    """匹配 jar/材质包内允许的第一版语言文件（zh_cn / en_us）。"""
    if entry.endswith("/") or not entry.startswith(LANG_JAR_PREFIX):
        return None
    rel = entry[len(LANG_JAR_PREFIX):]
    if rel.lower() not in LANG_FILES:
        return None
    return OUT_LANG_DIR, rel


def extract_lang_from_source(archive_path: Path, out_root: Path, *,
                             force: bool, dry_run: bool, warnings: WarningLog,
                             kind: str = "jar") -> Stats:
    """从 jar 或材质包提取 zh_cn/en_us 语言文件。"""
    return _extract_preserved_from_source(
        archive_path, out_root, match_lang_rule,
        force=force, dry_run=dry_run, warnings=warnings, kind=kind,
        warn_unsafe="unsafe lang path")


def extract_lang_from_assets(index_path: Path, objects_dir: Path, out_root: Path, *,
                             force: bool, dry_run: bool, warnings: WarningLog) -> Stats:
    """按 asset index 从 objects/<hash[:2]>/<hash> 提取 zh_cn/en_us 到 UI/Lang/。"""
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
        if not key.startswith(LANG_INDEX_PREFIX) or not key.lower().endswith(".json"):
            continue
        name = key[len(LANG_INDEX_PREFIX):]
        if name.lower() not in LANG_FILES:
            continue

        stats.matched += 1
        _extract_one_object(entry, key, f"{OUT_LANG_DIR}/{name}", objects_dir, out_root,
                            stats, force=force, dry_run=dry_run, warnings=warnings,
                            warn_unsafe="unsafe lang path")
    return stats


def merge_stats(*stats_list: Stats) -> Stats:
    merged = Stats()
    for stats in stats_list:
        if stats is None:
            continue
        merged.matched += stats.matched
        merged.written += stats.written
        merged.skipped += stats.skipped
        merged.failed += stats.failed
        merged.nested += stats.nested
    return merged


def _count_legacy_unicode_entries(names: list[str]) -> tuple[bool, int]:
    has_sizes = False
    pages = 0
    for name in names:
        rule = match_legacy_unicode_rule(name)
        if rule is None:
            continue
        if rule[1].lower() == "glyph_sizes.bin":
            has_sizes = True
        else:
            pages += 1
    return has_sizes, pages


def find_legacy_unicode_source(mc_root: Path, preferred_jar: Path | None) -> Path | None:
    """找带完整 legacy_unicode 字体的 jar：优先选定版本，其次其它已安装版本（页数最多）。"""
    def probe(jar: Path) -> tuple[bool, int]:
        try:
            with zipfile.ZipFile(jar) as archive:
                return _count_legacy_unicode_entries(archive.namelist())
        except (OSError, zipfile.BadZipFile):
            return False, 0

    if preferred_jar is not None:
        has_sizes, pages = probe(preferred_jar)
        if has_sizes and pages > 0:
            return preferred_jar

    best: Path | None = None
    best_pages = 0
    versions_dir = mc_root / "versions"
    if versions_dir.is_dir():
        try:
            entries = sorted(p for p in versions_dir.iterdir() if p.is_dir())
        except OSError:
            entries = []
        for entry in entries:
            jar = entry / f"{entry.name}.jar"
            if not jar.is_file() or (preferred_jar is not None and jar == preferred_jar):
                continue
            has_sizes, pages = probe(jar)
            if has_sizes and pages > best_pages:
                best = jar
                best_pages = pages
    return best


def extract_legacy_unicode_from_source(archive_path: Path, out_root: Path, *,
                                       force: bool, dry_run: bool, warnings: WarningLog,
                                       kind: str = "jar") -> Stats:
    """提取 legacy_unicode 字体：UI/Font/glyph_sizes.bin + Texture/Font/unicode_page_*.png。"""
    return _extract_preserved_from_source(
        archive_path, out_root, match_legacy_unicode_rule,
        force=force, dry_run=dry_run, warnings=warnings, kind=kind,
        warn_unsafe="unsafe legacy unicode path")


def extract_legacy_unicode_from_mc(mc_root: Path, preferred_jar: Path | None,
                                   out_root: Path, *, force: bool, dry_run: bool,
                                   warnings: WarningLog) -> Stats:
    """从选定版本 jar（没有就找其它已安装版本 jar）提取 legacy_unicode 字体。"""
    jar = find_legacy_unicode_source(mc_root, preferred_jar)
    if jar is None:
        return Stats()
    print(f"[legacy-uni] source: {jar}")
    return extract_legacy_unicode_from_source(
        jar, out_root, force=force, dry_run=dry_run, warnings=warnings, kind="jar")


# ---------------------------------------------------------------- 方块贴图别名 ----
# 资源包里不少方块贴图放在子目录（如 block/leaves/big_oak.png）或沿用旧文件名，
# 平铺提取装不下会跳过；渲染端是按 <方块id>.png 找图的，缺了会静默回退到 Default。
# 这里解析资源包自己的 blockstates → models → textures，把解析出的贴图按
# <方块id>.png 再复制一份，填上这个缺口（不写死任何别名表）。

TEXTURE_BLOCK_PREFIXES = tuple(
    prefix for prefix, out_dir in JAR_TEXTURE_RULES if out_dir == OUT_TEXTURE_BLOCKS)

# 多面模型挑"2D 正视图"贴图的键优先级：正面 > all/side > 顶面/底面 > 其它；
# 树叶的 top/round/cross 会先取 top，方块柱的 end/side 会先取 side。
ALIAS_TEXTURE_KEY_PREFERENCE = (
    "front", "north", "all", "side", "south", "east", "west",
    "top", "up", "bottom", "down", "end",
    "texture", "torch", "cross", "frame", "window",
)

# 渲染端对这些方块有专门解析（台阶/楼梯/墙走结构材质回退，门/床走专用贴图），
# 生成 <方块id>.png 也到不了它们，跳过以免往输出目录里塞用不上的副本。
ALIAS_SKIP_SUFFIXES = ("_slab", "_stairs", "_wall", "_door", "_bed")


@dataclass
class AliasStats:
    blockstates: int = 0      # 扫描到的 blockstate 文件数
    matched: int = 0          # 解析出可用贴图的方块数（含复用包内扁平后缀贴图的）
    written: int = 0
    skipped: int = 0          # 目标已存在且没给 --force
    failed: int = 0           # 读/写失败
    unresolved: int = 0       # 解析不出贴图（模型缺失 / 来源贴图缺失）
    from_nested: int = 0      # 来源贴图在子目录里（原本会被嵌套跳过）
    from_flat: int = 0        # 来源是包内其它扁平贴图（含 <id>_front/_side/_top）
    mcmeta_written: int = 0   # 随别名一并复制的 .png.mcmeta 数
    mcmeta_skipped: int = 0   # 目标 mcmeta 已存在且没给 --force
    # 输出贴图名（裸名）→ 归档内源 png 条目：供 build_animated_json 追认别名贴图的动画
    sources: dict[str, str] = field(default_factory=dict)


def _blockstate_model_ids(blockstate: dict) -> list[str]:
    """从 blockstate JSON 里按出现顺序收集所有引用的模型 id。"""
    models: list[str] = []

    def add_apply(value) -> None:
        if isinstance(value, dict):
            model = value.get("model")
            if isinstance(model, str) and model:
                models.append(model)
        elif isinstance(value, list):
            for item in value:
                add_apply(item)

    variants = blockstate.get("variants")
    if isinstance(variants, dict):
        for value in variants.values():
            add_apply(value)

    multipart = blockstate.get("multipart")
    if isinstance(multipart, list):
        for part in multipart:
            if isinstance(part, dict):
                add_apply(part.get("apply"))

    return models


class _ModelTextureResolver:
    """读资源包 models/*.json 并沿 parent 链合并 textures（child 覆盖 parent）。"""

    def __init__(self, source: SourceArchive, names: set[str]) -> None:
        self._source = source
        self._names = names
        self._cache: dict[str, dict[str, str]] = {}

    def textures(self, model_id: str, depth: int = 0) -> dict[str, str]:
        cached = self._cache.get(model_id)
        if cached is not None:
            return cached
        if depth > 8:
            return {}

        entry_name = f"assets/minecraft/models/{model_id}.json"
        model = None
        if entry_name in self._names:
            try:
                model = json.loads(self._source.read(entry_name).decode("utf-8-sig"))
            except (OSError, ValueError, zipfile.BadZipFile, RuntimeError):
                model = None

        merged: dict[str, str] = {}
        if isinstance(model, dict):
            parent = model.get("parent")
            if isinstance(parent, str) and parent:
                merged.update(self.textures(parent, depth + 1))
            textures = model.get("textures")
            if isinstance(textures, dict):
                for key, value in textures.items():
                    if isinstance(value, str):
                        merged[key] = value

        self._cache[model_id] = merged
        return merged


def _deref_texture_var(textures: dict[str, str], value: str) -> str | None:
    """解开 "#name" 纹理变量引用，最多 8 层。"""
    current = value
    for _ in range(8):
        if not isinstance(current, str):
            return None
        if not current.startswith("#"):
            return current
        current = textures.get(current[1:])
    return None


def _pick_block_texture_value(textures: dict[str, str]) -> str | None:
    """按 ALIAS_TEXTURE_KEY_PREFERENCE 取模型的一张代表贴图；particle 只作最后兜底。"""
    for key in ALIAS_TEXTURE_KEY_PREFERENCE:
        value = textures.get(key)
        if isinstance(value, str):
            resolved = _deref_texture_var(textures, value)
            if resolved:
                return resolved

    for key, value in textures.items():
        if key == "particle" or key in ALIAS_TEXTURE_KEY_PREFERENCE:
            continue
        if isinstance(value, str):
            resolved = _deref_texture_var(textures, value)
            if resolved:
                return resolved

    value = textures.get("particle")
    if isinstance(value, str):
        return _deref_texture_var(textures, value)
    return None


def _normalize_texture_ref(ref: str) -> str | None:
    """把模型里写的贴图引用规整成 textures/block 下的相对路径（不含扩展名）。"""
    if not isinstance(ref, str):
        return None
    value = ref.strip()
    if not value or value.startswith("#"):
        return None
    if value.startswith("minecraft:"):
        value = value[len("minecraft:"):]
    elif ":" in value:
        return None   # 其他命名空间不处理
    if value.lower().endswith(".png"):
        value = value[:-4]
    if value.startswith("textures/"):
        value = value[len("textures/"):]
    if value.startswith("block/"):
        value = value[len("block/"):]
    elif value.startswith("blocks/"):
        value = value[len("blocks/"):]
    return value or None


def _find_block_texture_entry(names: set[str], texture_ref: str) -> str | None:
    for prefix in TEXTURE_BLOCK_PREFIXES:
        candidate = prefix + texture_ref + ".png"
        if candidate in names:
            return candidate
    return None


def extract_block_aliases_from_pack(pack: Path, out_root: Path, *, force: bool,
                                    dry_run: bool, warnings: WarningLog) -> AliasStats:
    """按资源包自己的 blockstates → models → textures 生成 <方块id>.png 别名。

    * 包内已有扁平 <方块id>.png → 不动（平铺提取已经处理）；
    * 包内有 <方块id>_front/_side/_top → 复制该面（与渲染端 suffix 回退结果一致）；
    * 台阶/楼梯/墙/门/床跳过（渲染端有专用解析）；
    * 其余按模型纹理挑一张（见 ALIAS_TEXTURE_KEY_PREFERENCE）写到
      <out_root>/minecraft/Texture/Blocks/<方块id>.png。
    """
    stats = AliasStats()

    try:
        source = SourceArchive(pack)
    except (OSError, zipfile.BadZipFile) as exc:
        warnings.add("pack", f"无法打开 {pack}: {exc}")
        stats.failed += 1
        return stats

    with source:
        names = set(source.names())

        flat_entries: dict[str, str] = {}
        for name in names:
            for prefix in TEXTURE_BLOCK_PREFIXES:
                if name.startswith(prefix) and name.lower().endswith(".png"):
                    basename = name[len(prefix):]
                    if "/" not in basename:
                        flat_entries[basename[:-4].lower()] = name
                    break

        blockstate_prefix = "assets/minecraft/blockstates/"
        blockstates = sorted(
            name[len(blockstate_prefix):-len(".json")]
            for name in names
            if name.startswith(blockstate_prefix) and name.lower().endswith(".json")
            and "/" not in name[len(blockstate_prefix):-len(".json")])
        stats.blockstates = len(blockstates)
        if not blockstates:
            return stats

        resolver = _ModelTextureResolver(source, names)

        for block in blockstates:
            if not block:
                continue
            lower = block.lower()
            if lower in flat_entries or lower.endswith(ALIAS_SKIP_SUFFIXES):
                continue

            source_entry: str | None = None
            from_flat = False

            # 渲染端会优先用 <id>_front/_side/_top 这些面后缀贴图，复制同一张保持一致
            for suffix in ("_front", "_side", "_top"):
                suffix_entry = flat_entries.get(lower + suffix)
                if suffix_entry:
                    source_entry = suffix_entry
                    from_flat = True
                    break

            if source_entry is None:
                try:
                    blockstate = json.loads(
                        source.read(blockstate_prefix + block + ".json").decode("utf-8-sig"))
                except (OSError, ValueError, zipfile.BadZipFile, RuntimeError):
                    blockstate = None

                if isinstance(blockstate, dict):
                    for model_id in _blockstate_model_ids(blockstate):
                        value = _pick_block_texture_value(resolver.textures(model_id))
                        if not value:
                            continue
                        texture_ref = _normalize_texture_ref(value)
                        if not texture_ref:
                            continue
                        entry = _find_block_texture_entry(names, texture_ref)
                        if entry is None:
                            continue
                        source_entry = entry
                        from_flat = "/" not in texture_ref
                        break

            if source_entry is None:
                stats.unresolved += 1
                continue

            target = safe_join(out_root, OUT_TEXTURE_BLOCKS, f"{block}.png")
            if target is None:
                stats.failed += 1
                warnings.add("unsafe alias path", block)
                continue

            stats.matched += 1
            if from_flat:
                stats.from_flat += 1
            else:
                stats.from_nested += 1
            # 输出贴图名 → 归档内源 png：build_animated_json 据此把源贴图的 mcmeta 纳入动画
            stats.sources[block] = source_entry

            if force or not target.exists():
                if dry_run:
                    stats.written += 1
                else:
                    try:
                        data = source.read(source_entry)
                    except (OSError, zipfile.BadZipFile, RuntimeError) as exc:
                        stats.failed += 1
                        warnings.add("read archive entry", f"{source_entry}: {exc}")
                    else:
                        if write_bytes_atomic(target, data):
                            stats.written += 1
                        else:
                            stats.failed += 1
                            warnings.add("write failed", str(target))
            else:
                stats.skipped += 1

            # 别名来源贴图带动画（如 utility/beacon_frame.png.mcmeta）时把 mcmeta 一并带过来
            mcmeta_entry = source_entry + ".mcmeta"
            if mcmeta_entry in names:
                mcmeta_target = safe_join(out_root, OUT_TEXTURE_BLOCKS, f"{block}.png.mcmeta")
                if mcmeta_target is None:
                    stats.failed += 1
                    warnings.add("unsafe alias mcmeta path", block)
                elif mcmeta_target.exists() and not force:
                    stats.mcmeta_skipped += 1
                elif dry_run:
                    stats.mcmeta_written += 1
                else:
                    try:
                        meta = source.read(mcmeta_entry)
                    except (OSError, zipfile.BadZipFile, RuntimeError) as exc:
                        stats.failed += 1
                        warnings.add("read archive entry", f"{mcmeta_entry}: {exc}")
                    else:
                        if write_bytes_atomic(mcmeta_target, meta):
                            stats.mcmeta_written += 1
                        else:
                            stats.failed += 1
                            warnings.add("write failed", str(mcmeta_target))

    return stats


def format_alias_line(stats: AliasStats, dry_run: bool) -> str:
    label = "[aliases]".ljust(11)
    line = (f"{label} matched={stats.matched:<5} written={stats.written:<5} "
            f"skipped={stats.skipped:<5} unresolved={stats.unresolved:<5} "
            f"mcmeta={stats.mcmeta_written:<3} "
            f"(blockstates={stats.blockstates} nested={stats.from_nested} flat={stats.from_flat})")
    return line + ("  (dry-run)" if dry_run else "")


# ---------------------------------------------------------------- 旧版床贴图转换 ----
# 1.21.9 把床贴图从旧版 64×64 的 entity/bed/<颜色>.png 图集改成了扁平 block/<颜色>_bed_*.png。
# 旧资源包只有旧图集，渲染端找新版 id 找不到就回退到 Default（看起来像原版床）。
# 这里按旧图集布局裁切/拼出 7 张/色 + 2 张通用贴图（布局经 1.20.1 图集 ↔ 1.21.9 原版贴图核对，
# 对标准分辨率图集可逐像素还原）。纯标准库实现（自带最小 PNG 编解码），不依赖 Pillow。

BED_COLORS = (
    "white", "orange", "magenta", "light_blue", "yellow", "lime", "pink", "gray",
    "light_gray", "cyan", "purple", "blue", "brown", "green", "red", "black",
)

# 16×16 整图目标：((源 x, y, w, h) 以 64×64 图集为基准, 变换)
BED_FULL_RECIPES = {
    "bed_head_up": ((6, 6, 16, 16), "id"),
    "bed_foot_up": ((6, 28, 16, 16), "id"),
    "bed_down": ((28, 6, 16, 16), "rot180"),
}

# 侧视目标（上半 6 行是床体侧面，下面 3 行是床腿拼块；行 0..6 透明）
BED_SIDE_RECIPES = {
    "bed_head_east": {
        "body": ((22, 6, 6, 16), "rot270"),
        "legs": ((7, 56, 0, 3, 3, "flipx"), (10, 59, 3, 3, 3, "id"), (13, 50, 3, 3, 3, "id")),
    },
    "bed_foot_east": {
        "body": ((22, 28, 6, 16), "rot270"),
        "legs": ((0, 53, 3, 3, 3, "id"), (3, 56, 3, 3, 3, "id"), (6, 56, 0, 3, 3, "rot270")),
    },
    "bed_head_west": {
        "body": ((0, 6, 6, 16), "rot90"),
        "legs": ((0, 53, 3, 3, 3, "id"), (3, 56, 3, 3, 3, "id"), (6, 56, 0, 3, 3, "rot90")),
    },
    "bed_foot_west": {
        "body": ((0, 28, 6, 16), "rot90"),
        "legs": ((7, 56, 0, 3, 3, "id"), (10, 59, 3, 3, 3, "id"), (13, 50, 3, 3, 3, "id")),
    },
    "bed_foot_south": {
        "body": ((22, 22, 16, 6), "flipy"),
        "legs": ((0, 53, 3, 3, 3, "id"), (3, 56, 3, 3, 3, "id"),
                 (10, 59, 3, 3, 3, "id"), (13, 50, 3, 3, 3, "id")),
    },
    "bed_head_north": {
        "body": ((6, 0, 16, 6), "rot180"),
        "legs": ((0, 53, 3, 3, 3, "id"), (3, 56, 3, 3, 3, "id"),
                 (10, 59, 3, 3, 3, "id"), (13, 50, 3, 3, 3, "id")),
    },
}

BED_PER_COLOR_SIDES = ("bed_head_east", "bed_foot_east", "bed_head_west",
                       "bed_foot_west", "bed_foot_south")


@dataclass
class BedStats:
    sheets: int = 0        # 识别到的旧版床图集数（颜色数）
    written: int = 0
    skipped: int = 0       # 目标已存在且没 --force，或包内已有新版同名贴图
    failed: int = 0


# ---------- 最小 PNG 编解码（标准库：zlib + 结构解析） ----------

def _unfilter_scanlines(raw: bytes, stride: int, height: int, bpp: int) -> bytearray | None:
    rows = bytearray(stride * height)
    previous = bytearray(stride)
    pos = 0
    for y in range(height):
        if pos >= len(raw):
            return None
        ftype = raw[pos]
        pos += 1
        if pos + stride > len(raw):
            return None
        line = bytearray(raw[pos:pos + stride])
        pos += stride

        if ftype == 1:      # Sub
            for i in range(bpp, stride):
                line[i] = (line[i] + line[i - bpp]) & 0xFF
        elif ftype == 2:    # Up
            for i in range(stride):
                line[i] = (line[i] + previous[i]) & 0xFF
        elif ftype == 3:    # Average
            for i in range(stride):
                left = line[i - bpp] if i >= bpp else 0
                line[i] = (line[i] + ((left + previous[i]) >> 1)) & 0xFF
        elif ftype == 4:    # Paeth
            for i in range(stride):
                a = line[i - bpp] if i >= bpp else 0
                b = previous[i]
                c = previous[i - bpp] if i >= bpp else 0
                p = a + b - c
                pa = abs(p - a)
                pb = abs(p - b)
                pc = abs(p - c)
                if pa <= pb and pa <= pc:
                    predictor = a
                elif pb <= pc:
                    predictor = b
                else:
                    predictor = c
                line[i] = (line[i] + predictor) & 0xFF
        elif ftype != 0:
            return None

        rows[y * stride:(y + 1) * stride] = line
        previous = line
    return rows


def decode_png_rgba(data: bytes) -> tuple[int, int, bytearray] | None:
    """解码 8 位、非隔行的 PNG 成 (宽, 高, RGBA 像素字节)；不支持的格式返回 None。"""
    if len(data) < 33 or data[:8] != PNG_SIGNATURE:
        return None

    pos = 8
    width = height = 0
    bit_depth = color_type = interlace = 0
    palette = b""
    transparency = b""
    idat = bytearray()

    while pos + 8 <= len(data):
        length = int.from_bytes(data[pos:pos + 4], "big")
        chunk_type = data[pos + 4:pos + 8]
        start = pos + 8
        end = start + length
        if end + 4 > len(data):
            return None
        chunk = data[start:end]
        pos = end + 4

        if chunk_type == b"IHDR":
            if len(chunk) < 13:
                return None
            width = int.from_bytes(chunk[0:4], "big")
            height = int.from_bytes(chunk[4:8], "big")
            bit_depth = chunk[8]
            color_type = chunk[9]
            interlace = chunk[12]
        elif chunk_type == b"PLTE":
            palette = chunk
        elif chunk_type == b"tRNS":
            transparency = chunk
        elif chunk_type == b"IDAT":
            idat.extend(chunk)
        elif chunk_type == b"IEND":
            break

    channels = {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}.get(color_type)
    if (channels is None or bit_depth != 8 or interlace != 0 or
            width <= 0 or height <= 0):
        return None

    try:
        raw = zlib.decompress(bytes(idat))
    except zlib.error:
        return None

    stride = width * channels
    rows = _unfilter_scanlines(raw, stride, height, channels)
    if rows is None:
        return None

    out = bytearray(width * height * 4)
    if color_type == 6:       # RGBA
        out[:] = rows
    elif color_type == 2:     # RGB
        for i in range(width * height):
            src = i * 3
            dst = i * 4
            out[dst:dst + 3] = rows[src:src + 3]
            out[dst + 3] = 255
    elif color_type == 0:     # 灰度
        for i in range(width * height):
            v = rows[i]
            dst = i * 4
            out[dst] = out[dst + 1] = out[dst + 2] = v
            out[dst + 3] = 255
    elif color_type == 4:     # 灰度 + alpha
        for i in range(width * height):
            v = rows[i * 2]
            dst = i * 4
            out[dst] = out[dst + 1] = out[dst + 2] = v
            out[dst + 3] = rows[i * 2 + 1]
    else:                     # 索引色
        for i in range(width * height):
            index = rows[i]
            src = index * 3
            dst = i * 4
            if src + 3 > len(palette):
                return None
            out[dst:dst + 3] = palette[src:src + 3]
            out[dst + 3] = transparency[index] if index < len(transparency) else 255

    return width, height, out


def encode_png_rgba(width: int, height: int, pixels: bytes | bytearray) -> bytes:
    """把 RGBA 像素编成 8 位 PNG（filter 0，无隔行）。"""
    stride = width * 4
    raw = bytearray((stride + 1) * height)
    for y in range(height):
        raw[y * (stride + 1)] = 0
        raw[y * (stride + 1) + 1:(y + 1) * (stride + 1)] = pixels[y * stride:(y + 1) * stride]

    def chunk(kind: bytes, payload: bytes) -> bytes:
        crc = zlib.crc32(kind + payload) & 0xFFFFFFFF
        return (len(payload).to_bytes(4, "big") + kind + payload +
                crc.to_bytes(4, "big"))

    header = (width.to_bytes(4, "big") + height.to_bytes(4, "big") +
              bytes((8, 6, 0, 0, 0)))
    return (PNG_SIGNATURE + chunk(b"IHDR", header) +
            chunk(b"IDAT", zlib.compress(bytes(raw), 6)) + chunk(b"IEND", b""))


# ---------- RGBA 裁切 / 变换 / 拼合 ----------

def _crop_rgba(image, x: int, y: int, w: int, h: int):
    width, height, pixels = image
    out = bytearray(w * h * 4)
    for row in range(h):
        sy = y + row
        if sy < 0 or sy >= height:
            continue
        start = (sy * width + x) * 4
        out[row * w * 4:(row + 1) * w * 4] = pixels[start:start + w * 4]
    return w, h, out


def _transform_rgba(image, op: str):
    width, height, pixels = image
    if op == "id":
        return image

    if op in ("rot90", "rot270"):
        out_w, out_h = height, width
    else:
        out_w, out_h = width, height

    out = bytearray(out_w * out_h * 4)
    for oy in range(out_h):
        for ox in range(out_w):
            if op == "flipx":
                sx, sy = width - 1 - ox, oy
            elif op == "flipy":
                sx, sy = ox, height - 1 - oy
            elif op == "rot180":
                sx, sy = width - 1 - ox, height - 1 - oy
            elif op == "rot90":      # 逆时针 90°（np.rot90 k=1）
                sx, sy = width - 1 - oy, ox
            elif op == "rot270":     # 顺时针 90°（np.rot90 k=3）
                sx, sy = oy, height - 1 - ox
            else:
                return image
            src = (sy * width + sx) * 4
            dst = (oy * out_w + ox) * 4
            out[dst:dst + 4] = pixels[src:src + 4]
    return out_w, out_h, out


def _blit_rgba(destination, source, dst_x: int, dst_y: int) -> None:
    dst_w, dst_h, dst_px = destination
    src_w, src_h, src_px = source
    for y in range(src_h):
        ty = dst_y + y
        if ty < 0 or ty >= dst_h:
            continue
        for x in range(src_w):
            tx = dst_x + x
            if tx < 0 or tx >= dst_w:
                continue
            src = (y * src_w + x) * 4
            dst = (ty * dst_w + tx) * 4
            dst_px[dst:dst + 4] = src_px[src:src + 4]


def _render_bed_texture(atlas, scale: int, *, full_recipe=None, side_recipe=None):
    """把旧版 64×64 基准图集按配方渲染成 16×16 逻辑尺寸的贴图（按 scale 保持高清）。"""
    if full_recipe is not None:
        (x, y, w, h), op = full_recipe
        return _transform_rgba(
            _crop_rgba(atlas, x * scale, y * scale, w * scale, h * scale), op)

    canvas = (16 * scale, 16 * scale, bytearray(16 * scale * 16 * scale * 4))
    (bx, by, bw, bh), body_op = side_recipe["body"]
    body = _transform_rgba(
        _crop_rgba(atlas, bx * scale, by * scale, bw * scale, bh * scale), body_op)
    _blit_rgba(canvas, body, 0, 7 * scale)

    for dst_x, x, y, w, h, op in side_recipe["legs"]:
        leg = _transform_rgba(
            _crop_rgba(atlas, x * scale, y * scale, w * scale, h * scale), op)
        _blit_rgba(canvas, leg, dst_x * scale, 13 * scale)
    return canvas


def _has_flat_block_texture(names: set[str], texture_name: str) -> bool:
    for prefix in TEXTURE_BLOCK_PREFIXES:
        if prefix + texture_name + ".png" in names:
            return True
    return False


def extract_legacy_bed_textures_from_pack(pack: Path, out_root: Path, *, force: bool,
                                          dry_run: bool, warnings: WarningLog) -> BedStats:
    """把旧版 entity/bed/<颜色>.png 图集转换为 1.21.9 的扁平床贴图。

    仅处理包里还没有同名的现代贴图（有就跳过）；输出 <out_root>/minecraft/Texture/Blocks/。
    """
    stats = BedStats()

    try:
        source = SourceArchive(pack)
    except (OSError, zipfile.BadZipFile) as exc:
        warnings.add("pack", f"无法打开 {pack}: {exc}")
        stats.failed += 1
        return stats

    with source:
        names = set(source.names())
        entity_prefix = "assets/minecraft/textures/entity/bed/"
        sheets: dict[str, str] = {}
        for name in names:
            if not name.startswith(entity_prefix) or not name.lower().endswith(".png"):
                continue
            stem = name[len(entity_prefix):-4]
            if "/" in stem:
                continue
            color = stem.lower()
            if color in BED_COLORS:
                sheets[color] = name

        stats.sheets = len(sheets)
        if not sheets:
            return stats

        decoded: dict[str, tuple] = {}
        unsupported: set[str] = set()

        def get_atlas(color: str):
            if color in decoded:
                return decoded[color]
            if color in unsupported or color not in sheets:
                return None
            try:
                raw = source.read(sheets[color])
            except (OSError, zipfile.BadZipFile, RuntimeError) as exc:
                warnings.add("bed atlas", f"{sheets[color]}: {exc}")
                unsupported.add(color)
                return None
            image = decode_png_rgba(raw)
            if image is None:
                warnings.add("bed atlas",
                             f"{sheets[color]}: 不支持的 PNG 格式（需 8 位非隔行），跳过旧版床转换")
                unsupported.add(color)
                return None
            width, height, _ = image
            if width != height or width < 64 or width % 64 != 0:
                warnings.add("bed atlas",
                             f"{sheets[color]}: 尺寸 {width}x{height} 不是 64 的整数倍，跳过")
                unsupported.add(color)
                return None
            decoded[color] = (image, width // 64)
            return decoded[color]

        shared_color = None
        for color in ("red",) + BED_COLORS:
            if color in sheets and get_atlas(color) is not None:
                shared_color = color
                break

        def emit(target_name: str, color: str | None, *, full_recipe=None, side_recipe=None) -> None:
            if _has_flat_block_texture(names, target_name):
                stats.skipped += 1       # 包本身已有新版贴图，尊重它
                return

            use_color = color if color is not None else shared_color
            if use_color is None:
                return
            atlas_entry = get_atlas(use_color)
            if atlas_entry is None:
                return
            atlas_image, scale = atlas_entry

            target = safe_join(out_root, OUT_TEXTURE_BLOCKS, f"{target_name}.png")
            if target is None:
                stats.failed += 1
                warnings.add("unsafe bed path", target_name)
                return

            if target.exists() and not force:
                stats.skipped += 1
                return

            rendered = _render_bed_texture(
                atlas_image, scale, full_recipe=full_recipe, side_recipe=side_recipe)
            png = encode_png_rgba(rendered[0], rendered[1], rendered[2])

            if dry_run:
                stats.written += 1
                return

            if write_bytes_atomic(target, png):
                stats.written += 1
            else:
                stats.failed += 1
                warnings.add("write failed", str(target))

        for color in BED_COLORS:
            if color not in sheets:
                continue
            emit(f"{color}_bed_head_up", color, full_recipe=BED_FULL_RECIPES["bed_head_up"])
            emit(f"{color}_bed_foot_up", color, full_recipe=BED_FULL_RECIPES["bed_foot_up"])
            for side in BED_PER_COLOR_SIDES:
                emit(f"{color}_{side}", color, side_recipe=BED_SIDE_RECIPES[side])

        # 两张通用贴图：取红色（没有就取第一个可用颜色）的图集生成一次
        emit("bed_head_north", None, side_recipe=BED_SIDE_RECIPES["bed_head_north"])
        emit("bed_down", None, full_recipe=BED_FULL_RECIPES["bed_down"])

    return stats


def format_bed_line(stats: BedStats, dry_run: bool) -> str:
    label = "[bed]".ljust(11)
    line = (f"{label} sheets={stats.sheets:<3} written={stats.written:<5} "
            f"skipped={stats.skipped:<5} failed={stats.failed:<3}")
    return line + ("  (dry-run)" if dry_run else "")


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
        keys = index.setdefault(bare.lower(), [])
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

    # CompositeModels：部件来源贴图单独成条（key 用贴图名本身），
    # 这样只是被拼合模型引用的动画贴图也能生成动画条目，
    # 渲染端按贴图名 TryGetAnimationForTexture 就能取到帧信息。
    composite_models = _read_json_file(config_dir / "CompositeModels.json")
    for variants in composite_models.values():
        if not isinstance(variants, dict):
            continue
        for variant in variants.values():
            if not isinstance(variant, dict):
                continue
            parts = variant.get("Parts")
            if not isinstance(parts, list):
                continue
            for part in parts:
                if not isinstance(part, dict):
                    continue
                source = part.get("Source")
                if isinstance(source, str) and source:
                    bare_source = _bare_id(source)
                    if bare_source:
                        add(f"minecraft:{bare_source}", source)

    blocks = _read_json_file(config_dir / "Blocks.json")
    whole = blocks.get("Whole")
    if isinstance(whole, list):
        for name in whole:
            if not isinstance(name, str) or _bare_id(name).lower() in known:
                continue
            add(f"minecraft:{name}", f"minecraft:{name}")

    return index


def build_animated_json(archive_path: Path, pack_root: Path, config_dir: Path, *,
                        force: bool, dry_run: bool, warnings: WarningLog,
                        alias_sources: dict[str, str] | None = None) -> AnimatedResult:
    """读材质包的 *.png.mcmeta，按原版参数生成 <pack_root>/Animated.json。

    字段映射（以项目 Animated.json 的真实字段为准，key 是方块/贴图 id）：
      key         = 贴图名反查到的方块 id（见 build_texture_block_index）
      Frames      = 贴图高 / 帧高（缺省每帧是正方形 → png 高 / png 宽；
                    有 width/height 时按 height 校验并除）
      Framerate   = 20 / frametime（mcmeta 的 frametime 是 tick/帧，项目里 Framerate 是 帧/秒）
      Loop        = true（mcmeta 没有 loop 概念，原版动画都循环）
      Interpolate = 只在 mcmeta 明确写 interpolate:true 时写 true（否则不写，沿用默认/全局值）
      Texture     = "minecraft:<贴图名>"
    frames 数组（重排/回放帧）项目没有对应字段：帧数仍按 png 尺寸算，忽略播放顺序。

    alias_sources（来自 extract_block_aliases_from_pack）：输出贴图名 → 归档内源 png 条目。
    源贴图在子目录时 match_mcmeta_rule 扫不到它的 mcmeta，这里用别名映射补上，
    让别名贴图（如 Soartex 的 beacon.png ← utility/beacon_frame.png）同样进入动画表。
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
        names = set(source.names())

        # (输出贴图名 bare, 归档 mcmeta 条目, 归档 png 条目)
        candidates: list[tuple[str, str, str]] = []
        seen_textures: set[str] = set()

        for name in source.names():
            rule = match_mcmeta_rule(name)
            if rule is None:
                continue
            out_dir, basename = rule
            if out_dir != OUT_TEXTURE_BLOCKS:
                continue        # Animated.json 只表达方块动画（粒子贴图没有方块 key）
            tex_name = basename[:-len(".png.mcmeta")]
            seen_textures.add(tex_name.lower())
            candidates.append((tex_name, name, name[:-len(".mcmeta")]))

        if alias_sources:
            for tex_name, source_png in alias_sources.items():
                if not isinstance(tex_name, str) or not isinstance(source_png, str):
                    continue
                if tex_name.lower() in seen_textures:
                    continue
                mcmeta_entry = source_png + ".mcmeta"
                if mcmeta_entry not in names:
                    continue
                seen_textures.add(tex_name.lower())
                candidates.append((tex_name, mcmeta_entry, source_png))

        for tex_name, mcmeta_entry, png_entry in candidates:
            try:
                mcmeta = json.loads(source.read(mcmeta_entry).decode("utf-8-sig"))
            except (OSError, zipfile.BadZipFile, RuntimeError, UnicodeDecodeError, ValueError) as exc:
                warnings.add("read mcmeta", f"{mcmeta_entry}: {exc}")
                continue
            if not isinstance(mcmeta, dict):
                continue

            animation = mcmeta.get("animation")
            if not isinstance(animation, dict):
                result.non_animation += 1      # 如 {"texture":{"mipmap_strategy":...}}
                continue

            result.textures += 1

            try:
                png = source.read(png_entry)
            except (OSError, zipfile.BadZipFile, RuntimeError) as exc:
                warnings.add("read mcmeta png", f"{mcmeta_entry}: {exc}")
                continue
            size = read_png_size(png)
            if size is None:
                warnings.add("bad mcmeta png", f"{mcmeta_entry}: 找不到同名的 .png 或不是 PNG")
                continue
            png_w, png_h = size

            frame_w = animation.get("width")
            frame_h = animation.get("height")
            if frame_w is not None and (not isinstance(frame_w, int) or isinstance(frame_w, bool)
                                        or frame_w <= 0):
                warnings.add("bad mcmeta", f"{mcmeta_entry}: width 非法 ({frame_w!r})")
                continue
            if frame_h is not None and (not isinstance(frame_h, int) or isinstance(frame_h, bool)
                                        or frame_h <= 0):
                warnings.add("bad mcmeta", f"{mcmeta_entry}: height 非法 ({frame_h!r})")
                continue
            if frame_w is None:
                frame_w = png_w
            if frame_h is None:
                frame_h = png_w
            if png_w != frame_w or png_h % frame_h != 0:
                warnings.add("mcmeta size mismatch",
                             f"{mcmeta_entry}: png {png_w}x{png_h} 与帧尺寸 {frame_w}x{frame_h} 对不上")
                continue
            frames = png_h // frame_h
            if frames <= 0:
                warnings.add("bad mcmeta", f"{mcmeta_entry}: 帧数 <= 0")
                continue

            frametime = animation.get("frametime", 1)
            if isinstance(frametime, bool) or not isinstance(frametime, (int, float)) \
                    or frametime <= 0:
                warnings.add("bad mcmeta", f"{mcmeta_entry}: frametime 非法 ({frametime!r})")
                continue
            framerate = round(TICKS_PER_SECOND / float(frametime), 4)

            entry: dict = {"Frames": frames, "Framerate": framerate, "Loop": True}
            if animation.get("interpolate") is True:
                entry["Interpolate"] = True
            entry["Texture"] = f"minecraft:{tex_name}"

            keys = index.get(tex_name.lower(), [])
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
                        warnings: WarningLog, warn_unsafe: str = "unsafe sound path") -> None:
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
        warnings.add(warn_unsafe, key)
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
           elapsed: float, dry_run: bool, extra_textures: Stats | None = None,
           ui_data: Stats | None = None,
           legacy_unicode: Stats | None = None,
           lang: Stats | None = None) -> None:
    """打印各类资产的统计、去重后的告警、总耗时。"""
    # TODO: 失败文件列表输出到 --report-json <path>，供安装程序读取
    #       目前只在 stats 里记了 failed 计数。要落盘就把每个失败项
    #       （kind + path + 原因）在 warnings.add 的地方记进 list，在这里写 JSON。

    if textures is not None:
        print(format_stats_line("textures", textures, dry_run))
        if textures.nested:
            print(f"[textures] nested={textures.nested:<5} "
                  f"(未提取：输出目录是平铺的 Texture/Blocks，子目录贴图放不下)")
    if extra_textures is not None:
        print(format_stats_line("extra-tex", extra_textures, dry_run))
    if ui_data is not None:
        print(format_stats_line("ui-data", ui_data, dry_run))
    if lang is not None:
        print(format_stats_line("lang", lang, dry_run))
    if legacy_unicode is not None:
        print(format_stats_line("legacy-uni", legacy_unicode, dry_run))
    if sounds is not None:
        print(format_stats_line("sounds", sounds, dry_run))

    warnings.emit()
    print(f"Total: {elapsed:.1f}s")


# ---------------------------------------------------------------- 参数与入口 ----

def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        prog="extract_assets.py",
        description="从 Minecraft 客户端/资源包提取方块/粒子贴图、UI 及其他游戏资源与音效"
                    "（只读本地文件，不联网）。",
    )
    parser.add_argument("--mc-root", default=None, metavar="PATH",
                        help=".minecraft 目录（含 versions/ 与 assets/）；与 --pack 二选一")
    parser.add_argument("--pack", default=None, metavar="PATH",
                        help="资源包来源（zip 文件或解压后的目录，minecraft 命名空间，布局同 jar）；"
                             "与 --mc-root 二选一，只提贴图及 UI 等资源 + 生成方块贴图别名 + 拷 .mcmeta + 生成 Animated.json")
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
    if script_dir.name.lower() == "programpack":
        candidates.append(script_dir.parent / "Package" / "ConfigPack" / "minecraft")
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
    """--pack 模式：从资源包（zip 或解压目录）提贴图 + 生成方块贴图别名 + 拷 .mcmeta + 生成 Animated.json。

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
        print("ERROR: 资源包模式只提贴图及 UI 等资源，不支持 --only sounds。")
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
    extra_tex_stats = extract_extra_textures_from_source(
        paths.archive, assets_root,
        force=args.force, dry_run=args.dry_run, warnings=warnings, kind="pack")
    ui_data_stats = extract_ui_data_from_source(
        paths.archive, assets_root,
        force=args.force, dry_run=args.dry_run, warnings=warnings, kind="pack")
    lang_stats = extract_lang_from_source(
        paths.archive, assets_root,
        force=args.force, dry_run=args.dry_run, warnings=warnings, kind="pack")
    legacy_unicode_stats = extract_legacy_unicode_from_source(
        paths.archive, assets_root,
        force=args.force, dry_run=args.dry_run, warnings=warnings, kind="pack")
    alias_stats = extract_block_aliases_from_pack(
        paths.archive, assets_root,
        force=args.force, dry_run=args.dry_run, warnings=warnings)
    bed_stats = extract_legacy_bed_textures_from_pack(
        paths.archive, assets_root,
        force=args.force, dry_run=args.dry_run, warnings=warnings)
    mcmeta_stats = extract_mcmeta_from_source(
        paths.archive, assets_root,
        force=args.force, dry_run=args.dry_run, warnings=warnings)
    config_dir = find_config_pack_dir(paths.out_root)
    animated = build_animated_json(
        paths.archive, paths.out_root, config_dir,
        force=args.force, dry_run=args.dry_run, warnings=warnings,
        alias_sources=alias_stats.sources)

    elapsed = time.perf_counter() - started
    print(format_stats_line("textures", textures_stats, args.dry_run))
    if textures_stats.nested:
        print(f"[textures] nested={textures_stats.nested:<5} "
              f"(未提取：输出目录是平铺的 Texture/Blocks，子目录贴图放不下)")
    print(format_stats_line("extra-tex", extra_tex_stats, args.dry_run))
    print(format_stats_line("ui-data", ui_data_stats, args.dry_run))
    print(format_stats_line("lang", lang_stats, args.dry_run))
    if legacy_unicode_stats.matched:
        print(format_stats_line("legacy-uni", legacy_unicode_stats, args.dry_run))
    if alias_stats.blockstates:
        print(format_alias_line(alias_stats, args.dry_run))
    if bed_stats.sheets:
        print(format_bed_line(bed_stats, args.dry_run))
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

    total_matched = (textures_stats.matched + extra_tex_stats.matched +
                     ui_data_stats.matched + lang_stats.matched +
                     legacy_unicode_stats.matched + mcmeta_stats.matched)
    if total_matched == 0 and animated.entries == 0:
        return EXIT_NOTHING
    if (textures_stats.failed > 0 or extra_tex_stats.failed > 0 or
            ui_data_stats.failed > 0 or lang_stats.failed > 0 or
            legacy_unicode_stats.failed > 0 or
            alias_stats.failed > 0 or bed_stats.failed > 0 or
            mcmeta_stats.failed > 0 or warnings.total > 0):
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
    extra_tex_stats: Stats | None = None
    ui_data_stats: Stats | None = None
    lang_stats: Stats | None = None
    legacy_unicode_stats: Stats | None = None
    sounds_stats: Stats | None = None

    # 语言文件属于 UI 文本，不受 --only textures|sounds 影响。
    # jar 只带 en_us（以及旧版 tools 的 deprecated），其余语言（含 zh_cn）在 asset index 对象中。
    lang_parts = [extract_lang_from_source(
        paths.jar, out_root, force=args.force, dry_run=args.dry_run,
        warnings=warnings, kind="jar")]
    if paths.index_path is not None and paths.objects_dir is not None:
        lang_parts.append(extract_lang_from_assets(
            paths.index_path, paths.objects_dir, out_root,
            force=args.force, dry_run=args.dry_run, warnings=warnings))
    else:
        warnings.add("asset index", "没有可用的 asset index 或 objects 目录，跳过语言文件")
    lang_stats = merge_stats(*lang_parts)

    # TODO: --only sounds 时跳过 jar 解析（性能优化，框架版可先全走）
    #       这里已经不需要打开 jar 了（下面那个 if 挡住了），但 main() 开头仍会
    #       做 jar 存在性校验。若希望 --only sounds 在缺 jar 时也能跑，
    #       把上面的 "if paths.jar is None" 判断挪进下面的 if 里。

    if args.only != "sounds":
        textures_stats = extract_textures_from_jar(
            paths.jar, out_root, force=args.force, dry_run=args.dry_run, warnings=warnings)
        extra_tex_stats = extract_extra_textures_from_source(
            paths.jar, out_root, force=args.force, dry_run=args.dry_run,
            warnings=warnings, kind="jar")
        ui_data_stats = extract_ui_data_from_source(
            paths.jar, out_root, force=args.force, dry_run=args.dry_run,
            warnings=warnings, kind="jar")
        legacy_unicode_stats = extract_legacy_unicode_from_mc(
            mc_root, paths.jar, out_root, force=args.force, dry_run=args.dry_run,
            warnings=warnings)

    if args.only != "textures":
        if paths.index_path is None or paths.objects_dir is None:
            warnings.add("asset index", "没有可用的 asset index 或 objects 目录，跳过音效")
            sounds_stats = Stats()
        else:
            sounds_stats = extract_sounds_from_assets(
                paths.index_path, paths.objects_dir, out_root,
                force=args.force, dry_run=args.dry_run, warnings=warnings)

    elapsed = time.perf_counter() - started
    report(textures_stats, sounds_stats, warnings, elapsed, args.dry_run,
           extra_textures=extra_tex_stats, ui_data=ui_data_stats,
           legacy_unicode=legacy_unicode_stats, lang=lang_stats)

    total_matched = ((textures_stats.matched if textures_stats else 0)
                     + (extra_tex_stats.matched if extra_tex_stats else 0)
                     + (ui_data_stats.matched if ui_data_stats else 0)
                     + (lang_stats.matched if lang_stats else 0)
                     + (legacy_unicode_stats.matched if legacy_unicode_stats else 0)
                     + (sounds_stats.matched if sounds_stats else 0))
    total_failed = ((textures_stats.failed if textures_stats else 0)
                    + (extra_tex_stats.failed if extra_tex_stats else 0)
                    + (ui_data_stats.failed if ui_data_stats else 0)
                    + (lang_stats.failed if lang_stats else 0)
                    + (legacy_unicode_stats.failed if legacy_unicode_stats else 0)
                    + (sounds_stats.failed if sounds_stats else 0))

    if total_matched == 0:
        return EXIT_NOTHING
    if total_failed > 0 or warnings.total > 0:
        return EXIT_PARTIAL
    return EXIT_OK


if __name__ == "__main__":
    sys.exit(main())
