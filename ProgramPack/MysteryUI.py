# Designed & Programmed By Theseus_Xiusi
import json
import math
import socket
import sys
from pathlib import Path
import subprocess
from PySide6.QtCore import QByteArray, QObject, QSignalBlocker, QTimer, Qt, Signal
from PySide6.QtGui import QColor
from PySide6.QtNetwork import QTcpSocket
from PySide6.QtWidgets import (
    QApplication,
    QCheckBox,
    QColorDialog,
    QComboBox,
    QDoubleSpinBox,
    QFileDialog,
    QFormLayout,
    QGridLayout,
    QGroupBox,
    QHBoxLayout,
    QLabel,
    QLineEdit,
    QMainWindow,
    QMessageBox,
    QPlainTextEdit,
    QPushButton,
    QScrollArea,
    QSlider,
    QSpinBox,
    QTabWidget,
    QVBoxLayout,
    QWidget,
)

import asset_import

SMOOTH_SETTING_BOUNDS = {
    "ShadowWidth": (1.0 / 3.0, 0.1, 0.5),
    "Softness": (1.5, 1.0, 3.0),
    "CornerWeight": (0.5, 0.0, 1.0),
    "Opacity": (1.0, 0.0, 2.0),
}

SHADOW_ALPHA_PRESETS = {
    "mc": [10, 18, 25, 30],
    "moderate": [15, 25, 35, 45],
    "heavy": [25, 50, 75, 100],
}
SHADOW_PRESET_OPTIONS = (
    ("类 MC", "mc"),
    ("中度", "moderate"),
    ("重度", "heavy"),
    ("自定义", "custom"),
)
TINT_MODE_OPTIONS = (
    ("类 MC 群系（默认绿）", "Biome"),
    ("系统主题色", "SystemTheme"),
    ("自定义渐变", "CustomGradient"),
    ("按方块规则（局部）", "None"),
)
TINT_MODES = {mode for _, mode in TINT_MODE_OPTIONS}
DEFAULT_TINT_GRADIENT_START = "#7FB238"
DEFAULT_TINT_GRADIENT_END = "#315C29"
DEFAULT_TINT_ALPHA = 255

# 帧率上限滑条：30 起，最右一格表示“无限制”
FRAME_RATE_MIN = 30
FRAME_RATE_MAX = 121

# 主程序 UI 尺寸滑条（百分比），对应渲染端 UiScale 0.5~2.0
UI_SCALE_MIN_PERCENT = 50
UI_SCALE_MAX_PERCENT = 200

HOTBAR_SLOT_COUNT = 9
HOTBAR_DEFAULT_SLOT = 1  # 未指定时默认选中第二栏

HUE_SLIDER_STYLE = (
    "QSlider::groove:horizontal { height: 6px; border-radius: 3px;"
    " background: qlineargradient(x1:0, y1:0, x2:1, y2:0,"
    " stop:0 #FF0000, stop:0.1667 #FFFF00, stop:0.3333 #00FF00,"
    " stop:0.5 #00FFFF, stop:0.6667 #0000FF, stop:0.8333 #FF00FF,"
    " stop:1 #FF0000); }"
    " QSlider::handle:horizontal { width: 10px; margin: -5px 0;"
    " border-radius: 3px; background: #FFFFFF; border: 1px solid #404040; }"
)


def _normalize_hex_color(value):
    if not isinstance(value, str):
        return None
    text = value.strip()
    if text.startswith("#"):
        text = text[1:]
    if len(text) != 6:
        return None
    try:
        int(text, 16)
    except ValueError:
        return None
    return "#" + text.upper()

BED_STATE_PRESETS = (
    ("朝南（床头材质）· 当前格床头", "south", "head"),
    ("朝南（床头材质）· 当前格床尾", "south", "foot"),
    ("朝北（床尾材质）· 当前格床头", "north", "head"),
    ("朝北（床尾材质）· 当前格床尾", "north", "foot"),
    ("朝东（侧面材质）· 当前格床头", "east", "head"),
    ("朝东（侧面材质）· 当前格床尾", "east", "foot"),
    ("朝西（侧面材质）· 当前格床头", "west", "head"),
    ("朝西（侧面材质）· 当前格床尾", "west", "foot"),
)
COLOR_BLOCK_STYLES = (
    ("满格 Full", "Full"),
    ("下半格 BottomHalf", "BottomHalf"),
    ("楼梯 Stair", "Stair"),
    ("植物 CenteredPlant", "CenteredPlant"),
    ("高植物 TallPlant", "TallPlant"),
    ("细柱 ThinPillar", "ThinPillar"),
    ("小物件 SmallObject", "SmallObject"),
    ("贴底薄条 Flat", "Flat"),
    ("液体 Liquid", "Liquid"),
    ("贴墙 Attached", "Attached"),
    ("地毯 Carpet", "Carpet"),
    ("门 Door", "Door"),
    ("活板门 Trapdoor", "Trapdoor"),
    ("床 Bed", "Bed"),
    ("栏杆 Fence", "Fence"),
    ("栅栏门 FenceGate", "FenceGate"),
    ("作物 Crop", "Crop"),
    ("默认 Default", "Default"),
)
COLOR_BLOCK_FACINGS = (
    ("北 north", "north"),
    ("南 south（默认正面）", "south"),
    ("东 east", "east"),
    ("西 west", "west"),
)
HOTBAR_OVERLAY_INTERVAL_OPTIONS = (
    ("8 ms（约 125 Hz，最高精度）", 8),
    ("16 ms（约 60 Hz，更跟手）", 16),
    ("33 ms（约 30 Hz，更省 CPU）", 33),
)
LIT_STATE_BLOCK_IDS = {
    "furnace",
    "blast_furnace",
    "smoker",
    "campfire",
    "soul_campfire",
}


def _normalize_smooth_settings(values):
    if not isinstance(values, dict):
        values = {}

    normalized = {}
    for key, (default, minimum, maximum) in SMOOTH_SETTING_BOUNDS.items():
        value = values.get(key, default)
        try:
            if isinstance(value, bool):
                raise ValueError
            value = float(value)
            if not math.isfinite(value):
                raise ValueError
        except (TypeError, ValueError, OverflowError):
            value = default
        normalized[key] = min(max(value, minimum), maximum)

    shadow_preset = values.get("ShadowPreset", "mc")
    if not isinstance(shadow_preset, str) or shadow_preset not in {
        *SHADOW_ALPHA_PRESETS,
        "custom",
    }:
        shadow_preset = "mc"
    custom_alphas = values.get("CustomAlphas")
    if (
        not isinstance(custom_alphas, (list, tuple))
        or len(custom_alphas) != 4
        or any(
            isinstance(value, bool)
            or not isinstance(value, int)
            or value < 0
            or value > 255
            for value in custom_alphas
        )
        or any(custom_alphas[index] >= custom_alphas[index + 1] for index in range(3))
    ):
        custom_alphas = SHADOW_ALPHA_PRESETS["mc"]
    normalized["ShadowPreset"] = shadow_preset
    normalized["CustomAlphas"] = list(custom_alphas)
    return normalized


def _application_root():
    compiled = globals().get("__compiled__")
    containing_dir = getattr(compiled, "containing_dir", None)
    if containing_dir:
        return Path(containing_dir).resolve()
    if getattr(sys, "frozen", False):
        return Path(sys.executable).resolve().parent
    script_dir = Path(__file__).resolve().parent
    if script_dir.name.lower() == "programpack":
        return script_dir.parent
    return script_dir


def _find_renderer_executable(root):
    """定位 C# 渲染器（它现在同时充当 TCP 服务端）。"""
    root = Path(root)
    candidates = [
        root / "MCDesktop.exe",
        root / "bin" / "Debug" / "net10.0-windows" / "MCDesktop.exe",
        root / "bin" / "Release" / "net10.0-windows" / "MCDesktop.exe",
    ]
    for candidate in candidates:
        if candidate.is_file():
            return candidate
    for candidate in sorted(root.glob("bin/**/MCDesktop.exe"), reverse=True):
        if candidate.is_file():
            return candidate
    return None


def _start_core_process(root):
    executable = _find_renderer_executable(root)
    if executable is None:
        raise FileNotFoundError(
            f"未找到 MCDesktop.exe，请先构建渲染端：{Path(root) / 'MCDesktop.csproj'}"
        )

    return subprocess.Popen(
        [str(executable), "--root", str(Path(root).resolve())],
        cwd=str(root),
        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
    )


class _DropPanel(QWidget):
    """接受文件/文件夹拖入的面板：把本地路径列表转成信号。"""

    filesDropped = Signal(list)

    def __init__(self, parent=None):
        super().__init__(parent)
        self.setAcceptDrops(True)

    @staticmethod
    def _local_paths(event):
        mime = event.mimeData()
        if mime is None or not mime.hasUrls():
            return []
        return [url.toLocalFile() for url in mime.urls() if url.isLocalFile()]

    def dragEnterEvent(self, event):
        if self._local_paths(event):
            event.acceptProposedAction()
        else:
            super().dragEnterEvent(event)

    def dragMoveEvent(self, event):
        if self._local_paths(event):
            event.acceptProposedAction()
        else:
            super().dragMoveEvent(event)

    def dropEvent(self, event):
        paths = self._local_paths(event)
        if paths:
            event.acceptProposedAction()
            self.filesDropped.emit(paths)
        else:
            super().dropEvent(event)


class _FileDropLineEdit(QLineEdit):
    """支持把 zip / 文件夹拖进来直接填入的输入框。"""

    fileDropped = Signal(str)

    def __init__(self, parent=None):
        super().__init__(parent)
        self.setAcceptDrops(True)

    @staticmethod
    def _has_local_file(event):
        mime = event.mimeData()
        return mime is not None and mime.hasUrls() and any(
            url.isLocalFile() for url in mime.urls())

    def dragEnterEvent(self, event):
        if self._has_local_file(event):
            event.acceptProposedAction()
        else:
            super().dragEnterEvent(event)

    def dragMoveEvent(self, event):
        if self._has_local_file(event):
            event.acceptProposedAction()
        else:
            super().dragMoveEvent(event)

    def dropEvent(self, event):
        if self._has_local_file(event):
            for url in event.mimeData().urls():
                if not url.isLocalFile():
                    continue
                path = url.toLocalFile()
                self.setText(path)
                self.fileDropped.emit(path)
                event.acceptProposedAction()
                return
        super().dropEvent(event)


class CoreClient(QObject):
    messageReceived = Signal(dict)
    connectionChanged = Signal(bool)
    errorOccurred = Signal(str)
    protocolError = Signal(str)

    def __init__(self, parent=None):
        super().__init__(parent)
        self._socket = QTcpSocket(self)
        self._socket.connected.connect(self._on_connected)
        self._socket.disconnected.connect(self._on_disconnected)
        self._socket.readyRead.connect(self._on_ready_read)
        self._socket.errorOccurred.connect(self._on_socket_error)
        self._buffer = bytearray()

    def is_connected(self):
        return self._socket.state() == QTcpSocket.ConnectedState

    def connect_to_core(self, host="127.0.0.1", port=45872):
        self._buffer.clear()
        self._socket.abort()
        self._socket.connectToHost(host, port)

    def disconnect_from_core(self):
        if self._socket.state() != QTcpSocket.UnconnectedState:
            self._socket.disconnectFromHost()

    def send(self, command):
        if not self.is_connected():
            self.errorOccurred.emit("尚未连接到渲染端，命令未发送。")
            return False

        payload = (json.dumps(command, ensure_ascii=False) + "\n").encode("utf-8")
        written = self._socket.write(QByteArray(payload))
        if written != len(payload):
            self.errorOccurred.emit(f"发送命令失败：{self._socket.errorString()}")
            return False
        return True

    def _on_connected(self):
        self.connectionChanged.emit(True)

    def _on_disconnected(self):
        self._buffer.clear()
        self.connectionChanged.emit(False)

    def _on_socket_error(self, _error):
        if self._socket.errorString():
            self.errorOccurred.emit(f"渲染端连接错误：{self._socket.errorString()}")

    def _on_ready_read(self):
        self._buffer.extend(bytes(self._socket.readAll()))
        if len(self._buffer) > 1024 * 1024:
            self._buffer.clear()
            self.protocolError.emit("服务端消息超过 1 MiB，已清空接收缓冲区。")
            return

        while b"\n" in self._buffer:
            line, _, remaining = self._buffer.partition(b"\n")
            self._buffer = bytearray(remaining)
            if not line.strip():
                continue
            try:
                message = json.loads(line.decode("utf-8"))
            except (UnicodeDecodeError, json.JSONDecodeError) as error:
                self.protocolError.emit(f"无法解析 服务端消息：{error}")
                continue
            if not isinstance(message, dict):
                self.protocolError.emit("服务端消息必须是 JSON 对象。")
                continue
            self.messageReceived.emit(message)


class MysteryWindow(QMainWindow):
    def __init__(self):
        super().__init__()
        self.setWindowTitle("MC Desktop - 渲染端控制台")
        self.resize(640, 560)

        self._root = _application_root()
        self._settings = {
            "IsEditing": False,
            "IsAllowTranslucent": False,
            "IsAllowSmooth": False,
            "IsAllowAnimation": True,
            "IsAlwaysOnTop": False,
            "IsAllowParticles": True,
            "ParticleQuality": 2,
            "IsAllowTint": True,
            "TintMode": "Biome",
            "TintGradientStartColor": DEFAULT_TINT_GRADIENT_START,
            "TintGradientEndColor": DEFAULT_TINT_GRADIENT_END,
            "TintGradientStartAlpha": DEFAULT_TINT_ALPHA,
            "TintGradientEndAlpha": DEFAULT_TINT_ALPHA,
            "UseHardwareAcceleration": True,
            "UseConnectedTextures": True,
            "UseLighting": True,
            "ParticleOverflow": True,
            "UseBlockSounds": True,
            "PreferredGpu": "",
            "FrameRateLimit": 60,
            "HotbarOverlayIntervalMs": 8,
            "UiScale": 1.0,
        }
        self._smooth_settings = _normalize_smooth_settings({})
        self._stair_shapes = ["straight", "inner_left", "inner_right"]
        self._pack_name = "minecraft"
        self._texture_selected = "Default"
        self._fallback_texture = "Default"
        self._selected_world = "Default"
        self._current_zoom = 1.0
        self._tcp_connected = False
        self._core_ready = False
        self._connection_requested = False
        self._stop_requested = False
        self._restart_requested = False
        self._launch_pending = False
        self._retry_delay_ms = 500
        self._startup_warning = ""
        self._last_error = ""

        # ---- 服务端状态镜像（唯一来源：getStatus 与后续广播）----
        self._worlds = []
        self._texture_packs = []
        self._hotbar = self._default_hotbar_state()
        self._awaiting = {}
        self._awaiting_timer = QTimer(self)
        self._awaiting_timer.setSingleShot(True)
        self._awaiting_timer.timeout.connect(self._release_awaiting)

        self._tint_gradient_timer = QTimer(self)
        self._tint_gradient_timer.setSingleShot(True)
        self._tint_gradient_timer.timeout.connect(self._commit_tint_gradient)
        self._tint_pending_previous = None

        self._pending_hotbar_changed = None
        self._hotbar_changed_timer = QTimer(self)
        self._hotbar_changed_timer.setSingleShot(True)
        self._hotbar_changed_timer.timeout.connect(self._apply_pending_hotbar_changed)

        # ---- 资源导入（原版 .minecraft / 资源包 zip）----
        self._import_busy = False
        self._vanilla_preview = None
        self._pack_preview = None
        self._import_runner = asset_import.AssetExtractor(self)
        self._import_runner.started.connect(self._on_import_started)
        self._import_runner.output.connect(self._on_import_output)
        self._import_runner.finished.connect(self._on_import_finished)
        self._import_runner.failed.connect(self._on_import_failed)

        self._build_ui()

        self._client = CoreClient(self)
        self._client.connectionChanged.connect(self._on_connection_changed)
        self._client.messageReceived.connect(self._on_core_message)
        self._client.errorOccurred.connect(self._on_client_error)
        self._client.protocolError.connect(self._show_error)

        self._retry_timer = QTimer(self)
        self._retry_timer.setSingleShot(True)
        self._retry_timer.timeout.connect(self._attempt_core_connection)

        self._status_timer = QTimer(self)
        self._status_timer.setSingleShot(True)
        self._status_timer.timeout.connect(self._on_status_timeout)

        self._set_controls_enabled(False)
        if self._startup_warning:
            self._set_status(self._startup_warning, is_error=True)
        QTimer.singleShot(0, self._connect_to_core)

    # ---------- 服务端状态镜像 ----------

    @staticmethod
    def _default_hotbar_state():
        slots = [{"Type": "Empty", "Id": ""} for _ in range(HOTBAR_SLOT_COUNT)]
        slots[0] = {"Type": "Tool", "Id": "minecraft:iron_shovel"}
        slots[1] = {"Type": "Block", "Id": "minecraft:stone"}
        return {
            "SelectedSlot": HOTBAR_DEFAULT_SLOT,
            "LayerSelected": -1,
            "Slots": slots,
        }

    @staticmethod
    def _normalize_hotbar_state(raw):
        data = MysteryWindow._default_hotbar_state()
        if not isinstance(raw, dict):
            return data

        slots = raw.get("Slots")
        if isinstance(slots, list):
            for index in range(HOTBAR_SLOT_COUNT):
                if index >= len(slots) or not isinstance(slots[index], dict):
                    continue
                slot_type = slots[index].get("Type")
                slot_id = slots[index].get("Id")
                if slot_type not in ("Block", "Tool") or not isinstance(slot_id, str) or not slot_id:
                    data["Slots"][index] = {"Type": "Empty", "Id": ""}
                    continue
                slot = {"Type": slot_type, "Id": slot_id}
                raw_state = slots[index].get("State")
                if isinstance(raw_state, dict):
                    slot_state = {}
                    for key, value in raw_state.items():
                        if not isinstance(key, str) or not key:
                            continue
                        if isinstance(value, bool):
                            slot_state[key] = "true" if value else "false"
                        elif value is None:
                            slot_state[key] = ""
                        elif isinstance(value, (str, int, float)):
                            slot_state[key] = str(value)
                        else:
                            slot_state[key] = json.dumps(value, ensure_ascii=False)
                    if slot_state:
                        slot["State"] = slot_state
                data["Slots"][index] = slot

        selected = raw.get("SelectedSlot")
        if type(selected) is int and 0 <= selected < HOTBAR_SLOT_COUNT:
            data["SelectedSlot"] = selected

        layer_selected = raw.get("LayerSelected")
        if type(layer_selected) is int and layer_selected >= -1:
            data["LayerSelected"] = layer_selected

        return data

    @staticmethod
    def _normalize_worlds(raw_worlds, raw_names=None):
        worlds = []
        if isinstance(raw_worlds, list):
            for entry in raw_worlds:
                if not isinstance(entry, dict):
                    continue
                name = entry.get("name")
                if not isinstance(name, str) or not name:
                    continue
                origin = entry.get("origin")
                if (
                    not isinstance(origin, list)
                    or len(origin) != 2
                    or any(type(value) is not int for value in origin)
                ):
                    origin = [0, 0]
                worlds.append({
                    "name": name,
                    "zoom": float(entry.get("zoom", 1.0) or 1.0),
                    "sizeX": int(entry.get("sizeX", 0) or 0),
                    "sizeY": int(entry.get("sizeY", 0) or 0),
                    "layers": int(entry.get("layers", 1) or 1),
                    "origin": origin,
                    "modeX": int(entry.get("modeX", 1) or 0),
                    "modeY": int(entry.get("modeY", 1) or 0),
                })
        elif isinstance(raw_names, list):
            for name in raw_names:
                if isinstance(name, str) and name:
                    worlds.append({
                        "name": name, "zoom": 1.0, "sizeX": 0, "sizeY": 0,
                        "layers": 1, "origin": [0, 0], "modeX": 1, "modeY": 1,
                    })
        return worlds

    @staticmethod
    def _normalize_texture_packs(raw):
        if isinstance(raw, list):
            return [name for name in raw if isinstance(name, str) and name]
        return []

    def _world_info(self, world):
        for entry in self._worlds:
            if entry.get("name") == world:
                return entry
        return None

    # ---------- 等待广播期间禁用控件 ----------

    def _await(self, broadcast_type, *widgets):
        if not broadcast_type:
            return
        pending = [widget for widget in widgets if widget is not None]
        if not pending:
            return
        self._awaiting.setdefault(broadcast_type, []).extend(pending)
        for widget in pending:
            widget.setEnabled(False)
        self._awaiting_timer.start(2000)

    def _release_awaiting(self):
        for widgets in self._awaiting.values():
            for widget in widgets:
                if widget is not None:
                    widget.setEnabled(self._core_ready)
        self._awaiting.clear()
        self._awaiting_timer.stop()
        if self._core_ready:
            self._sync_working_state_checkbox()

    def _release_awaiting_for(self, broadcast_type):
        widgets = self._awaiting.pop(broadcast_type, None)
        if not widgets:
            return
        for widget in widgets:
            if widget is not None:
                widget.setEnabled(self._core_ready)
        if not self._awaiting:
            self._awaiting_timer.stop()
        if self._core_ready:
            self._sync_working_state_checkbox()

    def _build_ui(self):
        central = QWidget(self)
        root_layout = QVBoxLayout(central)
        tabs = QTabWidget()

        control_page = QWidget()
        layout = QVBoxLayout(control_page)
        connection_group = QGroupBox("渲染端连接")
        connection_form = QFormLayout(connection_group)
        self._host_input = QLineEdit("127.0.0.1")
        self._port_input = QSpinBox()
        self._port_input.setRange(1, 65535)
        self._port_input.setValue(45872)
        connection_form.addRow("主机", self._host_input)
        connection_form.addRow("端口", self._port_input)

        connection_row = QHBoxLayout()
        self._connection_status = QLabel("正在连接……")
        self._connection_button = QPushButton("重新连接")
        self._connection_button.clicked.connect(self._toggle_connection)
        self._stop_button = QPushButton("停止渲染端")
        self._stop_button.clicked.connect(self._stop_core)
        connection_row.addWidget(self._connection_status, 1)
        connection_row.addWidget(self._connection_button)
        connection_row.addWidget(self._stop_button)
        connection_form.addRow(connection_row)
        core_actions = QHBoxLayout()
        self._launch_button = QPushButton("拉起渲染端")
        self._launch_button.clicked.connect(self._launch_core)
        self._restart_button = QPushButton("重启渲染端")
        self._restart_button.clicked.connect(self._restart_core)
        core_actions.addWidget(self._launch_button)
        core_actions.addWidget(self._restart_button)
        connection_form.addRow(core_actions)
        layout.addWidget(connection_group)

        world_group = QGroupBox("世界")
        world_row = QHBoxLayout(world_group)
        self._world_combo = QComboBox()
        self._refresh_worlds()
        self._change_world_button = QPushButton("切换世界")
        self._change_world_button.clicked.connect(self._change_world)
        self._refresh_world_button = QPushButton("刷新列表")
        self._refresh_world_button.clicked.connect(self._refresh_worlds)
        world_row.addWidget(self._world_combo, 1)
        world_row.addWidget(self._change_world_button)
        world_row.addWidget(self._refresh_world_button)
        layout.addWidget(world_group)

        package_group = QGroupBox("纹理包")
        package_row = QHBoxLayout(package_group)
        self._texture_pack_combo = QComboBox()
        self._refresh_texture_packs()
        self._change_texture_pack_button = QPushButton("切换纹理包")
        self._change_texture_pack_button.clicked.connect(self._change_texture_pack)
        package_row.addWidget(self._texture_pack_combo, 1)
        package_row.addWidget(self._change_texture_pack_button)
        layout.addWidget(package_group)

        settings_group = QGroupBox("渲染器设置")
        settings_layout = QVBoxLayout(settings_group)
        self._editing_checkbox = QCheckBox("编辑模式")
        self._translucent_checkbox = QCheckBox("允许半透明")
        self._smooth_checkbox = QCheckBox("启用平滑光照")
        self._animation_checkbox = QCheckBox("启用动画效果")
        self._always_on_top_checkbox = QCheckBox("渲染器窗口置顶")
        self._display_combo = QComboBox()
        self._display_combo.setToolTip(
            "把世界投到哪块屏幕上（多显示器时用来放到副屏）。"
            "选择后渲染端立即把窗口移到该屏并按原来的对齐方式重新落位。"
        )
        self._display_hint = QLabel("")
        self._display_hint.setVisible(False)
        self._display_hint.setStyleSheet("color: #555;")
        self._hardware_accel_checkbox = QCheckBox("启用硬件加速 (OpenGL)")
        self._hardware_accel_checkbox.setToolTip(
            "切换渲染后端。修改后需要重启渲染端才会生效。"
        )
        self._hardware_accel_hint = QLabel("")
        self._hardware_accel_hint.setVisible(False)
        self._hardware_accel_hint.setStyleSheet("color: #b26a00;")
        self._gpu_adapter_combo = QComboBox()
        self._gpu_adapter_combo.setToolTip(
            "选择渲染端优先使用的显卡。"
            "Windows 的按应用显卡偏好只有“高性能/省电”两档，实际生效需重启渲染端或在系统"
            "“设置 → 系统 → 显示 → 显示卡”里确认。"
        )
        self._gpu_adapter_combo.setVisible(False)
        self._gpu_adapters = []
        self._display_entries = []
        self._gpu_active_label = QLabel("")
        self._gpu_active_label.setVisible(False)
        self._gpu_active_label.setStyleSheet("color: #555;")
        self._connected_textures_checkbox = QCheckBox("启用连接纹理 (玻璃消边)")
        self._connected_textures_checkbox.setToolTip(
            "开启后玻璃 / 染色玻璃 / 玻璃板使用自动生成的消边贴图；"
            "栅栏与墙的横杆柱体不受此开关影响。修改后需要重启渲染端才会生效。"
        )
        self._connected_textures_hint = QLabel("")
        self._connected_textures_hint.setVisible(False)
        self._connected_textures_hint.setStyleSheet("color: #b26a00;")
        self._lighting_checkbox = QCheckBox("启用光照 (仅 OpenGL)")
        self._lighting_checkbox.setToolTip(
            "光照图会按火把等光源计算方块明暗（天光从顶部漏入）。"
            "该开关跟随“启用平滑光照”：平滑光照关闭时不计算光照，画面回到纯平涂。"
            "仅在 OpenGL 后端生效，GDI+ 后端会自动忽略。"
        )
        self._lighting_hint = QLabel("")
        self._lighting_hint.setVisible(False)
        self._lighting_hint.setStyleSheet("color: #b26a00;")
        self._particles_checkbox = QCheckBox("启用粒子效果")
        self._particle_overflow_checkbox = QCheckBox("粒子可飘出世界")
        self._particle_overflow_checkbox.setToolTip(
            "开启后渲染窗口会按粒子的最坏活动范围向外扩一圈：世界外只有粒子，"
            "背景透明，粒子碰到窗口边界即停住再淡出。修改后需要重启渲染端才会生效。"
            "GDI+ 后端不支持，会自动按关闭处理。"
        )
        self._particle_overflow_hint = QLabel("")
        self._particle_overflow_hint.setVisible(False)
        self._particle_overflow_hint.setStyleSheet("color: #b26a00;")
        self._block_sounds_checkbox = QCheckBox("破坏/放置音效")
        self._block_sounds_checkbox.setToolTip(
            "破坏或放置方块时播放对应材质的音效（随机变调）。"
            "方块没有音效分组时使用石头音效。修改后即时生效，不需要重启渲染端。"
        )
        self._reset_edit_button_button = QPushButton("重置编辑开关")
        self._reset_edit_button_button.setToolTip(
            "把编辑模式开关恢复到锁定按钮左侧的默认位置，并将按钮图标重置为钻石镐。"
        )
        self._reset_edit_button_button.clicked.connect(self._reset_edit_switch)
        self._block_sounds_hint = QLabel("")
        self._block_sounds_hint.setVisible(False)
        self._block_sounds_hint.setStyleSheet("color: #b26a00;")
        self._particle_quality_input = QSpinBox()
        self._particle_quality_input.setRange(1, 3)
        self._particle_quality_input.setValue(self._settings["ParticleQuality"])
        self._frame_rate_slider = QSlider(Qt.Orientation.Horizontal)
        self._frame_rate_slider.setRange(FRAME_RATE_MIN, FRAME_RATE_MAX)
        self._frame_rate_slider.setTickPosition(QSlider.TickPosition.TicksBelow)
        self._frame_rate_slider.setTickInterval(15)
        self._frame_rate_slider.setToolTip(
            "连续渲染（粒子/动画/图层渐变）的帧率上限，滑到最右即不限制。"
        )
        self._frame_rate_label = QLabel("")
        self._frame_rate_label.setMinimumWidth(64)
        self._ui_scale_slider = QSlider(Qt.Orientation.Horizontal)
        self._ui_scale_slider.setRange(UI_SCALE_MIN_PERCENT, UI_SCALE_MAX_PERCENT)
        self._ui_scale_slider.setSingleStep(5)
        self._ui_scale_slider.setPageStep(10)
        self._ui_scale_slider.setTickPosition(QSlider.TickPosition.TicksBelow)
        self._ui_scale_slider.setTickInterval(25)
        self._ui_scale_slider.setToolTip(
            "调整主程序（物品栏、快捷栏等）的 UI 尺寸，范围 50%~200%。"
            "拖动后立即生效并写入 GlobalConfig.json。"
        )
        initial_ui_scale = self._settings.get("UiScale", 1.0)
        try:
            initial_percent = int(round(float(initial_ui_scale) * 100))
        except (TypeError, ValueError):
            initial_percent = 100
        self._ui_scale_slider.setValue(
            max(UI_SCALE_MIN_PERCENT, min(UI_SCALE_MAX_PERCENT, initial_percent))
        )
        self._ui_scale_label = QLabel("")
        self._ui_scale_label.setMinimumWidth(56)
        self._update_ui_scale_label(initial_ui_scale)
        self._overlay_interval_combo = QComboBox()
        for overlay_label, overlay_value in HOTBAR_OVERLAY_INTERVAL_OPTIONS:
            self._overlay_interval_combo.addItem(overlay_label, overlay_value)
        self._overlay_interval_combo.setToolTip(
            "编辑模式下快捷栏悬浮窗跟随鼠标的刷新间隔。"
            "8ms 最高精度，16ms 均衡，33ms 更省 CPU；修改即时生效。"
        )
        overlay_interval_index = self._overlay_interval_combo.findData(
            self._settings.get("HotbarOverlayIntervalMs", 8)
        )
        self._overlay_interval_combo.setCurrentIndex(max(0, overlay_interval_index))
        self._editing_checkbox.setChecked(self._settings["IsEditing"])
        self._translucent_checkbox.setChecked(self._settings["IsAllowTranslucent"])
        self._smooth_checkbox.setChecked(self._settings["IsAllowSmooth"])
        self._animation_checkbox.setChecked(self._settings["IsAllowAnimation"])
        self._always_on_top_checkbox.setChecked(self._settings["IsAlwaysOnTop"])
        self._hardware_accel_checkbox.setChecked(
            bool(self._settings.get("UseHardwareAcceleration", True))
        )
        self._connected_textures_checkbox.setChecked(
            bool(self._settings.get("UseConnectedTextures", True))
        )
        self._lighting_checkbox.setChecked(
            bool(self._settings.get("UseLighting", True))
        )
        initial_limit = int(self._settings.get("FrameRateLimit", 60))
        self._frame_rate_slider.setValue(
            FRAME_RATE_MAX if initial_limit <= 0 else max(FRAME_RATE_MIN, min(FRAME_RATE_MAX - 1, initial_limit))
        )
        self._update_frame_rate_label(initial_limit)
        self._particles_checkbox.setChecked(self._settings["IsAllowParticles"])
        self._particle_overflow_checkbox.setChecked(
            bool(self._settings.get("ParticleOverflow", True))
        )
        self._block_sounds_checkbox.setChecked(
            bool(self._settings.get("UseBlockSounds", True))
        )
        self._editing_checkbox.toggled.connect(self._set_editing)
        self._translucent_checkbox.toggled.connect(self._set_translucent)
        self._smooth_checkbox.toggled.connect(self._set_smooth)
        self._smooth_checkbox.toggled.connect(self._update_lighting_enabled)
        self._animation_checkbox.toggled.connect(self._set_animation)
        self._always_on_top_checkbox.toggled.connect(self._toggle_top)
        self._display_combo.currentIndexChanged.connect(self._set_display)
        self._hardware_accel_checkbox.toggled.connect(self._set_hardware_acceleration)
        self._hardware_accel_checkbox.toggled.connect(self._update_gpu_adapter_visibility)
        self._gpu_adapter_combo.currentIndexChanged.connect(self._set_gpu_adapter)
        self._connected_textures_checkbox.toggled.connect(self._set_connected_textures)
        self._lighting_checkbox.toggled.connect(self._set_lighting)
        self._particles_checkbox.toggled.connect(self._set_particles)
        self._particle_quality_input.valueChanged.connect(self._set_particles)
        self._particle_overflow_checkbox.toggled.connect(self._set_particle_overflow)
        self._block_sounds_checkbox.toggled.connect(self._set_block_sounds)
        self._frame_rate_slider.valueChanged.connect(self._set_frame_rate_limit)
        self._ui_scale_slider.valueChanged.connect(self._set_ui_scale)
        self._overlay_interval_combo.currentIndexChanged.connect(
            self._set_overlay_interval
        )
        editing_row = QHBoxLayout()
        editing_row.addWidget(self._editing_checkbox)
        editing_row.addStretch(1)
        editing_row.addWidget(self._reset_edit_button_button)
        settings_layout.addLayout(editing_row)
        settings_layout.addWidget(self._translucent_checkbox)
        settings_layout.addWidget(self._smooth_checkbox)
        settings_layout.addWidget(self._animation_checkbox)
        settings_layout.addWidget(self._always_on_top_checkbox)
        display_row = QHBoxLayout()
        display_row.addWidget(QLabel("播放显示器"))
        display_row.addWidget(self._display_combo, 1)
        settings_layout.addLayout(display_row)
        settings_layout.addWidget(self._display_hint)
        settings_layout.addWidget(self._hardware_accel_checkbox)
        settings_layout.addWidget(self._hardware_accel_hint)
        settings_layout.addWidget(self._gpu_adapter_combo)
        settings_layout.addWidget(self._gpu_active_label)
        settings_layout.addWidget(self._connected_textures_checkbox)
        settings_layout.addWidget(self._connected_textures_hint)
        settings_layout.addWidget(self._lighting_checkbox)
        settings_layout.addWidget(self._lighting_hint)
        particle_row = QHBoxLayout()
        particle_row.addWidget(self._particles_checkbox)
        particle_row.addWidget(QLabel("粒子质量"))
        particle_row.addWidget(self._particle_quality_input)
        particle_row.addStretch(1)
        settings_layout.addLayout(particle_row)
        settings_layout.addWidget(self._particle_overflow_checkbox)
        settings_layout.addWidget(self._particle_overflow_hint)
        settings_layout.addWidget(self._block_sounds_checkbox)
        settings_layout.addWidget(self._block_sounds_hint)

        frame_rate_row = QHBoxLayout()
        frame_rate_row.addWidget(QLabel("帧率上限"))
        frame_rate_row.addWidget(self._frame_rate_slider, 1)
        frame_rate_row.addWidget(self._frame_rate_label)
        settings_layout.addLayout(frame_rate_row)

        overlay_interval_row = QHBoxLayout()
        overlay_interval_row.addWidget(QLabel("编辑悬浮窗跟随间隔"))
        overlay_interval_row.addWidget(self._overlay_interval_combo, 1)
        settings_layout.addLayout(overlay_interval_row)

        ui_scale_row = QHBoxLayout()
        ui_scale_row.addWidget(QLabel("主程序 UI 尺寸"))
        ui_scale_row.addWidget(self._ui_scale_slider, 1)
        ui_scale_row.addWidget(self._ui_scale_label)
        settings_layout.addLayout(ui_scale_row)

        self._tint_checkbox = QCheckBox("启用全局着色")
        self._tint_checkbox.setChecked(self._settings["IsAllowTint"])
        self._tint_mode_combo = QComboBox()
        for label, mode in TINT_MODE_OPTIONS:
            self._tint_mode_combo.addItem(label, mode)
        tint_mode_index = self._tint_mode_combo.findData(self._settings["TintMode"])
        self._tint_mode_combo.setCurrentIndex(max(0, tint_mode_index))
        self._tint_checkbox.toggled.connect(self._set_tint_settings)
        self._tint_mode_combo.currentIndexChanged.connect(self._set_tint_settings)
        tint_row = QHBoxLayout()
        tint_row.addWidget(self._tint_checkbox)
        tint_row.addWidget(QLabel("着色模式"))
        tint_row.addWidget(self._tint_mode_combo, 1)
        settings_layout.addLayout(tint_row)

        self._tint_gradient_widget = QWidget()
        gradient_layout = QGridLayout(self._tint_gradient_widget)
        gradient_layout.setContentsMargins(0, 0, 0, 0)
        gradient_layout.setColumnStretch(1, 1)
        self._tint_gradient_controls = {}
        row = 0
        for key, title in (("start", "下限（左下）"), ("end", "上限（右上）")):
            swatch = QLabel()
            swatch.setFixedSize(36, 20)
            hex_input = QLineEdit()
            hex_input.setMaxLength(7)
            hex_input.setFixedWidth(90)
            hex_input.editingFinished.connect(
                lambda k=key: self._on_tint_hex_committed(k)
            )
            hue_slider = QSlider(Qt.Horizontal)
            hue_slider.setRange(0, 359)
            hue_slider.setToolTip("色相")
            hue_slider.setStyleSheet(HUE_SLIDER_STYLE)
            hue_slider.valueChanged.connect(
                lambda value, k=key: self._on_tint_hue_changed(k, value)
            )
            saturation_slider = QSlider(Qt.Horizontal)
            saturation_slider.setRange(0, 255)
            saturation_slider.setToolTip("饱和度（0 为灰，255 为最鲜艳）")
            saturation_slider.valueChanged.connect(
                lambda value, k=key: self._on_tint_saturation_changed(k, value)
            )
            alpha_slider = QSlider(Qt.Horizontal)
            alpha_slider.setRange(0, 255)
            alpha_slider.setToolTip("透明度（0 完全透明，255 不透明）")
            alpha_slider.valueChanged.connect(
                lambda value, k=key: self._on_tint_alpha_changed(k, value)
            )
            gradient_layout.addWidget(QLabel(title), row, 0)
            header = QHBoxLayout()
            header.setContentsMargins(0, 0, 0, 0)
            header.addWidget(swatch)
            header.addWidget(hex_input)
            header.addStretch(1)
            gradient_layout.addLayout(header, row, 1)
            gradient_layout.addWidget(QLabel("色相"), row + 1, 0)
            gradient_layout.addWidget(hue_slider, row + 1, 1)
            gradient_layout.addWidget(QLabel("饱和度"), row + 2, 0)
            gradient_layout.addWidget(saturation_slider, row + 2, 1)
            gradient_layout.addWidget(QLabel("透明度"), row + 3, 0)
            gradient_layout.addWidget(alpha_slider, row + 3, 1)
            self._tint_gradient_controls[key] = (
                swatch,
                hex_input,
                hue_slider,
                saturation_slider,
                alpha_slider,
            )
            row += 4
        self._apply_tint_gradient_controls(
            self._settings["TintGradientStartColor"],
            self._settings["TintGradientEndColor"],
            self._settings["TintGradientStartAlpha"],
            self._settings["TintGradientEndAlpha"],
        )
        settings_layout.addWidget(self._tint_gradient_widget)
        self._update_tint_gradient_visibility()

        tint_hint = QLabel(
            "自定义渐变由下方的上下限颜色（色相/饱和度/透明度）决定，"
            "渲染中从世界左下角过渡到右上角。"
        )
        tint_hint.setWordWrap(True)
        settings_layout.addWidget(tint_hint)

        zoom_row = QHBoxLayout()
        zoom_row.addWidget(QLabel("世界缩放"))
        self._zoom_input = QDoubleSpinBox()
        self._zoom_input.setRange(0.25, 8.0)
        self._zoom_input.setSingleStep(0.1)
        self._zoom_input.setDecimals(2)
        self._zoom_input.setValue(self._load_world_zoom(self._selected_world))
        self._apply_zoom_button = QPushButton("应用缩放")
        self._apply_zoom_button.clicked.connect(self._set_zoom)
        zoom_row.addWidget(self._zoom_input)
        zoom_row.addWidget(self._apply_zoom_button)
        zoom_row.addStretch(1)
        settings_layout.addLayout(zoom_row)
        layout.addWidget(settings_group)

        smooth_settings_group = QGroupBox("平滑光照参数")
        smooth_settings_form = QFormLayout(smooth_settings_group)
        self._smooth_setting_sliders = {}
        self._smooth_setting_value_labels = {}
        self._add_smooth_setting_slider(smooth_settings_form, "ShadowWidth", "阴影宽度")
        self._add_smooth_setting_slider(smooth_settings_form, "Softness", "柔和度")
        self._add_smooth_setting_slider(smooth_settings_form, "CornerWeight", "墙角权重")
        self._add_smooth_setting_slider(smooth_settings_form, "Opacity", "阴影浓度")
        self._shadow_preset_combo = QComboBox()
        for label, preset in SHADOW_PRESET_OPTIONS:
            self._shadow_preset_combo.addItem(label, preset)
        self._shadow_preset_combo.currentIndexChanged.connect(self._on_shadow_preset_changed)
        smooth_settings_form.addRow("Alpha 挡位", self._shadow_preset_combo)

        self._custom_alpha_widget = QWidget()
        custom_alpha_layout = QVBoxLayout(self._custom_alpha_widget)
        custom_alpha_layout.setContentsMargins(0, 0, 0, 0)
        custom_alpha_input_row = QHBoxLayout()
        self._custom_alpha_inputs = []
        for index, value in enumerate(self._smooth_settings["CustomAlphas"], start=1):
            custom_alpha_input_row.addWidget(QLabel(f"{index}:"))
            alpha_input = QSpinBox()
            alpha_input.setRange(0, 255)
            alpha_input.setValue(value)
            alpha_input.valueChanged.connect(self._on_custom_alpha_changed)
            custom_alpha_input_row.addWidget(alpha_input)
            self._custom_alpha_inputs.append(alpha_input)
        custom_alpha_layout.addLayout(custom_alpha_input_row)
        self._custom_alpha_error_label = QLabel("")
        custom_alpha_layout.addWidget(self._custom_alpha_error_label)
        smooth_settings_form.addRow("自定义 Alpha", self._custom_alpha_widget)
        self._update_custom_alpha_visibility()

        self._load_smooth_defaults_button = QPushButton("载入推荐默认值")
        self._load_smooth_defaults_button.clicked.connect(self._load_smooth_defaults)
        smooth_settings_form.addRow(self._load_smooth_defaults_button)
        layout.addWidget(smooth_settings_group)
        layout.addStretch(1)
        control_scroll = QScrollArea()
        control_scroll.setWidgetResizable(True)
        control_scroll.setWidget(control_page)
        tabs.addTab(control_scroll, "控制台")

        editor_page = QWidget()
        editor_layout = QVBoxLayout(editor_page)
        create_group = QGroupBox("创建世界")
        create_form = QFormLayout(create_group)
        self._new_world_name_input = QLineEdit("NewWorld")
        self._new_world_width_input = QSpinBox()
        self._new_world_width_input.setRange(1, 256)
        self._new_world_width_input.setValue(16)
        self._new_world_height_input = QSpinBox()
        self._new_world_height_input.setRange(1, 256)
        self._new_world_height_input.setValue(16)
        self._new_world_layers_input = QSpinBox()
        self._new_world_layers_input.setRange(1, 32)
        self._new_world_layers_input.setValue(5)
        create_form.addRow("世界名称", self._new_world_name_input)
        create_form.addRow("宽度", self._new_world_width_input)
        create_form.addRow("高度", self._new_world_height_input)
        create_form.addRow("层数", self._new_world_layers_input)
        self._create_world_button = QPushButton("创建世界")
        self._create_world_button.clicked.connect(self._create_world)
        create_form.addRow(self._create_world_button)
        editor_layout.addWidget(create_group)

        block_group = QGroupBox("设置方块")
        block_form = QFormLayout(block_group)
        self._edit_world_combo = QComboBox()
        self._refresh_world_editor_worlds()
        self._edit_world_combo.currentTextChanged.connect(
            self._update_block_coordinate_ranges
        )
        self._block_x_input = QSpinBox()
        self._block_y_input = QSpinBox()
        self._block_z_input = QSpinBox()
        for coordinate_input in (
            self._block_x_input,
            self._block_y_input,
            self._block_z_input,
        ):
            coordinate_input.setRange(0, 4095)
        self._block_tag_combo = QComboBox()
        self._block_tag_combo.addItem("全部标签", None)
        self._block_tag_combo.currentIndexChanged.connect(self._filter_block_options)
        self._block_id_combo = QComboBox()
        self._block_id_input = QLineEdit()
        self._block_id_input.setPlaceholderText("可输入命名空间 ID，例如 minecraft:stone")
        self._load_whole_block_options()
        self._block_state_option_combo = QComboBox()
        self._block_state_input = QLineEdit()
        self._block_state_input.setPlaceholderText(
            '例如：{"facing":"north","part":"foot"} 或 {"axis":"x"}'
        )
        self._color_block_checkbox = QCheckBox("纯色方块（color:RRGGBB）")
        self._color_block_checkbox.setToolTip(
            "勾选后，“设置方块 / 放置 / 填充”和快捷栏同步都使用纯色方块。"
        )
        self._color_hex_input = QLineEdit("000000")
        self._color_hex_input.setPlaceholderText("RRGGBB，例如 000000")
        self._color_hex_input.setMaxLength(7)
        self._color_pick_button = QPushButton("选择颜色…")
        self._color_preview = QLabel()
        self._color_preview.setFixedSize(32, 20)
        color_row = QHBoxLayout()
        color_row.setContentsMargins(0, 0, 0, 0)
        color_row.addWidget(QLabel("#"))
        color_row.addWidget(self._color_hex_input, 1)
        color_row.addWidget(self._color_preview)
        color_row.addWidget(self._color_pick_button)
        self._color_style_combo = QComboBox()
        for color_style_label, color_style_value in COLOR_BLOCK_STYLES:
            self._color_style_combo.addItem(color_style_label, color_style_value)
        self._color_facing_combo = QComboBox()
        for color_facing_label, color_facing_value in COLOR_BLOCK_FACINGS:
            self._color_facing_combo.addItem(color_facing_label, color_facing_value)
        self._color_facing_combo.setCurrentIndex(1)
        self._color_brightness_spin = QSpinBox()
        self._color_brightness_spin.setRange(0, 15)
        self._color_brightness_spin.setValue(0)
        self._color_brightness_spin.setSuffix(" / 15")
        self._color_transparent_checkbox = QCheckBox("透明（半透明渲染、不挡光、不投射阴影）")
        self._color_block_hint = QLabel(
            "纯色方块 State：style / facing / brightness / istransparent。"
            "亮度 > 0 时作为方块光源；istransparent=true 时以 50% 不透明度渲染；"
            "勾选纯色后，原有方块选择与状态 JSON 控件暂时禁用。"
        )
        self._color_block_hint.setWordWrap(True)
        self._color_block_hint.setStyleSheet("color: #555;")
        self._working_state_checkbox = QCheckBox(
            "工作/燃烧中（熔炉、烟熏炉、高炉、篝火和灵魂篝火；设置 lit 状态）"
        )
        self._working_state_checkbox.toggled.connect(
            self._set_working_state
        )
        self._door_open_combo = QComboBox()
        self._door_open_combo.addItem("关闭", "false")
        self._door_open_combo.addItem("打开", "true")
        self._door_facing_combo = QComboBox()
        self._door_facing_combo.addItem("左向（铰链在左）", "left")
        self._door_facing_combo.addItem("右向（铰链在右）", "right")
        self._door_inside_combo = QComboBox()
        self._door_inside_combo.addItem("外侧（正面朝外）", "false")
        self._door_inside_combo.addItem("内侧（正面朝内，关闭时压暗）", "true")
        for _combo in (
            self._door_open_combo,
            self._door_facing_combo,
            self._door_inside_combo,
        ):
            _combo.currentIndexChanged.connect(self._set_door_state)
        door_row = QHBoxLayout()
        door_row.addWidget(QLabel("门 / 活板门"))
        door_row.addWidget(self._door_open_combo)
        door_row.addWidget(self._door_facing_combo)
        door_row.addWidget(self._door_inside_combo)
        door_row.addStretch(1)
        self._door_hint = QLabel(
            "仅对门与活板门生效：会写进状态 JSON 的 open / facing / inside（同名键由下拉决定）。"
            "关闭时画完整面，打开时只留铰链侧 2px：门是竖条（铰链分左/右），"
            "活板门是横条（铰链分上/下）。门占上下两格，活板门只占一格。"
        )
        self._door_hint.setWordWrap(True)
        self._door_hint.setStyleSheet("color: #555;")
        self._door_hint.setVisible(False)
        self._block_state_input.textChanged.connect(
            self._sync_working_state_checkbox
        )
        self._block_state_input.textChanged.connect(self._sync_door_controls)
        self._load_functional_state_options()
        self._block_id_combo.currentIndexChanged.connect(self._refresh_state_options)
        self._block_id_input.textChanged.connect(self._refresh_state_options)
        self._block_state_option_combo.currentIndexChanged.connect(self._apply_state_option)
        self._refresh_state_options()
        self._color_block_checkbox.toggled.connect(self._on_color_block_mode_toggled)
        self._color_hex_input.textChanged.connect(self._on_color_hex_changed)
        self._color_pick_button.clicked.connect(self._pick_color_block_color)
        self._color_style_combo.currentIndexChanged.connect(self._on_color_style_changed)
        self._force_block_checkbox = QCheckBox("强制覆盖已有方块")
        self._layer_lock_checkbox = QCheckBox("锁定图层编辑（仅操作该 Z 层）")
        self._layer_lock_z = QSpinBox()
        self._layer_lock_z.setRange(0, 4095)
        self._layer_lock_checkbox.toggled.connect(self._on_layer_lock_toggled)
        self._layer_lock_z.valueChanged.connect(self._on_layer_lock_changed)
        layer_lock_row = QHBoxLayout()
        layer_lock_row.addWidget(self._layer_lock_checkbox)
        layer_lock_row.addWidget(QLabel("图层 Z"))
        layer_lock_row.addWidget(self._layer_lock_z)
        layer_lock_row.addStretch(1)
        self._update_block_coordinate_ranges(self._edit_world_combo.currentText())
        block_form.addRow("世界", self._edit_world_combo)
        block_form.addRow("X", self._block_x_input)
        block_form.addRow("Y", self._block_y_input)
        block_form.addRow("Z", self._block_z_input)
        block_form.addRow("标签筛选", self._block_tag_combo)
        block_form.addRow("方块", self._block_id_combo)
        block_form.addRow("方块 ID 输入", self._block_id_input)
        block_form.addRow(self._color_block_checkbox)
        block_form.addRow("纯色颜色", color_row)
        block_form.addRow("纯色样式", self._color_style_combo)
        block_form.addRow("纯色朝向", self._color_facing_combo)
        block_form.addRow("发光等级", self._color_brightness_spin)
        block_form.addRow(self._color_transparent_checkbox)
        block_form.addRow(self._color_block_hint)
        block_form.addRow("属性预设", self._block_state_option_combo)
        block_form.addRow("状态 JSON", self._block_state_input)
        block_form.addRow(self._working_state_checkbox)
        block_form.addRow(door_row)
        block_form.addRow(self._door_hint)
        block_form.addRow(self._force_block_checkbox)
        block_form.addRow(layer_lock_row)
        self._set_block_button = QPushButton("设置方块")
        self._set_block_button.clicked.connect(self._set_block)
        self._place_block_button = QPushButton("顶层放置")
        self._place_block_button.clicked.connect(self._place_block)
        self._break_block_button = QPushButton("拆除顶层")
        self._break_block_button.clicked.connect(self._break_block)
        block_actions = QHBoxLayout()
        block_actions.addWidget(self._set_block_button)
        block_actions.addWidget(self._place_block_button)
        block_actions.addWidget(self._break_block_button)
        block_form.addRow(block_actions)
        editor_layout.addWidget(block_group)

        fill_group = QGroupBox("范围填充")
        fill_form = QFormLayout(fill_group)
        self._fill_x_start = QSpinBox()
        self._fill_x_end = QSpinBox()
        self._fill_y_start = QSpinBox()
        self._fill_y_end = QSpinBox()
        self._fill_z_start = QSpinBox()
        self._fill_z_end = QSpinBox()
        for coordinate_input in (
            self._fill_x_start,
            self._fill_x_end,
            self._fill_y_start,
            self._fill_y_end,
            self._fill_z_start,
            self._fill_z_end,
        ):
            coordinate_input.setRange(0, 4095)
        x_range = QHBoxLayout()
        x_range.addWidget(self._fill_x_start)
        x_range.addWidget(QLabel("至"))
        x_range.addWidget(self._fill_x_end)
        y_range = QHBoxLayout()
        y_range.addWidget(self._fill_y_start)
        y_range.addWidget(QLabel("至"))
        y_range.addWidget(self._fill_y_end)
        z_range = QHBoxLayout()
        z_range.addWidget(self._fill_z_start)
        z_range.addWidget(QLabel("至"))
        z_range.addWidget(self._fill_z_end)
        fill_form.addRow("X 范围", x_range)
        fill_form.addRow("Y 范围", y_range)
        fill_form.addRow("Z 范围", z_range)
        self._fill_blocks_button = QPushButton("填充选定方块")
        self._fill_blocks_button.clicked.connect(self._fill_blocks)
        fill_form.addRow(self._fill_blocks_button)
        editor_layout.addWidget(fill_group)

        layer_group = QGroupBox("图层操作")
        layer_form = QFormLayout(layer_group)
        self._copy_source_layer = QSpinBox()
        self._copy_target_layer = QSpinBox()
        for layer_input in (self._copy_source_layer, self._copy_target_layer):
            layer_input.setRange(0, 4095)
        layer_row = QHBoxLayout()
        layer_row.addWidget(QLabel("复制"))
        layer_row.addWidget(self._copy_source_layer)
        layer_row.addWidget(QLabel("到"))
        layer_row.addWidget(self._copy_target_layer)
        self._copy_layer_button = QPushButton("复制图层")
        self._copy_layer_button.clicked.connect(self._copy_layer)
        layer_row.addWidget(self._copy_layer_button)
        layer_form.addRow("图层", layer_row)
        self._add_layer_button = QPushButton("添加一层")
        self._add_layer_button.clicked.connect(self._add_layer)
        layer_form.addRow(self._add_layer_button)
        editor_layout.addWidget(layer_group)

        origin_group = QGroupBox("世界原点")
        origin_form = QFormLayout(origin_group)
        self._origin_x_input = QSpinBox()
        self._origin_y_input = QSpinBox()
        self._origin_x_input.setRange(-100000, 100000)
        self._origin_y_input.setRange(-100000, 100000)
        self._origin_mode_x_combo = QComboBox()
        self._origin_mode_y_combo = QComboBox()
        for combo in (self._origin_mode_x_combo, self._origin_mode_y_combo):
            combo.addItem("起始边", 0)
            combo.addItem("居中", 1)
            combo.addItem("结束边", 2)
        origin_position = QHBoxLayout()
        origin_position.addWidget(QLabel("X 偏移"))
        origin_position.addWidget(self._origin_x_input)
        origin_position.addWidget(QLabel("Y 偏移"))
        origin_position.addWidget(self._origin_y_input)
        origin_form.addRow("偏移量", origin_position)
        origin_modes = QHBoxLayout()
        origin_modes.addWidget(QLabel("水平锚点"))
        origin_modes.addWidget(self._origin_mode_x_combo)
        origin_modes.addWidget(QLabel("垂直锚点"))
        origin_modes.addWidget(self._origin_mode_y_combo)
        origin_form.addRow("锚点模式", origin_modes)
        self._set_origin_button = QPushButton("应用世界原点")
        self._set_origin_button.clicked.connect(self._set_world_origin)
        origin_form.addRow(self._set_origin_button)
        editor_layout.addWidget(origin_group)

        rename_group = QGroupBox("重命名世界")
        rename_form = QFormLayout(rename_group)
        self._rename_world_input = QLineEdit()
        self._rename_world_input.setPlaceholderText("新世界名称")
        self._rename_world_button = QPushButton("重命名")
        self._rename_world_button.clicked.connect(self._rename_world)
        rename_row = QHBoxLayout()
        rename_row.addWidget(self._rename_world_input, 1)
        rename_row.addWidget(self._rename_world_button)
        rename_form.addRow("当前选中的世界", rename_row)
        editor_layout.addWidget(rename_group)

        self._update_block_coordinate_ranges(self._edit_world_combo.currentText())
        editor_layout.addStretch(1)
        editor_scroll = QScrollArea()
        editor_scroll.setWidgetResizable(True)
        editor_scroll.setWidget(editor_page)
        tabs.addTab(editor_scroll, "世界编辑")

        import_page = _DropPanel()
        import_page.filesDropped.connect(self._on_import_files_dropped)
        import_layout = QVBoxLayout(import_page)

        vanilla_group = QGroupBox("原版资源（.minecraft）")
        vanilla_form = QFormLayout(vanilla_group)
        vanilla_row = QHBoxLayout()
        self._vanilla_root_input = QLineEdit()
        self._vanilla_root_input.setPlaceholderText(r"选择 .minecraft 文件夹，例如 D:\.minecraft")
        self._vanilla_root_input.textChanged.connect(self._on_vanilla_root_text_changed)
        self._vanilla_browse_button = QPushButton("浏览…")
        self._vanilla_browse_button.clicked.connect(self._browse_vanilla_root)
        vanilla_row.addWidget(self._vanilla_root_input, 1)
        vanilla_row.addWidget(self._vanilla_browse_button)
        vanilla_form.addRow(".minecraft 文件夹", vanilla_row)

        self._vanilla_versions_combo = QComboBox()
        self._vanilla_versions_combo.currentTextChanged.connect(self._on_vanilla_version_changed)
        vanilla_form.addRow("游戏版本", self._vanilla_versions_combo)

        self._vanilla_preview_label = QLabel("尚未选择 .minecraft 文件夹")
        self._vanilla_preview_label.setWordWrap(True)
        vanilla_form.addRow("识别结果", self._vanilla_preview_label)

        self._vanilla_output_label = QLabel("")
        self._vanilla_output_label.setWordWrap(True)
        vanilla_form.addRow("输出到", self._vanilla_output_label)

        self._vanilla_force_checkbox = QCheckBox("覆盖已存在文件（--force）")
        vanilla_form.addRow(self._vanilla_force_checkbox)

        self._vanilla_import_button = QPushButton("导入原版资源")
        self._vanilla_import_button.clicked.connect(self._import_vanilla_assets)
        self._vanilla_import_button.setEnabled(False)
        vanilla_form.addRow(self._vanilla_import_button)
        import_layout.addWidget(vanilla_group)

        pack_group = QGroupBox("资源包（zip / 解压目录）")
        pack_form = QFormLayout(pack_group)
        pack_row = QHBoxLayout()
        self._pack_path_input = _FileDropLineEdit()
        self._pack_path_input.setPlaceholderText("拖入资源包 zip，或点击浏览选择…")
        self._pack_path_input.textChanged.connect(self._on_pack_path_text_changed)
        self._pack_path_input.fileDropped.connect(self._on_pack_file_dropped)
        self._pack_browse_button = QPushButton("浏览…")
        self._pack_browse_button.clicked.connect(self._browse_pack_file)
        pack_row.addWidget(self._pack_path_input, 1)
        pack_row.addWidget(self._pack_browse_button)
        pack_form.addRow("资源包", pack_row)

        self._pack_preview_label = QLabel("尚未选择资源包（也可把 zip 直接拖进本页）")
        self._pack_preview_label.setWordWrap(True)
        pack_form.addRow("识别结果", self._pack_preview_label)

        self._pack_output_label = QLabel("")
        self._pack_output_label.setWordWrap(True)
        pack_form.addRow("输出到", self._pack_output_label)

        self._pack_force_checkbox = QCheckBox("覆盖已存在文件（--force）")
        pack_form.addRow(self._pack_force_checkbox)

        self._pack_import_button = QPushButton("导入资源包")
        self._pack_import_button.clicked.connect(self._import_pack_assets)
        self._pack_import_button.setEnabled(False)
        pack_form.addRow(self._pack_import_button)
        import_layout.addWidget(pack_group)

        log_group = QGroupBox("导入日志")
        log_layout = QVBoxLayout(log_group)
        self._import_log = QPlainTextEdit()
        self._import_log.setReadOnly(True)
        self._import_log.setPlaceholderText("导入输出会显示在这里")
        self._import_log.setMinimumHeight(160)
        log_layout.addWidget(self._import_log)
        import_layout.addWidget(log_group)
        import_layout.addStretch(1)

        import_scroll = QScrollArea()
        import_scroll.setWidgetResizable(True)
        import_scroll.setWidget(import_page)
        tabs.addTab(import_scroll, "资源导入")

        root_layout.addWidget(tabs)
        self._status_label = QLabel("等待连接渲染端")
        self._status_label.setWordWrap(True)
        root_layout.addWidget(self._status_label)

        self.setCentralWidget(central)

    # ---------- 资源导入（原版 .minecraft / 资源包） ----------

    def _relative_display(self, path):
        try:
            return str(Path(path).resolve().relative_to(Path(self._root).resolve()))
        except Exception:
            return str(path)

    def _append_import_log(self, text):
        self._import_log.appendPlainText(text)

    def _set_import_busy(self, busy):
        self._import_busy = bool(busy)
        vanilla_ready = (
            self._vanilla_preview is not None and self._vanilla_preview.valid and
            bool(self._vanilla_versions_combo.currentText().strip()))
        pack_ready = self._pack_preview is not None and self._pack_preview.valid
        self._vanilla_import_button.setEnabled(not self._import_busy and vanilla_ready)
        self._pack_import_button.setEnabled(not self._import_busy and pack_ready)
        for widget in (
            self._vanilla_root_input,
            self._vanilla_browse_button,
            self._vanilla_versions_combo,
            self._pack_path_input,
            self._pack_browse_button,
        ):
            widget.setEnabled(not self._import_busy)

    # --- 原版资源 ---

    def _browse_vanilla_root(self):
        start = self._vanilla_root_input.text().strip() or str(self._root)
        path = QFileDialog.getExistingDirectory(self, "选择 .minecraft 文件夹", start)
        if path:
            self._vanilla_root_input.setText(path)

    def _on_vanilla_root_text_changed(self, text):
        preview = asset_import.preview_vanilla(text.strip()) if text.strip() else None
        self._vanilla_preview = preview
        self._vanilla_versions_combo.blockSignals(True)
        self._vanilla_versions_combo.clear()
        if preview is not None and preview.valid:
            self._vanilla_versions_combo.addItems(preview.versions)
        self._vanilla_versions_combo.blockSignals(False)
        self._on_vanilla_version_changed(self._vanilla_versions_combo.currentText())

    def _on_vanilla_version_changed(self, version):
        preview = self._vanilla_preview
        version = (version or "").strip()
        if preview is None:
            self._vanilla_preview_label.setText("尚未选择 .minecraft 文件夹")
            self._vanilla_output_label.setText("")
            self._set_import_busy(self._import_busy)
            return
        if not preview.valid:
            self._vanilla_preview_label.setText(preview.message)
            self._vanilla_output_label.setText("")
            self._set_import_busy(self._import_busy)
            return
        if not version:
            self._vanilla_preview_label.setText(f"识别到 {len(preview.versions)} 个版本")
            self._vanilla_output_label.setText("")
            self._set_import_busy(self._import_busy)
            return

        info = asset_import.preview_vanilla_version(preview.mc_root, version)
        lines = [f"已识别 {len(preview.versions)} 个可提取版本，当前：{version}"]
        lines.append("  jar: " + (info.jar.name if info.jar else "未找到（无法提取）"))
        if info.assets_root is None:
            lines.append("  assets: 未找到（音效会被跳过）")
        else:
            scope = "版本隔离" if info.assets_isolated else "共享"
            lines.append(f"  assets: {self._relative_display(info.assets_root)}（{scope}）")
        lines.append("  index: " + (
            info.index_path.name if info.index_path else "未找到（音效会被跳过）"))
        lines.append("  objects: " + (
            "已找到" if info.objects_dir else "未找到（音效会被跳过）"))
        for note in info.notes:
            lines.append("  ! " + note)
        self._vanilla_preview_label.setText("\n".join(lines))
        self._vanilla_output_label.setText(
            self._relative_display(asset_import.vanilla_assets_dir(self._root)))
        self._set_import_busy(self._import_busy)

    def _import_vanilla_assets(self):
        preview = self._vanilla_preview
        if preview is None or not preview.valid:
            QMessageBox.warning(self, "原版资源导入", "请先选择有效的 .minecraft 文件夹。")
            return
        version = self._vanilla_versions_combo.currentText().strip()
        if not version:
            QMessageBox.warning(self, "原版资源导入", "请选择要提取的游戏版本。")
            return
        info = asset_import.preview_vanilla_version(preview.mc_root, version)
        if info.jar is None:
            QMessageBox.warning(self, "原版资源导入", f"版本 '{version}' 的 jar 不存在，无法提取。")
            return
        try:
            command = asset_import.build_vanilla_command(
                self._root, preview.mc_root, version,
                force=self._vanilla_force_checkbox.isChecked())
        except Exception as exc:
            QMessageBox.warning(self, "原版资源导入", str(exc))
            return
        out_root = asset_import.vanilla_pack_dir(self._root)
        self._start_import(
            "原版资源",
            f"版本 '{version}' → 材质包 '{asset_import.DEFAULT_VANILLA_PACK}'",
            command, out_root)

    # --- 资源包 ---

    def _browse_pack_file(self):
        start = self._pack_path_input.text().strip() or str(self._root)
        path, _ = QFileDialog.getOpenFileName(
            self, "选择资源包", start, "资源包 (*.zip);;所有文件 (*)")
        if path:
            self._pack_path_input.setText(path)

    def _on_pack_file_dropped(self, path):
        self._append_import_log(f"[拖入] {path}")

    def _on_pack_path_text_changed(self, text):
        preview = asset_import.preview_pack(text.strip(), self._root) if text.strip() else None
        self._pack_preview = preview
        if preview is None:
            self._pack_preview_label.setText("尚未选择资源包（也可把 zip 直接拖进本页）")
            self._pack_output_label.setText("")
        elif not preview.valid:
            self._pack_preview_label.setText(preview.message)
            self._pack_output_label.setText("")
        else:
            lines = [f"包名：{preview.name}", f"类型：{preview.kind}"]
            if preview.out_root is not None and Path(preview.out_root).exists():
                lines.append("目标目录已存在：不勾“覆盖已存在文件”时会跳过已有文件")
            self._pack_preview_label.setText("\n".join(lines))
            self._pack_output_label.setText(self._relative_display(preview.out_root))
        self._set_import_busy(self._import_busy)

    def _import_pack_assets(self):
        preview = self._pack_preview
        if preview is None or not preview.valid:
            QMessageBox.warning(self, "资源包导入", "请先选择有效的资源包（zip 或解压目录）。")
            return
        try:
            command = asset_import.build_pack_command(
                self._root, preview.path, force=self._pack_force_checkbox.isChecked())
        except Exception as exc:
            QMessageBox.warning(self, "资源包导入", str(exc))
            return
        self._start_import(
            "资源包",
            f"'{preview.name}' → {self._relative_display(preview.out_root)}",
            command, preview.out_root)

    def _on_import_files_dropped(self, paths):
        for raw in paths:
            if not raw:
                continue
            path = Path(raw)
            if path.is_dir() and (path / "versions").is_dir():
                self._vanilla_root_input.setText(str(path))
                self._append_import_log(f"[拖入] 识别到 .minecraft 文件夹：{path}")
                return
            self._pack_path_input.setText(str(path))
            self._append_import_log(f"[拖入] {path}")
            return

    # --- 公共：后台执行与日志 ---

    def _start_import(self, kind, label, command, out_root):
        if self._import_busy:
            self._set_status("已有导入任务在运行，请稍候", is_error=True)
            return
        self._set_import_busy(True)
        if not self._import_runner.start(
                command, cwd=self._root, out_root=out_root, kind=kind, label=label):
            self._set_import_busy(False)
            self._set_status("已有导入任务在运行，请稍候", is_error=True)
            return
        self._append_import_log("$ " + asset_import.format_command(command))
        self._set_status(f"正在导入{kind}：{label}")

    def _on_import_started(self, label):
        self._append_import_log(f"—— 开始：{label} ——")

    def _on_import_output(self, line):
        self._append_import_log(line)

    def _on_import_finished(self, result):
        description = asset_import.describe_exit(result.returncode)
        self._append_import_log(f"—— 结束：返回码 {result.returncode}（{description}） ——")
        self._append_import_log(f"输出目录：{result.out_root}")
        if result.ok:
            self._set_status(f"{result.kind}导入完成：{result.out_root}")
            self._append_import_log(
                "提示：新材质包需要重连/重启渲染端后才会出现在“纹理包”下拉列表里。")
        else:
            self._set_status(f"{result.kind}导入未完全成功：{description}", is_error=True)
        self._set_import_busy(False)

    def _on_import_failed(self, message):
        self._append_import_log(f"—— 失败：{message} ——")
        self._set_status(message, is_error=True)
        self._set_import_busy(False)

    def _add_smooth_setting_slider(self, form, key, title):
        _, minimum, maximum = SMOOTH_SETTING_BOUNDS[key]
        slider = QSlider(Qt.Orientation.Horizontal)
        slider.setRange(round(minimum * 100), round(maximum * 100))
        slider.setSingleStep(1)
        slider.setPageStep(5)
        slider.setTracking(True)
        slider.setValue(round(self._smooth_settings[key] * 100))

        value_label = QLabel(f"{self._smooth_settings[key]:.2f}")
        value_label.setMinimumWidth(48)
        value_label.setAlignment(Qt.AlignmentFlag.AlignRight | Qt.AlignmentFlag.AlignVCenter)

        row = QHBoxLayout()
        row.addWidget(slider, 1)
        row.addWidget(value_label)
        form.addRow(title, row)

        self._smooth_setting_sliders[key] = slider
        self._smooth_setting_value_labels[key] = value_label
        slider.valueChanged.connect(
            lambda value, setting=key: self._on_smooth_setting_changed(setting, value)
        )

    def _on_smooth_setting_changed(self, key, slider_value):
        previous_settings = self._smooth_settings.copy()
        value = slider_value / 100.0
        self._smooth_settings[key] = value
        self._smooth_setting_value_labels[key].setText(f"{value:.2f}")
        self._submit_smooth_settings(previous_settings)

    def _on_shadow_preset_changed(self, index):
        preset = self._shadow_preset_combo.itemData(index)
        if not isinstance(preset, str):
            return
        previous_settings = self._smooth_settings.copy()
        self._smooth_settings["ShadowPreset"] = preset
        self._update_custom_alpha_visibility()
        self._submit_smooth_settings(previous_settings)

    def _on_custom_alpha_changed(self, _value=None):
        custom_alphas = [alpha_input.value() for alpha_input in self._custom_alpha_inputs]
        if any(custom_alphas[index] >= custom_alphas[index + 1] for index in range(3)):
            self._custom_alpha_error_label.setText("请输入严格递增的四个 Alpha 值。")
            return

        self._custom_alpha_error_label.setText("")
        previous_settings = self._smooth_settings.copy()
        self._smooth_settings["CustomAlphas"] = custom_alphas
        self._submit_smooth_settings(previous_settings)

    def _update_custom_alpha_visibility(self):
        if not hasattr(self, "_custom_alpha_widget"):
            return
        is_custom = self._smooth_settings["ShadowPreset"] == "custom"
        self._custom_alpha_widget.setVisible(is_custom)

    def _submit_smooth_settings(self, previous_settings):
        if self._core_ready:
            self._send_command(
                {
                    "cmd": "setSmoothSettings",
                    "settings": self._smooth_settings.copy(),
                },
                await_broadcast="smoothSettingsChanged",
            )

    def _load_smooth_defaults(self):
        defaults = _normalize_smooth_settings({})
        previous_settings = self._smooth_settings.copy()
        self._set_smooth_settings(defaults)
        self._submit_smooth_settings(previous_settings)

    def _set_smooth_settings(self, settings):
        if not isinstance(settings, dict):
            self._show_error("服务端返回的 SmoothSettings 必须是对象。")
            return

        self._smooth_settings = _normalize_smooth_settings(settings)
        for key, slider in self._smooth_setting_sliders.items():
            value = self._smooth_settings[key]
            blocker = QSignalBlocker(slider)
            slider.setValue(round(value * 100))
            del blocker
            self._smooth_setting_value_labels[key].setText(f"{value:.2f}")

        preset_index = self._shadow_preset_combo.findData(self._smooth_settings["ShadowPreset"])
        blocker = QSignalBlocker(self._shadow_preset_combo)
        self._shadow_preset_combo.setCurrentIndex(max(0, preset_index))
        del blocker
        for alpha_input, value in zip(
            self._custom_alpha_inputs, self._smooth_settings["CustomAlphas"]
        ):
            blocker = QSignalBlocker(alpha_input)
            alpha_input.setValue(value)
            del blocker
        self._custom_alpha_error_label.setText("")
        self._update_custom_alpha_visibility()

    def _refresh_worlds(self):
        names = [entry["name"] for entry in self._worlds]
        if self._selected_world and self._selected_world not in names:
            names.append(self._selected_world)
        if not names:
            names = ["Default"]

        self._world_combo.blockSignals(True)
        self._world_combo.clear()
        self._world_combo.addItems(names)
        index = self._world_combo.findText(self._selected_world)
        self._world_combo.setCurrentIndex(max(index, 0))
        self._world_combo.blockSignals(False)
        if hasattr(self, "_edit_world_combo"):
            self._refresh_world_editor_worlds()

    def _refresh_texture_packs(self):
        if not hasattr(self, "_texture_pack_combo"):
            return
        packages = list(self._texture_packs)
        if self._texture_selected and self._texture_selected not in packages:
            packages.append(self._texture_selected)
        if not packages:
            packages = ["Default"]

        self._texture_pack_combo.blockSignals(True)
        self._texture_pack_combo.clear()
        self._texture_pack_combo.addItems(packages)
        index = self._texture_pack_combo.findText(self._texture_selected)
        self._texture_pack_combo.setCurrentIndex(max(index, 0))
        self._texture_pack_combo.blockSignals(False)

    def _apply_texture_pack_config(
        self, texture_selected, fallback_texture=None, pack_name=None
    ):
        if not isinstance(texture_selected, str) or not texture_selected:
            self._show_error("服务端返回的纹理包名称无效。")
            return
        if fallback_texture is not None and (
            not isinstance(fallback_texture, str) or not fallback_texture
        ):
            self._show_error("服务端返回的回退纹理包名称无效。")
            return
        if pack_name is not None and (not isinstance(pack_name, str) or not pack_name):
            self._show_error("服务端返回的资源命名空间无效。")
            return
        self._texture_selected = texture_selected
        if fallback_texture is not None:
            self._fallback_texture = fallback_texture
        if pack_name is not None:
            self._pack_name = pack_name
        self._refresh_texture_packs()

    def _refresh_world_editor_worlds(self):
        names = [entry["name"] for entry in self._worlds]
        if not names:
            names = ["Default"]

        current_world = self._edit_world_combo.currentText() or self._selected_world
        if current_world not in names:
            current_world = (
                self._selected_world if self._selected_world in names else names[0]
            )

        self._edit_world_combo.blockSignals(True)
        self._edit_world_combo.clear()
        self._edit_world_combo.addItems(names)
        index = self._edit_world_combo.findText(current_world)
        self._edit_world_combo.setCurrentIndex(max(index, 0))
        self._edit_world_combo.blockSignals(False)

    def _load_whole_block_options(self):
        config_pack_dir = self._root / "Package" / "ConfigPack" / "minecraft"
        blocks_path = config_pack_dir / "Blocks.json"
        render_rules_path = config_pack_dir / "RenderRules.json"
        functional_path = config_pack_dir / "Functional.json"
        animated_path = config_pack_dir / "Animated.json"
        try:
            blocks_data = json.loads(blocks_path.read_text(encoding="utf-8"))
            whole_blocks = blocks_data["Whole"]
            if not isinstance(whole_blocks, list) or any(
                not isinstance(block, str) or not block for block in whole_blocks
            ):
                raise ValueError("Whole 必须是字符串列表。")
            block_tags = blocks_data.get("Tag", {})
            if not isinstance(block_tags, dict) or any(
                not isinstance(tag, str)
                or not isinstance(blocks, list)
                or any(not isinstance(block, str) or not block for block in blocks)
                for tag, blocks in block_tags.items()
            ):
                raise ValueError("Tag 必须是标签名到方块 ID 列表的映射。")
            render_rules = json.loads(render_rules_path.read_text(encoding="utf-8"))
            functional = json.loads(functional_path.read_text(encoding="utf-8"))
            animated = json.loads(animated_path.read_text(encoding="utf-8"))
            if not isinstance(render_rules, dict):
                raise ValueError("RenderRules.json 必须是对象。")
            if not isinstance(functional, dict):
                raise ValueError("Functional.json 必须是对象。")
            if not isinstance(animated, dict):
                raise ValueError("Animated.json 必须是对象。")

            def bare_id(block_id):
                return block_id.split(":", 1)[1] if ":" in block_id else block_id

            def resolve_block_ids(block_ids):
                if isinstance(block_ids, dict):
                    block_ids = block_ids.keys()
                wanted = {
                    bare_id(block_id)
                    for block_id in block_ids
                    if isinstance(block_id, str)
                }
                return [
                    block for block in whole_blocks
                    if bare_id(block) in wanted
                ]

            def add_spec_tag(tag, block_ids):
                resolved = resolve_block_ids(block_ids)
                if resolved:
                    block_tags[f"Spec:{tag}"] = resolved

            render_styles = render_rules.get("RenderStyles", {})
            if not isinstance(render_styles, dict):
                raise ValueError("RenderRules.RenderStyles 必须是方块 ID 到样式的映射。")
            styles_by_name = {}
            for block_id, style in render_styles.items():
                if isinstance(block_id, str) and isinstance(style, str):
                    styles_by_name.setdefault(style, []).append(block_id)
            for style, block_ids in styles_by_name.items():
                resolved = resolve_block_ids(block_ids)
                if resolved:
                    block_tags[f"Style:{style}"] = resolved

            for key, label in (
                ("Textures", "Textures"),
                ("DoorsTexture", "DoorsTexture"),
                ("BedsTexture", "BedsTexture"),
                ("TransparentBlocks", "TransparentBlocks"),
                ("TextureAxes", "TextureAxes"),
            ):
                entries = render_rules.get(key, {})
                if isinstance(entries, dict):
                    add_spec_tag(label, entries)

            light_blocks = render_rules.get("LightEmittingBlocks", {})
            if isinstance(light_blocks, dict):
                always_lit = light_blocks.get("AlwaysLit", [])
                if isinstance(always_lit, list):
                    add_spec_tag("AlwaysLit", always_lit)
                conditional = light_blocks.get("Conditional", {})
                if isinstance(conditional, dict):
                    add_spec_tag("ConditionalLight", conditional)

            add_spec_tag("Functional", functional)
            add_spec_tag("Animated", animated)
        except (OSError, json.JSONDecodeError, KeyError, TypeError, ValueError) as error:
            warning = f"读取方块列表失败：{error}"
            self._startup_warning = "\n".join(
                filter(None, (self._startup_warning, warning))
            )
            self._block_id_combo.addItem("EMPTY", "EMPTY")
            return

        self._whole_blocks = whole_blocks
        self._block_tags = block_tags
        self._block_tag_combo.blockSignals(True)
        self._block_tag_combo.clear()
        self._block_tag_combo.addItem("全部标签", None)
        for tag in block_tags:
            self._block_tag_combo.addItem(tag, tag)
        self._block_tag_combo.blockSignals(False)
        self._filter_block_options()

    def _filter_block_options(self, _index=None):
        if not hasattr(self, "_whole_blocks"):
            return
        tag = self._block_tag_combo.currentData()
        blocks = self._whole_blocks if tag is None else self._block_tags[tag]
        selected_block = self._block_id_combo.currentData()

        self._block_id_combo.blockSignals(True)
        self._block_id_combo.clear()
        self._block_id_combo.addItem("EMPTY", "EMPTY")
        for block in blocks:
            block_id = block if ":" in block else f"minecraft:{block}"
            display_name = (
                block_id.split(":", 1)[1]
                if block_id.startswith("minecraft:")
                else block_id
            )
            self._block_id_combo.addItem(display_name, block_id)

        index = self._block_id_combo.findData(selected_block)
        if index < 0 and tag is None:
            index = self._block_id_combo.findData("minecraft:stone")
        if index < 0:
            index = 1 if blocks else 0
        self._block_id_combo.setCurrentIndex(max(index, 0))
        self._block_id_combo.blockSignals(False)
        if hasattr(self, "_block_state_option_combo"):
            self._refresh_state_options()

    def _load_functional_state_options(self):
        config_pack_dir = self._root / "Package" / "ConfigPack" / "minecraft"
        functional_path = config_pack_dir / "Functional.json"
        render_rules_path = config_pack_dir / "RenderRules.json"
        try:
            block_functions = json.loads(functional_path.read_text(encoding="utf-8"))
            if not isinstance(block_functions, dict):
                raise ValueError("Functional.json 必须是方块 ID 到功能定义的映射。")

            state_options = {}
            for block, details in block_functions.items():
                if not isinstance(block, str) or not isinstance(details, dict):
                    raise ValueError("Functional.json 中的方块定义无效。")
                states = details.get("State")
                if states is None:
                    continue
                if not isinstance(states, dict) or any(
                    not isinstance(key, str)
                    or not key
                    or not isinstance(values, list)
                    or any(not isinstance(value, str) for value in values)
                    for key, values in states.items()
                ):
                    raise ValueError(f"{block} 的 State 必须是字符串列表映射。")
                bare_block = block.split(":", 1)[1] if ":" in block else block
                state_options[bare_block] = states

            render_rules = json.loads(render_rules_path.read_text(encoding="utf-8"))
            if not isinstance(render_rules, dict):
                raise ValueError("RenderRules.json 必须是对象。")
            stair_shapes = render_rules.get("StairShapes", ["straight", "inner_left", "inner_right"])
            if (
                not isinstance(stair_shapes, list)
                or not stair_shapes
                or any(not isinstance(shape, str) or not shape for shape in stair_shapes)
            ):
                raise ValueError("RenderRules.StairShapes 必须是非空字符串列表。")
            self._stair_shapes = [shape.lower() for shape in stair_shapes]
            campfire_reverse_facing = render_rules.get("CampfireReverseFacing", {})
            if not isinstance(campfire_reverse_facing, dict) or any(
                not isinstance(block, str)
                or not block
                or not isinstance(facing, str)
                or not facing
                for block, facing in campfire_reverse_facing.items()
            ):
                raise ValueError(
                    "RenderRules.CampfireReverseFacing 必须是方块 ID 到 facing 值的映射。"
                )
            self._campfire_reverse_facing = {
                block.split(":", 1)[1] if ":" in block else block: facing.lower()
                for block, facing in campfire_reverse_facing.items()
            }
            special_state_options = {}
            texture_maps = render_rules.get("Textures", {})
            texture_axes = render_rules.get("TextureAxes", {})
            axis_block_ids = {
                block.split(":", 1)[1] if ":" in block else block
                for block, enabled in texture_axes.items()
                if isinstance(block, str) and enabled is True
            } if isinstance(texture_axes, dict) else set()
            if isinstance(texture_maps, dict):
                for block, faces in texture_maps.items():
                    if not isinstance(block, str) or not isinstance(faces, dict):
                        continue
                    bare_block = block.split(":", 1)[1] if ":" in block else block
                    if bare_block in axis_block_ids:
                        continue
                    block_states = special_state_options.setdefault(bare_block, {})
                    if {"North", "East", "South", "West", "Top", "Bottom"}.issubset(faces):
                        block_states["facing"] = [
                            "north", "east", "south", "west", "up", "down"
                        ]
                    elif {"North", "East", "South", "West"}.issubset(faces):
                        block_states["facing"] = ["north", "east", "south", "west"]
            for block in axis_block_ids:
                special_state_options.setdefault(block, {})["axis"] = ["x", "y", "z"]
            for block in getattr(self, "_whole_blocks", []):
                block = block.split(":", 1)[1] if ":" in block else block
                if block.endswith("_slab") or block.endswith("_slabs"):
                    special_state_options.setdefault(block, {})["type"] = [
                        "bottom", "top", "double"
                    ]
                elif block.endswith("_stairs") or block.endswith("_stair"):
                    block_states = special_state_options.setdefault(block, {})
                    block_states["half"] = ["bottom", "top"]
                    block_states["shape"] = list(getattr(self, "_stair_shapes", ["straight"]))
                    block_states.setdefault("facing", [
                        "north", "east", "south", "west"
                    ])
        except (OSError, json.JSONDecodeError, KeyError, TypeError, ValueError) as error:
            warning = f"读取方块属性选项失败：{error}"
            self._startup_warning = "\n".join(
                filter(None, (self._startup_warning, warning))
            )
            self._functional_state_options = {}
            self._special_model_state_options = {}
            self._campfire_reverse_facing = {}
            return

        self._functional_state_options = state_options
        self._special_model_state_options = special_state_options

    def _refresh_state_options(self, _index=None):
        block_id = self._selected_block_id()
        if block_id and block_id.startswith("minecraft:"):
            block_id = block_id.split(":", 1)[1]
        is_stair = isinstance(block_id, str) and (
            block_id.endswith("_stairs") or block_id.endswith("_stair")
        )
        is_bed = isinstance(block_id, str) and (
            block_id == "bed" or block_id.endswith("_bed")
        )
        is_campfire = block_id in {"campfire", "soul_campfire"}
        states = {}
        for source in (
            getattr(self, "_functional_state_options", {}),
            getattr(self, "_special_model_state_options", {}),
        ):
            block_states = source.get(block_id, {})
            if not isinstance(block_states, dict):
                continue
            for key, values in block_states.items():
                if not isinstance(values, list):
                    continue
                combined = states.setdefault(key, [])
                for value in values:
                    if value not in combined:
                        combined.append(value)

        self._block_state_option_combo.blockSignals(True)
        self._block_state_option_combo.clear()
        self._block_state_option_combo.addItem("选择属性预设", None)
        if is_bed:
            for label, facing, part in BED_STATE_PRESETS:
                state_json = json.dumps(
                    {"facing": facing, "part": part},
                    ensure_ascii=False,
                )
                self._block_state_option_combo.addItem(label, state_json)

        for key, values in states.items():
            if is_bed and key in {"facing", "part"}:
                continue
            for value in values:
                state_json = json.dumps({key: value}, ensure_ascii=False)
                label = f"{key} = {value}"
                if is_stair and key == "facing":
                    facing_labels = {
                        "south": "（正面）",
                        "north": "（背面）",
                        "east": "（侧向）",
                        "west": "（侧向）",
                    }
                    label += facing_labels.get(value, "")
                elif is_stair and key == "shape":
                    shape_labels = {
                        "straight": "（完整）",
                        "inner_left": "（缺角：左）",
                        "inner_right": "（缺角：右）",
                        "outer_left": "（外转角：左）",
                        "outer_right": "（外转角：右）",
                    }
                    label += shape_labels.get(value, "")
                elif is_campfire and key == "facing":
                    reverse_facing = self._campfire_reverse_facing.get(block_id)
                    if value.lower() == reverse_facing:
                        label += "（截面在上、横木在下）"
                    else:
                        label += "（动态横木与炭层）"
                elif key == "axis":
                    axis_labels = {
                        "x": "（纹理横向）",
                        "y": "（纹理纵向）",
                        "z": "（沿 Z 轴）",
                    }
                    label += axis_labels.get(value, "")
                self._block_state_option_combo.addItem(
                    label,
                    state_json,
                )
        self._block_state_option_combo.setCurrentIndex(0)
        self._block_state_option_combo.blockSignals(False)
        self._sync_working_state_checkbox()
        self._sync_door_controls()

    def _apply_state_option(self, _index=None):
        state_json = self._block_state_option_combo.currentData()
        if not isinstance(state_json, str):
            return

        state_text = self._block_state_input.text().strip()
        try:
            state = json.loads(state_text) if state_text else {}
        except json.JSONDecodeError as error:
            self._show_error(f"当前方块状态不是有效 JSON：{error}")
            return
        if not isinstance(state, dict):
            self._show_error("当前方块状态必须是 JSON 对象。")
            return

        state.update(json.loads(state_json))
        self._block_state_input.setText(
            json.dumps(state, ensure_ascii=False)
        )

    def _sync_working_state_checkbox(self, *_args):
        if not hasattr(self, "_working_state_checkbox"):
            return
        block_id = self._selected_block_id()
        bare_id = block_id.split(":", 1)[-1] if isinstance(block_id, str) else ""
        supports_lit_state = bare_id in LIT_STATE_BLOCK_IDS
        self._working_state_checkbox.setEnabled(
            self._core_ready and supports_lit_state
        )
        if not supports_lit_state:
            return

        try:
            state_text = self._block_state_input.text().strip()
            state = json.loads(state_text) if state_text else {}
        except json.JSONDecodeError:
            return
        if not isinstance(state, dict):
            return
        lit = state.get("lit", False)
        is_working = lit is True or (
            isinstance(lit, str) and lit.lower() == "true"
        )
        blocker = QSignalBlocker(self._working_state_checkbox)
        self._working_state_checkbox.setChecked(is_working)
        del blocker

    # ---------- 门（开/关 · 左/右 · 里/外） ----------

    @staticmethod
    def _is_door_id(block_id):
        """门与活板门共用 open / facing / inside 三个状态（活板门只占一格）。"""
        bare_id = block_id.split(":", 1)[-1] if isinstance(block_id, str) else ""
        return isinstance(block_id, str) and (
            bare_id.endswith("_door") or bare_id.endswith("_trapdoor")
        )

    def _sync_door_controls(self, *_args):
        """从状态 JSON 反读门的三个状态，非门/活板门一律禁用。"""
        if not hasattr(self, "_door_open_combo"):
            return
        block_id = self._selected_block_id()
        is_door = self._is_door_id(block_id)
        for combo in (self._door_open_combo, self._door_facing_combo, self._door_inside_combo):
            combo.setEnabled(self._core_ready and is_door)
        self._door_hint.setVisible(is_door)
        if not is_door:
            return

        bare_id = block_id.split(":", 1)[-1] if isinstance(block_id, str) else ""
        is_trapdoor = bare_id.endswith("_trapdoor")
        # 门是竖直件，铰链分左/右（打开留竖条）；活板门是水平件，铰链分上/下（打开留横条）
        options = (
            (("上（铰链在上）", "top"), ("下（铰链在下）", "bottom"))
            if is_trapdoor else
            (("左向（铰链在左）", "left"), ("右向（铰链在右）", "right"))
        )
        if getattr(self, "_door_facing_options_key", None) != options:
            blocker = QSignalBlocker(self._door_facing_combo)
            self._door_facing_combo.clear()
            for label, value in options:
                self._door_facing_combo.addItem(label, value)
            del blocker
            self._door_facing_options_key = options

        try:
            state_text = self._block_state_input.text().strip()
            state = json.loads(state_text) if state_text else {}
        except json.JSONDecodeError:
            return
        if not isinstance(state, dict):
            return

        facing_fallback = "bottom" if is_trapdoor else "left"
        current = {
            "open": str(state.get("open", "false")).lower(),
            "facing": str(state.get("facing", facing_fallback)).lower(),
            "inside": str(state.get("inside", "false")).lower(),
        }
        for combo, key, fallback in (
            (self._door_open_combo, "open", "false"),
            (self._door_facing_combo, "facing", facing_fallback),
            (self._door_inside_combo, "inside", "false"),
        ):
            index = combo.findData(current[key])
            if index < 0:
                index = combo.findData(fallback)
            blocker = QSignalBlocker(combo)
            combo.setCurrentIndex(max(0, index))
            del blocker

    def _set_door_state(self, _index=None):
        """下拉变化 → 写回状态 JSON（其它键原样保留）。"""
        if not hasattr(self, "_door_open_combo"):
            return
        if not self._is_door_id(self._selected_block_id()):
            return
        state_valid, state = self._read_block_state()
        if not state_valid:
            return
        state = dict(state or {})
        state["open"] = self._door_open_combo.currentData()
        state["facing"] = self._door_facing_combo.currentData()
        state["inside"] = self._door_inside_combo.currentData()
        self._block_state_input.setText(json.dumps(state, ensure_ascii=False))

    def _set_working_state(self, is_working):
        block_id = self._selected_block_id()
        bare_id = block_id.split(":", 1)[-1] if isinstance(block_id, str) else ""
        if bare_id not in LIT_STATE_BLOCK_IDS:
            return
        state_valid, state = self._read_block_state()
        if not state_valid:
            return
        state = dict(state or {})
        state["lit"] = bool(is_working)
        self._block_state_input.setText(
            json.dumps(state, ensure_ascii=False)
        )

    def _update_block_coordinate_ranges(self, world):
        if not world or not hasattr(self, "_block_x_input"):
            return

        info = self._world_info(world)
        if info is None:
            return

        max_x = info["sizeX"] - 1
        max_y = info["sizeY"] - 1
        max_z = info["layers"] - 1
        if min(max_x, max_y, max_z) < 0:
            self._show_error(f"服务端返回的世界 {world} 尺寸无效。")
            return

        origin = info["origin"]
        mode_x = info["modeX"]
        mode_y = info["modeY"]

        self._block_x_input.setRange(0, max_x)
        self._block_y_input.setRange(0, max_y)
        self._block_z_input.setRange(0, max_z)
        if hasattr(self, "_layer_lock_z"):
            self._layer_lock_z.setRange(0, max_z)
        if hasattr(self, "_origin_x_input"):
            self._origin_x_input.setValue(origin[0])
            self._origin_y_input.setValue(origin[1])
            self._origin_mode_x_combo.setCurrentIndex(
                self._origin_mode_x_combo.findData(mode_x)
            )
            self._origin_mode_y_combo.setCurrentIndex(
                self._origin_mode_y_combo.findData(mode_y)
            )
        for name, maximum in (
            ("_fill_x_start", max_x),
            ("_fill_x_end", max_x),
            ("_fill_y_start", max_y),
            ("_fill_y_end", max_y),
            ("_fill_z_start", max_z),
            ("_fill_z_end", max_z),
            ("_copy_source_layer", max_z),
            ("_copy_target_layer", max_z),
        ):
            coordinate_input = getattr(self, name, None)
            if coordinate_input is not None:
                coordinate_input.setRange(0, maximum)

    def _load_world_zoom(self, world):
        info = self._world_info(world)
        if info is None:
            return 1.0
        zoom = info["zoom"]
        return zoom if 0.25 <= zoom <= 8.0 else 1.0

    def _connect_to_core(self):
        self._connection_requested = True
        self._retry_timer.stop()
        self._attempt_core_connection()

    def _attempt_core_connection(self):
        if not self._connection_requested:
            return
        self._last_error = ""
        self._connection_button.setText("取消连接")
        self._connection_status.setText("正在连接渲染端……")
        self._core_ready = False
        self._set_controls_enabled(False)
        self._client.connect_to_core(self._host_input.text().strip(), self._port_input.value())

    def _toggle_connection(self):
        if self._connection_requested:
            self._connection_requested = False
            self._launch_pending = False
            self._retry_timer.stop()
            self._client.disconnect_from_core()
            self._connection_button.setText("连接渲染端")
            if not self._tcp_connected:
                self._connection_status.setText("未连接")
                self._set_status("已取消连接。")
            self._set_controls_enabled(self._core_ready)
        else:
            self._connect_to_core()

    def _on_connection_changed(self, connected):
        self._tcp_connected = connected
        self._core_ready = False
        self._release_awaiting()
        self._status_timer.stop()
        if connected:
            self._retry_timer.stop()
            self._retry_delay_ms = 500
            self._connection_status.setText("TCP 已连接，正在读取 服务端状态……")
            self._connection_button.setText("断开连接")
            self._status_timer.start(3000)
            self._send_command({"cmd": "getStatus"})
        else:
            self._connection_status.setText("未连接")
            self._connection_button.setText(
                "取消连接" if self._connection_requested else "连接渲染端"
            )
            if self._stop_requested:
                self._stop_requested = False
                if self._restart_requested:
                    self._restart_requested = False
                    self._set_status("渲染端已停止，正在重新启动。")
                    QTimer.singleShot(500, self._launch_core)
                else:
                    self._set_status("渲染端已停止。")
            elif self._connection_requested:
                self._schedule_connection_retry()
            elif not self._last_error:
                self._set_status("连接已断开。")
        self._set_controls_enabled(False)

    def _on_status_timeout(self):
        if self._tcp_connected and not self._core_ready:
            self._show_error("渲染端未在 3 秒内返回 getStatus，将重新连接。")
            self._client.disconnect_from_core()

    def _on_client_error(self, text):
        self._show_error(text)
        if self._connection_requested and not self._tcp_connected:
            self._schedule_connection_retry()

    def _schedule_connection_retry(self):
        if not self._connection_requested or self._retry_timer.isActive():
            return
        self._set_status(
            f"{self._last_error or '渲染端 尚未就绪。'} "
            f"{self._retry_delay_ms / 1000:g} 秒后重试连接。",
            is_error=True,
        )
        self._retry_timer.start(self._retry_delay_ms)
        self._retry_delay_ms = min(self._retry_delay_ms * 2, 5000)

    def _set_controls_enabled(self, enabled):
        for control in (
            self._world_combo,
            self._change_world_button,
            self._texture_pack_combo,
            self._change_texture_pack_button,
            self._editing_checkbox,
            self._reset_edit_button_button,
            self._translucent_checkbox,
            self._smooth_checkbox,
            self._animation_checkbox,
            self._always_on_top_checkbox,
            self._hardware_accel_checkbox,
            self._gpu_adapter_combo,
            self._display_combo,
            self._connected_textures_checkbox,
            self._lighting_checkbox,
            self._particles_checkbox,
            self._particle_quality_input,
            self._particle_overflow_checkbox,
            self._frame_rate_slider,
            self._ui_scale_slider,
            self._overlay_interval_combo,
            self._tint_checkbox,
            self._tint_mode_combo,
            *self._tint_gradient_controls["start"][1:],
            *self._tint_gradient_controls["end"][1:],
            *self._smooth_setting_sliders.values(),
            self._shadow_preset_combo,
            *self._custom_alpha_inputs,
            self._load_smooth_defaults_button,
            self._zoom_input,
            self._apply_zoom_button,
            self._stop_button,
            self._restart_button,
            self._new_world_name_input,
            self._new_world_width_input,
            self._new_world_height_input,
            self._new_world_layers_input,
            self._create_world_button,
            self._edit_world_combo,
            self._block_x_input,
            self._block_y_input,
            self._block_z_input,
            self._block_tag_combo,
            self._block_id_combo,
            self._block_id_input,
            self._block_state_option_combo,
            self._block_state_input,
            self._color_block_checkbox,
            self._color_hex_input,
            self._color_pick_button,
            self._color_style_combo,
            self._color_facing_combo,
            self._color_brightness_spin,
            self._color_transparent_checkbox,
            self._force_block_checkbox,
            self._layer_lock_checkbox,
            self._layer_lock_z,
            self._set_block_button,
            self._place_block_button,
            self._break_block_button,
            self._fill_x_start,
            self._fill_x_end,
            self._fill_y_start,
            self._fill_y_end,
            self._fill_z_start,
            self._fill_z_end,
            self._fill_blocks_button,
            self._copy_source_layer,
            self._copy_target_layer,
            self._copy_layer_button,
            self._add_layer_button,
            self._origin_x_input,
            self._origin_y_input,
            self._origin_mode_x_combo,
            self._origin_mode_y_combo,
            self._set_origin_button,
            self._rename_world_input,
            self._rename_world_button,
        ):
            control.setEnabled(enabled)
        self._apply_color_block_mode_states(enabled)
        self._sync_working_state_checkbox()
        if enabled:
            self._sync_door_controls()
        self._launch_button.setEnabled(
            not enabled
            and not self._connection_requested
            and not self._launch_pending
            and not self._stop_requested
        )

    def _render_flags_pending(self):
        """平滑光照/光照命令还在等广播时为 True：此时不要用 getStatus 快照覆盖它们。"""
        return (
            "smoothChanged" in self._awaiting
            or "lightingChanged" in self._awaiting
        )

    def _send_command(self, command, await_broadcast=None, pending=None):
        """发送命令。pending 中的控件会立刻禁用，直到收到确认广播或超时。"""
        if not self._client.send(command):
            return False

        widgets = []
        if pending is not None:
            widgets = list(pending) if isinstance(pending, (list, tuple)) else [pending]
        self._await(await_broadcast, *widgets)
        self._set_status(f"已发送命令：{command['cmd']}")
        return True

    def _create_world(self):
        world = self._new_world_name_input.text().strip()
        if not world:
            self._show_error("世界名称不能为空。")
            return
        self._send_command(
            {
                "cmd": "createWorld",
                "world": world,
                "sizeX": self._new_world_width_input.value(),
                "sizeY": self._new_world_height_input.value(),
                "layers": self._new_world_layers_input.value(),
            },
            await_broadcast="worldListChanged",
            pending=self._create_world_button,
        )

    def _set_block(self):
        world = self._edit_world_combo.currentText()
        block_id = self._selected_block_id()
        if not world or not block_id:
            self._show_error("请选择世界和方块。")
            return
        bare_id = block_id.split(":", 1)[-1]
        if (
            bare_id.endswith("_door")
            and self._block_y_input.value() >= self._block_y_input.maximum()
        ):
            self._show_error("门需要在所选坐标上方留出一格，不能放在世界最高处。")
            return
        state_valid, state = self._read_block_state()
        if not state_valid:
            return
        self._send_command({
            "cmd": "setBlock",
            "world": world,
            "x": self._block_x_input.value(),
            "y": self._block_y_input.value(),
            "z": self._block_z_input.value(),
            "block": block_id,
            "state": state,
            "isForced": self._force_block_checkbox.isChecked(),
        })

    # ---------- 纯色方块（color:RRGGBB） ----------

    def _color_block_mode_enabled(self):
        return hasattr(self, "_color_block_checkbox") and self._color_block_checkbox.isChecked()

    def _normalized_color_hex(self):
        if not hasattr(self, "_color_hex_input"):
            return None
        text = self._color_hex_input.text().strip()
        if text.startswith("#"):
            text = text[1:]
        if len(text) != 6 or any(
            ch not in "0123456789abcdefABCDEF" for ch in text
        ):
            return None
        return text.upper()

    def _update_color_block_preview(self, *_args):
        if not hasattr(self, "_color_preview"):
            return
        hex_value = self._normalized_color_hex()
        if hex_value:
            self._color_preview.setStyleSheet(
                f"background-color: #{hex_value}; border: 1px solid #666666;"
            )
            self._color_preview.setToolTip(f"#{hex_value}")
        else:
            self._color_preview.setStyleSheet(
                "background-color: transparent; border: 1px dashed #b00020;"
            )
            self._color_preview.setToolTip("颜色格式应为 6 位十六进制 RRGGBB")

    def _on_color_hex_changed(self, *_args):
        self._update_color_block_preview()

    def _pick_color_block_color(self, *_args):
        if not hasattr(self, "_color_hex_input"):
            return
        hex_value = self._normalized_color_hex() or "000000"
        color = QColorDialog.getColor(
            QColor("#" + hex_value), self, "选择纯色方块颜色"
        )
        if color.isValid():
            self._color_hex_input.setText(color.name()[1:].upper())

    def _apply_color_block_mode_states(self, controls_enabled=True):
        if not hasattr(self, "_color_block_checkbox"):
            return
        color_mode = self._color_block_checkbox.isChecked()
        controls_enabled = bool(controls_enabled)

        for widget in (
            self._block_tag_combo,
            self._block_id_combo,
            self._block_id_input,
            self._block_state_option_combo,
            self._block_state_input,
            self._working_state_checkbox,
            self._door_open_combo,
            self._door_facing_combo,
            self._door_inside_combo,
        ):
            widget.setEnabled(controls_enabled and not color_mode)

        for widget in (
            self._color_hex_input,
            self._color_pick_button,
            self._color_style_combo,
            self._color_brightness_spin,
            self._color_transparent_checkbox,
        ):
            widget.setEnabled(controls_enabled and color_mode)

        style_value = self._color_style_combo.currentData()
        self._color_facing_combo.setEnabled(
            controls_enabled and color_mode and style_value == "Stair"
        )
        self._color_block_hint.setEnabled(controls_enabled and color_mode)
        self._update_color_block_preview()

    def _on_color_style_changed(self, *_args):
        controls_enabled = (
            self._color_block_checkbox.isEnabled()
            if hasattr(self, "_color_block_checkbox")
            else True
        )
        self._apply_color_block_mode_states(controls_enabled)

    def _on_color_block_mode_toggled(self, checked=False):
        controls_enabled = self._color_block_checkbox.isEnabled()
        self._apply_color_block_mode_states(controls_enabled)
        self._refresh_state_options()
        self._sync_working_state_checkbox()
        self._sync_door_controls()

    def _selected_block_id(self):
        if self._color_block_mode_enabled():
            hex_value = self._normalized_color_hex()
            if hex_value:
                return f"color:{hex_value}"
            raw = self._color_hex_input.text().strip().lstrip("#").upper()
            return f"color:{raw}"
        block_id = self._block_id_input.text().strip()
        if block_id:
            if block_id.upper() == "EMPTY":
                return "EMPTY"
            return block_id if ":" in block_id else f"minecraft:{block_id}"
        return self._block_id_combo.currentData()

    def _read_block_state(self):
        if self._color_block_mode_enabled():
            hex_value = self._normalized_color_hex()
            if hex_value is None:
                self._show_error("纯色方块颜色必须是 6 位十六进制（RRGGBB）。")
                return False, None
            return True, {
                "style": self._color_style_combo.currentData() or "Full",
                "facing": self._color_facing_combo.currentData() or "south",
                "brightness": str(self._color_brightness_spin.value()),
                "istransparent": (
                    "true" if self._color_transparent_checkbox.isChecked() else "false"
                ),
            }
        state_text = self._block_state_input.text().strip()
        if not state_text:
            state = {}
        else:
            try:
                state = json.loads(state_text)
            except json.JSONDecodeError as error:
                self._show_error(f"方块状态不是有效 JSON：{error}")
                return False, None
        if not isinstance(state, dict):
            self._show_error("方块状态必须是 JSON 对象。")
            return False, None
        block_id = self._selected_block_id()
        bare_id = block_id.split(":", 1)[-1] if isinstance(block_id, str) else ""
        if bare_id in LIT_STATE_BLOCK_IDS:
            state["lit"] = self._working_state_checkbox.isChecked()
        if self._is_door_id(block_id) and hasattr(self, "_door_open_combo"):
            # 门的下拉是这三个键的唯一来源，JSON 里同名键会被覆盖
            state["open"] = self._door_open_combo.currentData()
            state["facing"] = self._door_facing_combo.currentData()
            state["inside"] = self._door_inside_combo.currentData()
        return True, state or None

    # ---------- 快捷栏（只读服务端状态，不再自动写入槽位） ----------

    def _load_hotbar_data(self, world=None):
        """返回服务端快捷栏状态的副本（不再读取 Hotbar.json）。"""
        return self._normalize_hotbar_state(self._hotbar)

    # ---------- 锁定图层编辑（临时接入：写 Hotbar.json，渲染端轮询读取） ----------

    def _on_layer_lock_toggled(self, checked):
        self._layer_lock_z.setEnabled(bool(checked) and self._core_ready)
        self._write_hotbar_layer_selected()

    def _on_layer_lock_changed(self, _value=None):
        if self._layer_lock_checkbox.isChecked():
            self._write_hotbar_layer_selected()

    def _write_hotbar_layer_selected(self):
        if not isinstance(self._selected_world, str) or not self._selected_world:
            return
        if not self._core_ready:
            return

        value = (
            self._layer_lock_z.value()
            if self._layer_lock_checkbox.isChecked()
            else -1
        )
        self._send_command(
            {"cmd": "setLayerSelected", "value": value},
            await_broadcast="layerSelectedChanged",
        )

    def _refresh_layer_lock_from_hotbar(self):
        if not hasattr(self, "_layer_lock_checkbox"):
            return

        value = self._hotbar.get("LayerSelected", -1)

        blocker_check = QSignalBlocker(self._layer_lock_checkbox)
        blocker_z = QSignalBlocker(self._layer_lock_z)
        if type(value) is int and value >= 0:
            self._layer_lock_checkbox.setChecked(True)
            self._layer_lock_z.setValue(min(value, self._layer_lock_z.maximum()))
        else:
            self._layer_lock_checkbox.setChecked(False)
        del blocker_check
        del blocker_z
        self._layer_lock_z.setEnabled(
            self._layer_lock_checkbox.isChecked() and self._core_ready
        )
        self._hotbar_layer_lock_synced = True

    def _place_block(self):
        world = self._edit_world_combo.currentText()
        block_id = self._selected_block_id()
        if not world or not block_id:
            self._show_error("请选择世界和方块。")
            return
        state_valid, state = self._read_block_state()
        if not state_valid:
            return
        command = {
            "cmd": "placeBlock",
            "world": world,
            "x": self._block_x_input.value(),
            "y": self._block_y_input.value(),
            "block": block_id,
            "state": state,
        }
        if self._layer_lock_checkbox.isChecked():
            command["z"] = self._layer_lock_z.value()
        self._send_command(command)

    def _break_block(self):
        world = self._edit_world_combo.currentText()
        if not world:
            self._show_error("请选择世界。")
            return
        command = {
            "cmd": "breakBlock",
            "world": world,
            "x": self._block_x_input.value(),
            "y": self._block_y_input.value(),
        }
        if self._layer_lock_checkbox.isChecked():
            command["z"] = self._layer_lock_z.value()
        self._send_command(command)

    def _fill_blocks(self):
        world = self._edit_world_combo.currentText()
        block_id = self._selected_block_id()
        if not world or not block_id:
            self._show_error("请选择世界和方块。")
            return
        state_valid, state = self._read_block_state()
        if not state_valid:
            return
        scope = [
            self._fill_x_start.value(),
            self._fill_x_end.value(),
            self._fill_y_start.value(),
            self._fill_y_end.value(),
            self._fill_z_start.value(),
            self._fill_z_end.value(),
        ]
        if any(scope[index] > scope[index + 1] for index in (0, 2, 4)):
            self._show_error("填充范围的起始坐标不能大于结束坐标。")
            return
        answer = QMessageBox.question(
            self,
            "确认范围填充",
            f"将在世界“{world}”中填充选定范围，是否继续？",
            QMessageBox.Yes | QMessageBox.No,
            QMessageBox.No,
        )
        if answer == QMessageBox.Yes:
            self._send_command({
                "cmd": "fillBlocks",
                "world": world,
                "block": block_id,
                "state": state,
                "scope": scope,
            })

    def _copy_layer(self):
        world = self._edit_world_combo.currentText()
        chosen = self._copy_source_layer.value()
        target = self._copy_target_layer.value()
        if not world:
            self._show_error("请选择世界。")
            return
        if chosen == target:
            self._show_error("源图层和目标图层不能相同。")
            return
        answer = QMessageBox.question(
            self,
            "确认复制图层",
            f"将覆盖世界“{world}”的 Layer_{target}，是否继续？",
            QMessageBox.Yes | QMessageBox.No,
            QMessageBox.No,
        )
        if answer == QMessageBox.Yes:
            self._send_command({
                "cmd": "copyLayer",
                "world": world,
                "chosen": chosen,
                "target": target,
            })

    def _add_layer(self):
        world = self._edit_world_combo.currentText()
        if world:
            self._send_command(
                {"cmd": "addLayer", "world": world},
                await_broadcast="worldChanged",
                pending=self._add_layer_button,
            )

    def _rename_world(self):
        world = self._edit_world_combo.currentText()
        new_name = self._rename_world_input.text().strip()
        if not world or not new_name:
            self._show_error("请选择世界并输入新的世界名称。")
            return
        if new_name == world:
            self._show_error("新名称与当前名称相同。")
            return
        self._send_command(
            {
                "cmd": "renameWorld",
                "world": world,
                "newName": new_name,
            },
            await_broadcast="worldRenamed",
            pending=self._rename_world_button,
        )

    def _launch_core(self, _checked=False):
        if self._core_ready:
            self._set_status("渲染端已在运行。")
            return
        if self._tcp_connected or self._connection_requested:
            self._set_status("正在连接渲染端，请稍候。")
            return
        if self._stop_requested:
            self._show_error("渲染端正在停止，暂时无法拉起。")
            return

        host = self._host_input.text().strip()
        port = self._port_input.value()
        if host not in ("127.0.0.1", "localhost") or port != 45872:
            self._show_error("拉起本机 渲染端 仅支持 127.0.0.1:45872。")
            return

        try:
            with socket.create_connection((host, port), timeout=0.2):
                pass
        except OSError:
            try:
                _start_core_process(self._root)
            except OSError as error:
                self._show_error(f"拉起渲染端 失败：{error}")
                return
            self._launch_pending = True
            self._set_status("正在拉起渲染端……")
        else:
            self._set_status("渲染端 已运行，正在连接……")

        self._connect_to_core()

    def _restart_core(self, _checked=False):
        if not self._core_ready:
            self._show_error("渲染端未就绪，无法重启。")
            return
        self._request_core_stop(restart=True)

    def _stop_core(self, _checked=False):
        self._request_core_stop(restart=False)

    def _request_core_stop(self, restart):
        if not self._core_ready:
            return
        answer = QMessageBox.question(
            self,
            "重启渲染端" if restart else "停止渲染端",
            "确定要重启渲染端 和渲染器吗？" if restart
            else "确定要停止渲染端 和渲染器吗？",
            QMessageBox.Yes | QMessageBox.No,
            QMessageBox.No,
        )
        if answer != QMessageBox.Yes:
            return

        self._restart_requested = restart
        self._stop_requested = True
        self._connection_requested = False
        self._retry_timer.stop()
        self._set_controls_enabled(False)
        if not self._send_command({
            "cmd": "exit",
            "code": 0,
            "reason": "Renderer stopped from UI.",
        }):
            self._stop_requested = False
            self._restart_requested = False
            self._connection_requested = True
            self._set_controls_enabled(self._core_ready)

    def _change_world(self):
        target = self._world_combo.currentText()
        if target and target != self._selected_world:
            self._send_command(
                {"cmd": "changeWorld", "world": target},
                await_broadcast="worldChanged",
                pending=self._change_world_button,
            )

    def _change_texture_pack(self):
        texture_selected = self._texture_pack_combo.currentText()
        if texture_selected and texture_selected != self._texture_selected:
            self._send_command(
                {
                    "cmd": "changeTexturePack",
                    "namespace": self._pack_name,
                    "textureSelected": texture_selected,
                },
                await_broadcast="texturePackChanged",
                pending=self._change_texture_pack_button,
            )

    def _set_frame_rate_limit(self, *_args):
        limit = self._frame_rate_slider.value()
        if limit >= FRAME_RATE_MAX:
            limit = 0
        self._settings["FrameRateLimit"] = limit
        self._update_frame_rate_label(limit)
        self._send_command(
            {"cmd": "setFrameRateLimit", "value": limit},
            await_broadcast="frameRateLimitChanged",
            pending=self._frame_rate_slider,
        )

    def _update_frame_rate_label(self, limit):
        self._frame_rate_label.setText("无限制" if limit <= 0 else f"{limit} FPS")

    def _apply_frame_rate_limit(self, limit):
        if type(limit) is not int:
            self._show_error("渲染端 帧率上限通知无效。")
            return
        limit = max(0, limit)
        self._settings["FrameRateLimit"] = limit
        blocker = QSignalBlocker(self._frame_rate_slider)
        self._frame_rate_slider.setValue(FRAME_RATE_MAX if limit <= 0 else limit)
        del blocker
        self._update_frame_rate_label(limit)

    def _set_ui_scale(self, *_args):
        percent = self._ui_scale_slider.value()
        value = round(percent / 100.0, 2)
        self._settings["UiScale"] = value
        self._update_ui_scale_label(value)
        self._send_command(
            {"cmd": "setUiScale", "value": value},
            await_broadcast="uiScaleChanged",
            pending=self._ui_scale_slider,
        )

    def _update_ui_scale_label(self, value):
        try:
            percent = int(round(float(value) * 100))
        except (TypeError, ValueError):
            percent = 100
        percent = max(UI_SCALE_MIN_PERCENT, min(UI_SCALE_MAX_PERCENT, percent))
        self._ui_scale_label.setText(f"{percent}%")

    def _apply_ui_scale(self, value):
        if isinstance(value, bool) or not isinstance(value, (int, float)):
            self._show_error("渲染端 UI 尺寸通知无效。")
            return
        value = max(
            UI_SCALE_MIN_PERCENT / 100.0,
            min(UI_SCALE_MAX_PERCENT / 100.0, float(value)),
        )
        self._settings["UiScale"] = value
        percent = max(
            UI_SCALE_MIN_PERCENT,
            min(UI_SCALE_MAX_PERCENT, int(round(value * 100))),
        )
        blocker = QSignalBlocker(self._ui_scale_slider)
        self._ui_scale_slider.setValue(percent)
        del blocker
        self._update_ui_scale_label(value)

    def _set_overlay_interval(self, *_args):
        value = self._overlay_interval_combo.currentData()
        if value not in (8, 16, 33):
            value = 8
        self._settings["HotbarOverlayIntervalMs"] = value
        self._send_command(
            {"cmd": "setOverlayInterval", "value": value},
            await_broadcast="overlayIntervalChanged",
            pending=self._overlay_interval_combo,
        )

    def _apply_overlay_interval(self, value):
        if type(value) is not int:
            self._show_error("渲染端 悬浮窗跟随间隔通知无效。")
            return
        if value not in (8, 16, 33):
            value = min((8, 16, 33), key=lambda option: abs(option - value))
        self._settings["HotbarOverlayIntervalMs"] = value
        blocker = QSignalBlocker(self._overlay_interval_combo)
        index = self._overlay_interval_combo.findData(value)
        self._overlay_interval_combo.setCurrentIndex(max(0, index))
        del blocker

    def _set_particles(self, *_args):
        enabled = self._particles_checkbox.isChecked()
        quality = self._particle_quality_input.value()
        self._send_command(
            {
                "cmd": "setParticles",
                "enabled": enabled,
                "quality": quality,
            },
            await_broadcast="particlesChanged",
            pending=[self._particles_checkbox, self._particle_quality_input],
        )

    def _set_tint_settings(self, *_args):
        previous = self._current_tint_state()
        enabled = self._tint_checkbox.isChecked()
        mode = self._tint_mode_combo.currentData()
        if mode not in TINT_MODES:
            mode = "Biome"
        if (enabled, mode) == previous[:2]:
            return
        self._settings["IsAllowTint"] = enabled
        self._settings["TintMode"] = mode
        self._update_tint_gradient_visibility()
        self._send_command(
            self._tint_settings_command(),
            await_broadcast="tintChanged",
            pending=[self._tint_checkbox, self._tint_mode_combo],
        )

    def _tint_settings_command(self):
        return {
            "cmd": "setTintSettings",
            "enabled": self._settings["IsAllowTint"],
            "mode": self._settings["TintMode"],
            "startColor": self._settings["TintGradientStartColor"],
            "endColor": self._settings["TintGradientEndColor"],
            "startAlpha": self._settings["TintGradientStartAlpha"],
            "endAlpha": self._settings["TintGradientEndAlpha"],
        }

    def _current_tint_state(self):
        return (
            self._settings["IsAllowTint"],
            self._settings["TintMode"],
            self._settings["TintGradientStartColor"],
            self._settings["TintGradientEndColor"],
            self._settings["TintGradientStartAlpha"],
            self._settings["TintGradientEndAlpha"],
        )

    def _tint_gradient_color(self, key):
        color_key = (
            "TintGradientStartColor" if key == "start" else "TintGradientEndColor"
        )
        alpha_key = (
            "TintGradientStartAlpha" if key == "start" else "TintGradientEndAlpha"
        )
        color = QColor(self._settings[color_key])
        if not color.isValid():
            color = QColor(DEFAULT_TINT_GRADIENT_START)
        color.setAlpha(max(0, min(255, int(self._settings[alpha_key]))))
        return color

    def _begin_tint_gradient_edit(self):
        if not self._tint_gradient_timer.isActive():
            self._tint_pending_previous = self._current_tint_state()

    def _end_tint_gradient_edit(self, key):
        self._refresh_tint_gradient_controls(key)
        if self._settings["TintMode"] == "CustomGradient":
            self._tint_gradient_timer.start(200)

    def _on_tint_hue_changed(self, key, value):
        current = self._tint_gradient_color(key)
        _hue, saturation, brightness, _alpha = current.getHsv()
        if saturation <= 0:
            saturation = 200
        if brightness <= 0:
            brightness = 220
        color = QColor.fromHsv(value, saturation, brightness)
        self._set_tint_gradient_rgb(key, color.name())

    def _on_tint_saturation_changed(self, key, value):
        current = self._tint_gradient_color(key)
        hue, _saturation, brightness, _alpha = current.getHsv()
        if hue < 0:
            hue = 0
        if brightness <= 0:
            brightness = 220
        color = QColor.fromHsv(hue, value, brightness)
        self._set_tint_gradient_rgb(key, color.name())

    def _on_tint_alpha_changed(self, key, value):
        alpha_key = (
            "TintGradientStartAlpha" if key == "start" else "TintGradientEndAlpha"
        )
        self._begin_tint_gradient_edit()
        self._settings[alpha_key] = max(0, min(255, int(value)))
        self._end_tint_gradient_edit(key)

    def _set_tint_gradient_rgb(self, key, value):
        color = _normalize_hex_color(value)
        if color is None:
            return False
        self._begin_tint_gradient_edit()
        self._settings[
            "TintGradientStartColor" if key == "start" else "TintGradientEndColor"
        ] = color
        self._end_tint_gradient_edit(key)
        return True

    def _on_tint_hex_committed(self, key):
        _swatch, hex_input, _hue, _saturation, _alpha = self._tint_gradient_controls[key]
        if self._set_tint_gradient_rgb(key, hex_input.text()):
            return
        self._refresh_tint_gradient_controls(key)
        self._show_error(f"颜色格式无效：{hex_input.text()}（应为 #RRGGBB）")

    def _refresh_tint_gradient_controls(self, key):
        swatch, hex_input, hue_slider, saturation_slider, alpha_slider = (
            self._tint_gradient_controls[key]
        )
        color = self._tint_gradient_color(key)
        self._set_tint_swatch(swatch, color)
        hue, saturation, _brightness, alpha = color.getHsv()
        for widget, value in (
            (hex_input, color.name().upper()),
            (hue_slider, hue if hue >= 0 else 0),
            (saturation_slider, saturation),
            (alpha_slider, alpha),
        ):
            blocker = QSignalBlocker(widget)
            if isinstance(widget, QLineEdit):
                widget.setText(value)
            else:
                widget.setValue(value)
            del blocker

    def _apply_tint_gradient_controls(self, start, end, start_alpha, end_alpha):
        self._settings["TintGradientStartColor"] = (
            _normalize_hex_color(start) or DEFAULT_TINT_GRADIENT_START
        )
        self._settings["TintGradientEndColor"] = (
            _normalize_hex_color(end) or DEFAULT_TINT_GRADIENT_END
        )
        self._settings["TintGradientStartAlpha"] = max(0, min(255, int(start_alpha)))
        self._settings["TintGradientEndAlpha"] = max(0, min(255, int(end_alpha)))
        for key in ("start", "end"):
            self._refresh_tint_gradient_controls(key)

    @staticmethod
    def _set_tint_swatch(swatch, color):
        swatch.setStyleSheet(
            "background-color: rgba({0}, {1}, {2}, {3});"
            " border: 1px solid #808080;".format(
                color.red(), color.green(), color.blue(), color.alpha()
            )
        )

    def _update_tint_gradient_visibility(self):
        self._tint_gradient_widget.setVisible(
            self._settings["TintMode"] == "CustomGradient"
        )

    def _commit_tint_gradient(self):
        if self._settings["TintMode"] != "CustomGradient":
            return
        self._tint_pending_previous = None
        self._send_command(
            self._tint_settings_command(),
            await_broadcast="tintChanged",
        )

    def _set_editing(self, value):
        self._send_command(
            {"cmd": "setEditing", "value": bool(value)},
            await_broadcast="editingChanged",
            pending=self._editing_checkbox,
        )

    def _reset_edit_switch(self):
        self._send_command(
            {"cmd": "resetEditButton"},
            await_broadcast="editButtonReset",
            pending=self._reset_edit_button_button,
        )

    def _set_translucent(self, value):
        self._send_command(
            {"cmd": "setTranslucent", "value": bool(value)},
            await_broadcast="translucentChanged",
            pending=self._translucent_checkbox,
        )

    def _set_smooth(self, value):
        self._send_command(
            {"cmd": "setSmooth", "value": bool(value)},
            await_broadcast="smoothChanged",
            pending=self._smooth_checkbox,
        )

    def _set_animation(self, value):
        self._send_command(
            {"cmd": "setAnimation", "value": bool(value)},
            await_broadcast="animationChanged",
            pending=self._animation_checkbox,
        )

    def _toggle_top(self, checked):
        target = bool(checked)
        if not self._send_command(
            {"cmd": "toggleTop", "value": target},
            await_broadcast="configChanged",
            pending=self._always_on_top_checkbox,
        ):
            self._set_checkbox(
                self._always_on_top_checkbox,
                self._settings.get("IsAlwaysOnTop", False),
            )

    def _set_hardware_acceleration(self, value):
        """切换渲染后端：只写配置，重启渲染端后生效。"""
        enabled = bool(value)
        self._settings["UseHardwareAcceleration"] = enabled
        self._hardware_accel_hint.setText("正在写入配置……")
        self._hardware_accel_hint.setVisible(True)
        self._send_command(
            {"cmd": "setHardwareAcceleration", "value": enabled},
            await_broadcast="hardwareAccelerationChanged",
            pending=self._hardware_accel_checkbox,
        )

    def _set_particle_overflow(self, value):
        """粒子是否允许飘出世界：只写配置，重启渲染端后生效（窗口尺寸要重建）。"""
        enabled = bool(value)
        self._settings["ParticleOverflow"] = enabled
        self._particle_overflow_hint.setText("正在写入配置……")
        self._particle_overflow_hint.setVisible(True)
        self._send_command(
            {"cmd": "setParticleOverflow", "value": enabled},
            await_broadcast="particleOverflowChanged",
            pending=self._particle_overflow_checkbox,
        )

    def _set_block_sounds(self, value):
        """破坏/放置音效开关：写配置并即时生效，不需要重启。"""
        enabled = bool(value)
        self._settings["UseBlockSounds"] = enabled
        self._block_sounds_hint.setText("正在写入配置……")
        self._block_sounds_hint.setVisible(True)
        self._send_command(
            {"cmd": "setBlockSounds", "value": enabled},
            await_broadcast="blockSoundsChanged",
            pending=self._block_sounds_checkbox,
        )

    def _set_lighting(self, value):
        """切换光照：写配置即时生效（GL 下由渲染端决定是否走光照路径）。"""
        enabled = bool(value)
        self._settings["UseLighting"] = enabled
        self._lighting_hint.setText("正在写入配置……")
        self._lighting_hint.setVisible(True)
        self._send_command(
            {"cmd": "setLighting", "value": enabled},
            await_broadcast="lightingChanged",
            pending=self._lighting_checkbox,
        )

    def _update_lighting_enabled(self, *_args):
        """光照跟随平滑光照：平滑光照关闭时光照开关同步置灰（渲染端也不再计算光照）。"""
        smooth = self._smooth_checkbox.isChecked()
        self._lighting_checkbox.setEnabled(self._core_ready and smooth)
        if not smooth and self._core_ready:
            self._lighting_hint.setText("平滑光照已关闭，光照计算同步停用。")
            self._lighting_hint.setVisible(True)

    def _update_gpu_adapter_visibility(self, *_args):
        """显卡候选框只在硬件加速开启时出现（GDI+ 软件渲染没有显卡可选）。"""
        enabled = self._hardware_accel_checkbox.isChecked()
        self._gpu_adapter_combo.setVisible(enabled)
        self._gpu_adapter_combo.setEnabled(enabled and self._core_ready)
        self._gpu_active_label.setVisible(enabled and bool(self._gpu_active_label.text()))

    def _apply_displays(self, displays, selected):
        """填充"播放显示器"候选框（渲染端用 Screen.DeviceName 标识每块屏）。"""
        entries = []
        if isinstance(displays, list):
            for display in displays:
                if not isinstance(display, dict):
                    continue
                device = display.get("device")
                if not isinstance(device, str) or not device:
                    continue
                index = display.get("index")
                number = index + 1 if type(index) is int else len(entries) + 1
                bounds = display.get("bounds") if isinstance(display.get("bounds"), dict) else {}
                width, height = bounds.get("width"), bounds.get("height")
                label = f"显示器 {number}"
                if type(width) is int and type(height) is int:
                    label += f"（{width}×{height}）"
                if display.get("primary") is True:
                    label += " · 主屏"
                x, y = bounds.get("x"), bounds.get("y")
                if type(x) is int and type(y) is int:
                    label += f" @({x},{y})"
                entries.append((label, device))

        self._display_entries = [value for _, value in entries]
        target = selected if isinstance(selected, str) else ""
        blocker = QSignalBlocker(self._display_combo)
        self._display_combo.clear()
        for label, value in entries:
            self._display_combo.addItem(label, value)
        index = self._display_combo.findData(target)
        if index < 0 and entries:
            index = 0
        self._display_combo.setCurrentIndex(max(0, index))
        del blocker

        self._display_hint.setText(
            f"共 {len(entries)} 块显示器；选择后立即把世界挪到该屏。"
        )
        self._display_hint.setVisible(bool(entries))

    def _set_display(self, _index):
        if not self._core_ready:
            return
        device = self._display_combo.currentData()
        if not isinstance(device, str) or not device:
            return
        self._send_command(
            {"cmd": "setDisplay", "device": device},
            await_broadcast="displayChanged",
            pending=self._display_combo,
        )

    def _apply_gpu_adapters(self, adapters, preferred):
        entries = [("自动（高性能）", "")]
        if isinstance(adapters, list):
            for adapter in adapters:
                if not isinstance(adapter, dict):
                    continue
                name = adapter.get("name")
                if not isinstance(name, str) or not name.strip() or adapter.get("software"):
                    continue
                label = name
                memory = adapter.get("memoryMiB")
                if type(memory) is int and memory > 0:
                    label = f"{name}（{memory} MiB）"
                if adapter.get("highPerformance") is True:
                    label += " · 高性能"
                entries.append((label, name))

        self._gpu_adapters = [value for _, value in entries]
        target = preferred if isinstance(preferred, str) else ""
        blocker = QSignalBlocker(self._gpu_adapter_combo)
        self._gpu_adapter_combo.clear()
        for label, value in entries:
            self._gpu_adapter_combo.addItem(label, value)
        index = self._gpu_adapter_combo.findData(target)
        self._gpu_adapter_combo.setCurrentIndex(max(0, index))
        del blocker
        self._update_gpu_adapter_visibility()

    def _set_gpu_adapter(self, _index):
        if not self._core_ready:
            return
        name = self._gpu_adapter_combo.currentData()
        if not isinstance(name, str):
            name = ""
        self._settings["PreferredGpu"] = name
        self._set_status(
            "正在切换显卡（需要时渲染端会自行重启）……" if name else "正在改回自动选择显卡……"
        )
        self._send_command(
            {"cmd": "setGpuAdapter", "name": name},
            await_broadcast="gpuAdapterChanged",
            pending=self._gpu_adapter_combo,
        )

    def _set_connected_textures(self, value):
        """切换玻璃系连接纹理：只写配置，重启渲染端后生效。"""
        enabled = bool(value)
        self._settings["UseConnectedTextures"] = enabled
        self._connected_textures_hint.setText("正在写入配置……")
        self._connected_textures_hint.setVisible(True)
        self._send_command(
            {"cmd": "setConnectedTextures", "value": enabled},
            await_broadcast="connectedTexturesChanged",
            pending=self._connected_textures_checkbox,
        )

    def _set_zoom(self):
        self._send_command(
            {
                "cmd": "setZoom",
                "world": self._selected_world,
                "zoom": self._zoom_input.value(),
            },
            await_broadcast="worldZoomChanged",
            pending=self._apply_zoom_button,
        )

    def _set_world_origin(self):
        world = self._edit_world_combo.currentText()
        if not world:
            self._show_error("请选择世界。")
            return
        self._send_command({
            "cmd": "setWorldOrigin",
            "world": world,
            "origin": [self._origin_x_input.value(), self._origin_y_input.value()],
            "modeX": self._origin_mode_x_combo.currentData(),
            "modeY": self._origin_mode_y_combo.currentData(),
        })

    def _on_core_message(self, message):
        message_type = message.get("type")
        if message_type:
            self._apply_notification(message)
            return

        if "ok" not in message:
            self._show_error(f"无法识别服务端消息：{message}")
            return

        if not message["ok"]:
            self._release_awaiting()
            self._show_error(message.get("error", "服务端拒绝了命令。"))
            # 命令被拒时 UI 里的开关已经翻过去了，必须重新拉一次真实状态，
            # 否则界面会一直和渲染端不一致（例如窗口句柄还没创建时的短暂窗口）
            self._send_command({"cmd": "getStatus"})
            return

        if "world" in message and "editing" in message:
            self._apply_status(message)
            return

        self._set_status("服务端已执行。")

    def _apply_status(self, message):
        """用 getStatus 的完整快照初始化全部控件——这是 UI 唯一的状态来源。"""
        if "world" not in message or "editing" not in message:
            self._show_error("服务端状态响应缺少 world 或 editing 字段。")
            return False

        self._worlds = self._normalize_worlds(
            message.get("worlds"), message.get("worldList")
        )
        self._texture_packs = self._normalize_texture_packs(
            message.get("texturePacks")
        )
        self._hotbar = self._normalize_hotbar_state(message.get("hotbar"))

        self._selected_world = str(message["world"])
        self._settings["IsEditing"] = bool(message["editing"])
        self._settings["IsAllowTranslucent"] = bool(
            message.get("translucent", False)
        )
        # 迟到的 getStatus 可能是在用户刚点完开关之前生成的快照，
        # 这时不能拿旧值盖掉刚发出的命令，等它的广播回来再说
        flags_pending = self._render_flags_pending()
        topmost_pending = "configChanged" in self._awaiting

        if not flags_pending:
            self._settings["IsAllowSmooth"] = bool(message.get("smooth", False))

        animation_enabled = message.get("animationsEnabled", True)
        if type(animation_enabled) is not bool:
            self._show_error("服务端状态中的动画配置无效。")
            animation_enabled = True
        self._settings["IsAllowAnimation"] = animation_enabled
        if not topmost_pending:
            self._settings["IsAlwaysOnTop"] = bool(message.get("alwaysOnTop", False))

        hardware = message.get("hardwareAcceleration")
        if type(hardware) is bool:
            self._settings["UseHardwareAcceleration"] = hardware
        lighting = message.get("useLighting")
        if type(lighting) is bool and not flags_pending:
            self._settings["UseLighting"] = lighting
        connected = message.get("connectedTextures")
        if type(connected) is bool:
            self._settings["UseConnectedTextures"] = connected
        overflow = message.get("particleOverflow")
        if type(overflow) is bool:
            self._settings["ParticleOverflow"] = overflow
        overflow_supported = message.get("particleOverflowSupported")
        if overflow_supported is False:
            self._particle_overflow_hint.setText(
                "GDI+ 后端不支持粒子飘出世界（窗口恒等于世界）。"
            )
            self._particle_overflow_hint.setVisible(True)
        elif message.get("particleOverflowActive") is True:
            self._particle_overflow_hint.setText("粒子可飘出世界已生效。")
            self._particle_overflow_hint.setVisible(bool(overflow))
        block_sounds = message.get("blockSounds")
        if type(block_sounds) is bool:
            self._settings["UseBlockSounds"] = block_sounds
            self._block_sounds_checkbox.setChecked(block_sounds)
        active = message.get("hardwareAccelerationActive")
        if type(active) is bool:
            if active:
                self._hardware_accel_hint.setText("当前正在使用 OpenGL 硬件加速。")
            elif hardware is True:
                self._hardware_accel_hint.setText(
                    "配置要求硬件加速，但当前实际运行在 GDI+（OpenGL 初始化失败，已自动回退）。"
                )
            else:
                self._hardware_accel_hint.setText("当前运行在 GDI+ 软件渲染。")
            self._hardware_accel_hint.setVisible(True)

        self._apply_gpu_adapters(message.get("gpuAdapters"), message.get("gpuPreferred"))
        active_gpu = message.get("gpuActive")
        preference = message.get("gpuPreference")
        parts = []
        if isinstance(active_gpu, str) and active_gpu:
            parts.append(f"当前 OpenGL 实际使用：{active_gpu}")
        if isinstance(preference, str) and preference:
            parts.append(f"Windows 显卡偏好：{preference}")
        self._gpu_active_label.setText(" ｜ ".join(parts))
        self._update_gpu_adapter_visibility()

        self._apply_texture_pack_config(
            message.get("textureSelected", "Default"),
            message.get("fallbackTexture", "Default"),
            message.get("packName", "minecraft"),
        )

        particles_enabled = message.get("particlesEnabled", True)
        particle_quality = message.get("particleQuality", 2)
        if type(particles_enabled) is not bool or type(particle_quality) is not int:
            self._show_error("服务端状态中的粒子配置无效。")
            particles_enabled, particle_quality = True, 2
        self._apply_particle_settings(particles_enabled, particle_quality)

        self._apply_frame_rate_limit(message.get("frameRateLimit", 60))
        self._apply_overlay_interval(message.get("hotbarOverlayIntervalMs", 8))
        self._apply_ui_scale(message.get("uiScale", 1.0))

        tint_enabled = message.get("tintEnabled", True)
        tint_mode = message.get("tintMode", "Biome")
        if (
            type(tint_enabled) is not bool
            or not isinstance(tint_mode, str)
            or tint_mode not in TINT_MODES
        ):
            self._show_error("服务端状态中的着色配置无效。")
            tint_enabled, tint_mode = True, "Biome"
        self._apply_tint_settings(
            tint_enabled,
            tint_mode,
            message.get("tintStartColor"),
            message.get("tintEndColor"),
            message.get("tintStartAlpha"),
            message.get("tintEndAlpha"),
        )

        if "smoothSettings" in message:
            self._set_smooth_settings(message["smoothSettings"])

        self._refresh_worlds()
        self._refresh_texture_packs()
        self._refresh_layer_lock_from_hotbar()
        self._update_block_coordinate_ranges(self._selected_world)

        self._set_checkbox(self._editing_checkbox, self._settings["IsEditing"])
        self._set_checkbox(
            self._translucent_checkbox, self._settings["IsAllowTranslucent"]
        )
        if not flags_pending:
            self._set_checkbox(self._smooth_checkbox, self._settings["IsAllowSmooth"])
        self._set_checkbox(
            self._animation_checkbox, self._settings["IsAllowAnimation"]
        )
        if not topmost_pending:
            self._set_checkbox(
                self._always_on_top_checkbox, self._settings["IsAlwaysOnTop"]
            )
        self._set_checkbox(
            self._hardware_accel_checkbox,
            self._settings["UseHardwareAcceleration"],
        )
        self._set_checkbox(
            self._connected_textures_checkbox,
            self._settings.get("UseConnectedTextures", True),
        )
        if not flags_pending:
            self._set_checkbox(
                self._lighting_checkbox,
                self._settings.get("UseLighting", True),
            )
        self._set_current_zoom(self._load_world_zoom(self._selected_world))

        self._status_timer.stop()
        self._core_ready = True
        self._launch_pending = False
        self._last_error = ""
        self._connection_status.setText("已连接")
        self._release_awaiting()
        self._set_controls_enabled(True)
        self._update_lighting_enabled()
        self._update_gpu_adapter_visibility()
        self._apply_displays(message.get("displays"), message.get("displaySelected"))
        self._set_status("已与服务端同步。")
        return True

    def _apply_particle_settings(self, enabled, quality):
        if type(enabled) is not bool or type(quality) is not int:
            self._show_error("渲染端 粒子配置必须是布尔值和整数。")
            return
        quality = min(max(quality, 1), 3)
        self._settings["IsAllowParticles"] = enabled
        self._settings["ParticleQuality"] = quality
        self._set_checkbox(self._particles_checkbox, enabled)
        blocker = QSignalBlocker(self._particle_quality_input)
        self._particle_quality_input.setValue(quality)
        del blocker

    def _apply_tint_settings(
        self,
        enabled,
        mode,
        start_color=None,
        end_color=None,
        start_alpha=None,
        end_alpha=None,
        force=False,
    ):
        if (
            type(enabled) is not bool
            or not isinstance(mode, str)
            or mode not in TINT_MODES
        ):
            self._show_error("渲染端 着色配置必须包含有效的布尔开关和模式。")
            return
        self._settings["IsAllowTint"] = enabled
        self._settings["TintMode"] = mode
        self._set_checkbox(self._tint_checkbox, enabled)
        blocker = QSignalBlocker(self._tint_mode_combo)
        self._tint_mode_combo.setCurrentIndex(self._tint_mode_combo.findData(mode))
        del blocker
        # 用户正在拖动渐变控件时不要用命令回执覆盖尚未提交的颜色
        if force or not self._tint_gradient_timer.isActive():
            if force:
                self._tint_gradient_timer.stop()
            changed = False
            start = _normalize_hex_color(start_color)
            end = _normalize_hex_color(end_color)
            if start is not None:
                self._settings["TintGradientStartColor"] = start
                changed = True
            if end is not None:
                self._settings["TintGradientEndColor"] = end
                changed = True
            for alpha_key, alpha in (
                ("TintGradientStartAlpha", start_alpha),
                ("TintGradientEndAlpha", end_alpha),
            ):
                if type(alpha) is not int or not 0 <= alpha <= 255:
                    continue
                self._settings[alpha_key] = alpha
                changed = True
            if changed:
                self._apply_tint_gradient_controls(
                    self._settings["TintGradientStartColor"],
                    self._settings["TintGradientEndColor"],
                    self._settings["TintGradientStartAlpha"],
                    self._settings["TintGradientEndAlpha"],
                )
            self._tint_pending_previous = None
        self._update_tint_gradient_visibility()

    def _apply_notification(self, message):
        message_type = message.get("type")
        if message_type:
            self._release_awaiting_for(message_type)

        if message_type == "editingChanged":
            value = bool(message.get("value", False))
            self._settings["IsEditing"] = value
            self._set_checkbox(self._editing_checkbox, value)
        elif message_type == "editButtonReset":
            self._set_status("编辑开关已重置到默认位置和钻石镐图标。")
        elif message_type == "editButtonMaterialChanged":
            material = message.get("value", message.get("material", ""))
            self._set_status(f"编辑开关图标已切换为：{material}")
        elif message_type == "translucentChanged":
            value = bool(message.get("value", False))
            self._settings["IsAllowTranslucent"] = value
            self._set_checkbox(self._translucent_checkbox, value)
        elif message_type == "smoothChanged":
            value = message.get("value")
            smooth = value if type(value) is bool else bool(message.get("value", False))
            self._settings["IsAllowSmooth"] = smooth
            use_lighting = message.get("useLighting")
            if type(use_lighting) is bool:
                self._settings["UseLighting"] = use_lighting
                self._set_checkbox(self._lighting_checkbox, use_lighting)
            self._set_checkbox(self._smooth_checkbox, smooth)
            self._update_lighting_enabled()
        elif message_type == "renderFlagsChanged":
            # 渲染端的真实状态（世界重载/配置重读后也会推一次），UI 照抄即可
            smooth = message.get("smooth")
            use_lighting = message.get("useLighting")
            if type(smooth) is bool:
                self._settings["IsAllowSmooth"] = smooth
                self._set_checkbox(self._smooth_checkbox, smooth)
            if type(use_lighting) is bool:
                self._settings["UseLighting"] = use_lighting
                self._set_checkbox(self._lighting_checkbox, use_lighting)
            self._update_lighting_enabled()
        elif message_type == "animationChanged":
            value = message.get("value")
            if type(value) is not bool:
                self._show_error("渲染端 动画配置通知无效。")
            else:
                self._settings["IsAllowAnimation"] = value
                self._set_checkbox(self._animation_checkbox, value)
        elif message_type == "frameRateLimitChanged":
            self._apply_frame_rate_limit(message.get("value"))
        elif message_type == "overlayIntervalChanged":
            self._apply_overlay_interval(message.get("value"))
        elif message_type == "uiScaleChanged":
            self._apply_ui_scale(message.get("value", message.get("effective")))
            percent = int(round(float(self._settings.get("UiScale", 1.0)) * 100))
            if message.get("restartRequired") is True:
                self._set_status(
                    f"主程序 UI 尺寸已保存为 {percent}%，重启渲染端后生效。"
                )
            else:
                self._set_status(f"主程序 UI 尺寸已调整为 {percent}%。")
        elif message_type == "smoothSettingsChanged":
            self._set_smooth_settings(message.get("value"))
        elif message_type == "particlesChanged":
            enabled = message.get("enabled")
            quality = message.get("quality")
            if type(enabled) is not bool or type(quality) is not int:
                self._show_error("渲染端 粒子配置通知无效。")
            else:
                self._apply_particle_settings(enabled, quality)
        elif message_type == "tintChanged":
            enabled = message.get("enabled")
            mode = message.get("mode")
            if (
                type(enabled) is not bool
                or not isinstance(mode, str)
                or mode not in TINT_MODES
            ):
                self._show_error("渲染端 着色配置通知无效。")
            else:
                self._apply_tint_settings(
                    enabled,
                    mode,
                    message.get("startColor"),
                    message.get("endColor"),
                    message.get("startAlpha"),
                    message.get("endAlpha"),
                )
        elif message_type == "texturePackChanged":
            self._apply_texture_pack_config(
                message.get("textureSelected"),
                message.get("fallbackTexture"),
                message.get("namespace"),
            )
        elif message_type == "worldOriginChanged":
            world = message.get("world")
            if world == self._edit_world_combo.currentText():
                self._update_block_coordinate_ranges(world)
        elif message_type == "configChanged" and message.get("key") == "IsAlwaysOnTop":
            value = bool(message.get("value", False))
            self._settings["IsAlwaysOnTop"] = value
            self._set_checkbox(self._always_on_top_checkbox, value)
        elif message_type == "hardwareAccelerationChanged":
            value = message.get("value")
            if type(value) is bool:
                self._settings["UseHardwareAcceleration"] = value
                self._set_checkbox(self._hardware_accel_checkbox, value)
            self._hardware_accel_hint.setText(
                "已写入配置：重启渲染端后生效。"
            )
            self._hardware_accel_hint.setVisible(True)
            self._set_status(
                "硬件加速设置已保存，重启渲染端后生效（停止渲染端再点“拉起渲染端”）。"
            )
        elif message_type == "particleOverflowChanged":
            value = message.get("value")
            if type(value) is bool:
                self._settings["ParticleOverflow"] = value
                self._set_checkbox(self._particle_overflow_checkbox, value)
            if message.get("supported") is False:
                self._particle_overflow_hint.setText(
                    "GDI+ 后端不支持粒子飘出世界，重启后仍按关闭处理。"
                )
                self._set_status("当前后端不支持粒子飘出世界（GDI+）。")
            else:
                self._particle_overflow_hint.setText("已写入配置：重启渲染端后生效。")
                self._set_status("粒子飘出世界设置已保存，重启渲染端后生效。")
            self._particle_overflow_hint.setVisible(True)
        elif message_type == "blockSoundsChanged":
            value = message.get("value")
            if type(value) is bool:
                self._settings["UseBlockSounds"] = value
                self._set_checkbox(self._block_sounds_checkbox, value)
                self._block_sounds_hint.setText(
                    "音效已开启。" if value else "音效已关闭。"
                )
                self._block_sounds_hint.setVisible(True)
                self._set_status(
                    "破坏/放置音效已开启。" if value else "破坏/放置音效已关闭。"
                )
        elif message_type == "lightingChanged":
            value = message.get("value")
            if type(value) is bool:
                self._settings["UseLighting"] = value
                self._set_checkbox(self._lighting_checkbox, value)
            smooth = message.get("smooth")
            if type(smooth) is bool:
                self._settings["IsAllowSmooth"] = smooth
                self._set_checkbox(self._smooth_checkbox, smooth)
            self._update_lighting_enabled()
            self._lighting_hint.setText("已生效（仅 OpenGL 后端）。")
            self._lighting_hint.setVisible(True)
            self._set_status("光照设置已更新。")
        elif message_type == "gpuAdapterChanged":
            value = message.get("value")
            preferred = value if isinstance(value, str) else ""
            self._settings["PreferredGpu"] = preferred
            blocker = QSignalBlocker(self._gpu_adapter_combo)
            index = self._gpu_adapter_combo.findData(preferred)
            self._gpu_adapter_combo.setCurrentIndex(max(0, index))
            del blocker
            detail = message.get("detail")
            if message.get("restartRequired") is True:
                self._core_ready = False
                self._set_status(
                    f"正在重启渲染端以切换显卡……{detail if isinstance(detail, str) else ''}"
                )
            else:
                self._set_status(
                    detail if isinstance(detail, str) and detail
                    else "首选显卡已保存。"
                )
        elif message_type == "displayChanged":
            self._apply_displays(message.get("displays"), message.get("device"))
            self._set_status("世界已挪到所选显示器。")
        elif message_type == "displaysChanged":
            self._apply_displays(message.get("displays"), message.get("device"))
            self._set_status("显示器布局已变化，候选列表已刷新。")
        elif message_type == "connectedTexturesChanged":
            value = message.get("value")
            if type(value) is bool:
                self._settings["UseConnectedTextures"] = value
                self._set_checkbox(self._connected_textures_checkbox, value)
            self._connected_textures_hint.setText("已写入配置：重启渲染端后生效。")
            self._connected_textures_hint.setVisible(True)
            self._set_status(
                "连接纹理设置已保存，重启渲染端后生效（停止渲染端再点“拉起渲染端”）。"
            )
        elif message_type == "worldChanged":
            world = message.get("value")
            if isinstance(world, str):
                self._selected_world = world
                self._refresh_worlds()
                self._set_current_zoom(self._load_world_zoom(world))
                self._refresh_layer_lock_from_hotbar()
        elif message_type == "worldRenamed":
            old_name = message.get("oldName")
            new_name = message.get("newName")
            if isinstance(old_name, str) and isinstance(new_name, str):
                edit_world_renamed = self._edit_world_combo.currentText() == old_name
                selected_world_renamed = self._selected_world == old_name
                if selected_world_renamed:
                    self._selected_world = new_name
                self._refresh_worlds()
                if edit_world_renamed:
                    self._edit_world_combo.setCurrentText(new_name)
                    self._refresh_world_editor_worlds()
                    self._edit_world_combo.setCurrentText(new_name)
                    self._update_block_coordinate_ranges(new_name)
                if selected_world_renamed:
                    self._set_current_zoom(self._load_world_zoom(new_name))
        elif message_type == "worldZoomChanged":
            world = message.get("world")
            if world == self._selected_world:
                try:
                    self._current_zoom = float(message["zoom"])
                except (KeyError, TypeError, ValueError) as error:
                    self._show_error(f"服务端缩放通知无效：{error}")
                else:
                    self._set_current_zoom(self._current_zoom)
                    info = self._world_info(world)
                    if info is not None:
                        info["zoom"] = self._current_zoom
        elif message_type == "worldListChanged":
            self._worlds = self._normalize_worlds(message.get("worlds"))
            self._refresh_worlds()
            self._refresh_world_editor_worlds()
            target_world = self._edit_world_combo.currentText()
            if self._world_info(target_world) is None:
                target_world = self._selected_world
            self._update_block_coordinate_ranges(target_world)
            if self._selected_world:
                self._set_current_zoom(self._load_world_zoom(self._selected_world))
        elif message_type == "hotbarChanged":
            self._pending_hotbar_changed = message
            self._hotbar_changed_timer.start(40)
        elif message_type == "layerSelectedChanged":
            value = message.get("value")
            if type(value) is int:
                self._hotbar["LayerSelected"] = value
                self._refresh_layer_lock_from_hotbar()
                if value >= 0:
                    self._set_status(f"已锁定图层 Z={value}，渲染端将只编辑该层")
                else:
                    self._set_status("已取消图层锁定")

    def _apply_pending_hotbar_changed(self):
        message = self._pending_hotbar_changed
        self._pending_hotbar_changed = None
        if not isinstance(message, dict):
            return

        previous_layer = (
            self._hotbar.get("LayerSelected", -1)
            if isinstance(self._hotbar, dict)
            else None
        )
        self._hotbar = self._normalize_hotbar_state(message.get("hotbar"))
        current_layer = self._hotbar.get("LayerSelected", -1)
        if (
            not getattr(self, "_hotbar_layer_lock_synced", False)
            or previous_layer != current_layer
        ):
            self._refresh_layer_lock_from_hotbar()

        slot = self._hotbar["Slots"][self._hotbar["SelectedSlot"]]
        self._set_status(
            f"快捷栏第 {self._hotbar['SelectedSlot'] + 1} 栏已同步为 "
            f"{slot['Id'] or '空'}"
        )

    @staticmethod
    def _set_checkbox(checkbox, checked):
        blocker = QSignalBlocker(checkbox)
        checkbox.setChecked(bool(checked))
        del blocker

    def _set_current_zoom(self, zoom):
        self._current_zoom = zoom
        blocker = QSignalBlocker(self._zoom_input)
        self._zoom_input.setValue(zoom)
        del blocker

    def _set_status(self, text, is_error=False):
        if self._status_label.text() != text:
            self._status_label.setText(text)
        color = "#b00020" if is_error else ""
        style = f"color: {color};" if color else ""
        if self._status_label.styleSheet() != style:
            self._status_label.setStyleSheet(style)

    def _show_error(self, text):
        self._last_error = text
        self._set_status(text, is_error=True)


def main():
    app = QApplication(sys.argv)
    root = _application_root()
    try:
        with socket.create_connection(("127.0.0.1", 45872), timeout=0.2):
            core_is_running = True
    except OSError:
        core_is_running = False

    if not core_is_running:
        try:
            _start_core_process(root)
        except OSError as error:
            startup_error = f"启动 渲染端 失败：{error}"
        else:
            startup_error = ""
    else:
        startup_error = ""

    window = MysteryWindow()
    window.show()
    if startup_error:
        window._show_error(startup_error)
    return app.exec()


if __name__ == "__main__":
    raise SystemExit(main())
