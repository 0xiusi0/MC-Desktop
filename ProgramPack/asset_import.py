# Designed & Programmed By Theseus_Xiusi
"""资源导入封装：把 UI 与 extract_assets.py 之间的耦合收在这一层。

UI 只负责选路径、展示预览、按按钮；本模块负责：
  * 探测 .minecraft / 版本、资源包并给出预览数据；
  * 按项目的材质包目录约定拼出 --out 与命令行参数；
  * 起子进程执行提取器（优先同目录的 extract_assets.exe，开发环境退回 python 脚本），
    逐行转发输出、解释返回码（后台线程，不卡 UI）。

约定沿用 extract_assets.py：
  * 原版（--mc-root + --version）：--out 是“纹理包的 assets 目录”，
    即 <项目>/Package/TexturePack/<包名>/assets；默认包名 Default。
  * 资源包（--pack）：--out 是材质包根目录，
    即 <项目>/Package/TexturePack/<包名>；包名默认取 zip 文件名（去后缀）/ 目录名。
  * 输出除 Texture/Blocks、Texture/Particles、Sound 外，还包含
    Texture/UI 与其他游戏贴图分类，以及 UI 数据目录 <assets>/minecraft/UI/。
"""
from __future__ import annotations

import os
import re
import subprocess
import sys
import threading
import zipfile
from dataclasses import dataclass, field
from pathlib import Path

from PySide6.QtCore import QObject, Signal

import extract_assets as _ea

SCRIPT_NAME = "extract_assets.py"
EXTRACTOR_EXE_NAME = "extract_assets.exe"
DEFAULT_VANILLA_PACK = "Default"

EXIT_DESCRIPTIONS = {
    _ea.EXIT_OK: "成功",
    _ea.EXIT_BAD_ROOT: "参数或来源无效（--mc-root / --pack 路径不可用）",
    _ea.EXIT_NO_VERSION: "版本不存在或未指定",
    _ea.EXIT_NOTHING: "没有可提取的资源",
    _ea.EXIT_PARTIAL: "部分成功（有警告，详见日志）",
}


def describe_exit(code: int) -> str:
    return EXIT_DESCRIPTIONS.get(code, f"未知识别返回码 {code}")


def script_path(root) -> Path:
    candidate = Path(root) / SCRIPT_NAME
    if candidate.is_file():
        return candidate
    fallback = Path(__file__).resolve().with_name(SCRIPT_NAME)
    if fallback.is_file():
        return fallback
    raise FileNotFoundError(f"未找到 {SCRIPT_NAME}：{candidate}")


def extractor_executable(root) -> Path | None:
    candidate = Path(root) / EXTRACTOR_EXE_NAME
    if candidate.is_file():
        return candidate
    fallback = Path(__file__).resolve().with_name(EXTRACTOR_EXE_NAME)
    if fallback.is_file():
        return fallback
    return None


def runner_prefix(root) -> list[str]:
    executable = extractor_executable(root)
    if executable is not None:
        return [str(executable)]
    return [sys.executable, str(script_path(root))]


# ---------------------------------------------------------------- 输出目录 ----


def texture_pack_dir(root) -> Path:
    return Path(root) / "Package" / "TexturePack"


def vanilla_pack_dir(root, pack_name: str = DEFAULT_VANILLA_PACK) -> Path:
    """原版资源导入对应的材质包根目录。"""
    return texture_pack_dir(root) / pack_name


def vanilla_assets_dir(root, pack_name: str = DEFAULT_VANILLA_PACK) -> Path:
    """传给 extract_assets.py 的 --out（资产写进 <out>/minecraft/Texture/…）。"""
    return vanilla_pack_dir(root, pack_name) / "assets"


def pack_output_dir(root, pack_path, out_name: str | None = None) -> Path:
    """资源包导入的材质包根目录：<项目>/Package/TexturePack/<包名>。"""
    path = Path(pack_path).expanduser()
    name = out_name or (path.stem if path.is_file() else path.name)
    return texture_pack_dir(root) / name


# ---------------------------------------------------------------- 原版探测 ----


def _natural_key(name: str):
    return [int(part) if part.isdigit() else part.lower()
            for part in re.split(r"(\d+)", name)]


def detect_versions(mc_root) -> list[str]:
    """识别可提取的版本：versions/<版本>/<版本>.jar 存在才算数。

    与 extract_assets.resolve_mc_paths 的定位规则一致；按版本号自然序倒排（新的在前）。
    """
    versions_dir = Path(mc_root) / "versions"
    if not versions_dir.is_dir():
        return []
    try:
        entries = list(versions_dir.iterdir())
    except OSError:
        return []

    found = []
    for entry in entries:
        if not entry.is_dir():
            continue
        if (entry / f"{entry.name}.jar").is_file():
            found.append(entry.name)
    found.sort(key=_natural_key, reverse=True)
    return found


@dataclass
class VanillaPreview:
    mc_root: Path
    valid: bool
    versions: list[str] = field(default_factory=list)
    message: str = ""


def preview_vanilla(mc_root_text) -> VanillaPreview:
    if not mc_root_text:
        return VanillaPreview(Path(""), False, [], "尚未选择 .minecraft 文件夹")

    mc_root = Path(str(mc_root_text).strip()).expanduser()
    if not mc_root.exists():
        return VanillaPreview(mc_root, False, [], f"文件夹不存在：{mc_root}")
    if not mc_root.is_dir():
        return VanillaPreview(mc_root, False, [], f"不是文件夹：{mc_root}")

    versions_dir = mc_root / "versions"
    if not versions_dir.is_dir():
        return VanillaPreview(mc_root, False, [], f"未找到 versions 目录：{versions_dir}")

    versions = detect_versions(mc_root)
    if not versions:
        return VanillaPreview(
            mc_root, False, [],
            f"在 {versions_dir} 下没有识别到可提取的版本（需要 <版本>/<版本>.jar）")

    return VanillaPreview(mc_root, True, versions, f"识别到 {len(versions)} 个版本")


@dataclass
class VanillaVersionInfo:
    version: str
    jar: Path | None
    assets_root: Path | None
    assets_isolated: bool
    index_path: Path | None
    objects_dir: Path | None
    notes: list[str] = field(default_factory=list)


def preview_vanilla_version(mc_root, version: str) -> VanillaVersionInfo:
    """预览某个版本会被用到的来源（jar / assets / index / objects）。"""
    paths = _ea.resolve_mc_paths(Path(mc_root), version)
    return VanillaVersionInfo(
        version=version,
        jar=paths.jar,
        assets_root=paths.assets_root,
        assets_isolated=paths.assets_isolated,
        index_path=paths.index_path,
        objects_dir=paths.objects_dir,
        notes=list(paths.notes),
    )


# ---------------------------------------------------------------- 资源包探测 ----


@dataclass
class PackPreview:
    path: Path
    valid: bool
    name: str = ""
    out_root: Path | None = None
    kind: str = ""
    message: str = ""


def preview_pack(pack_path_text, root) -> PackPreview:
    if not pack_path_text:
        return PackPreview(Path(""), False, message="尚未选择资源包")

    path = Path(str(pack_path_text).strip()).expanduser()
    if not path.exists():
        return PackPreview(path, False, message=f"路径不存在：{path}")

    if path.is_dir():
        kind = "解压目录"
    elif path.is_file() and zipfile.is_zipfile(path):
        kind = "zip 归档"
    else:
        return PackPreview(path, False, message=f"不是 zip 归档也不是目录：{path}")

    out_root = pack_output_dir(root, path)
    return PackPreview(
        path=path, valid=True, name=out_root.name, out_root=out_root,
        kind=kind, message="可以导入")


# ---------------------------------------------------------------- 命令构造 ----


def build_vanilla_command(root, mc_root, version: str, *,
                          pack_name: str = DEFAULT_VANILLA_PACK,
                          force: bool = False, dry_run: bool = False) -> list[str]:
    command = [
        *runner_prefix(root),
        "--mc-root", str(Path(mc_root).expanduser()),
        "--version", str(version),
        "--out", str(vanilla_assets_dir(root, pack_name)),
    ]
    if force:
        command.append("--force")
    if dry_run:
        command.append("--dry-run")
    return command


def build_pack_command(root, pack_path, *,
                       out_name: str | None = None,
                       force: bool = False, dry_run: bool = False) -> list[str]:
    preview = preview_pack(pack_path, root)
    if not preview.valid:
        raise ValueError(preview.message)

    command = [
        *runner_prefix(root),
        "--pack", str(preview.path),
        "--out", str(preview.out_root),
    ]
    if force:
        command.append("--force")
    if dry_run:
        command.append("--dry-run")
    return command


def format_command(command) -> str:
    if os.name == "nt":
        return subprocess.list2cmdline([str(part) for part in command])
    return " ".join(str(part) for part in command)


# ---------------------------------------------------------------- 执行封装 ----


@dataclass
class ExtractResult:
    kind: str
    label: str
    ok: bool
    returncode: int
    command: list[str]
    out_root: Path
    log: str


class AssetExtractor(QObject):
    """在后台线程里跑 extract_assets.py：逐行转发输出，结束后发结果。"""

    started = Signal(str)       # 任务描述
    output = Signal(str)        # 一行输出
    finished = Signal(object)   # ExtractResult
    failed = Signal(str)        # 启动/执行异常

    def __init__(self, parent=None):
        super().__init__(parent)
        self._thread: threading.Thread | None = None
        self._busy = False

    @property
    def busy(self) -> bool:
        return self._busy

    def start(self, command, *, cwd, out_root, kind: str, label: str) -> bool:
        if self._busy:
            return False

        self._busy = True
        command = [str(part) for part in command]
        out_root = Path(out_root)
        self.started.emit(label)

        self._thread = threading.Thread(
            target=self._worker,
            args=(command, str(cwd), out_root, kind, label),
            daemon=True,
            name="asset-extract",
        )
        self._thread.start()
        return True

    def _worker(self, command, cwd, out_root, kind, label):
        lines: list[str] = []
        try:
            env = os.environ.copy()
            env["PYTHONIOENCODING"] = "utf-8"
            env["PYTHONUTF8"] = "1"
            process = subprocess.Popen(
                command,
                cwd=cwd,
                stdout=subprocess.PIPE,
                stderr=subprocess.STDOUT,
                text=True,
                encoding="utf-8",
                errors="replace",
                env=env,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
            )

            if process.stdout is not None:
                for raw in process.stdout:
                    line = raw.rstrip("\r\n")
                    lines.append(line)
                    self.output.emit(line)

            returncode = process.wait()
            self.finished.emit(ExtractResult(
                kind=kind,
                label=label,
                ok=returncode == _ea.EXIT_OK,
                returncode=returncode,
                command=command,
                out_root=out_root,
                log="\n".join(lines),
            ))
        except Exception as exc:  # noqa: BLE001 - 启动失败要报给 UI 而不是崩线程
            self.failed.emit(f"{label} 执行失败：{exc}")
        finally:
            self._busy = False
