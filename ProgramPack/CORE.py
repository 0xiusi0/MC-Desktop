# -*- coding: utf-8 -*-
# Designed & Programmed By Theseus_Xiusi

import os
import sys
import json
import math
import tempfile
import threading
from datetime import datetime
from pathlib import Path
import time
import subprocess
import socket

SMOOTH_SETTING_RANGES = {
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
SHADOW_PRESET_NAMES = (*SHADOW_ALPHA_PRESETS, "custom")


def NormalizeCustomAlphas(values, strict=False):
    valid = (
        isinstance(values, list)
        and len(values) == 4
        and all(
            isinstance(value, int) and not isinstance(value, bool) and 0 <= value <= 255
            for value in values
        )
        and all(values[index] < values[index + 1] for index in range(3))
    )
    if not valid:
        if strict:
            raise ValueError("CustomAlphas must contain four increasing integers from 0 to 255.")
        return list(SHADOW_ALPHA_PRESETS["mc"])
    return list(values)


def NormalizeSmoothSettings(values, strict=False):
    if not isinstance(values, dict):
        if strict:
            raise ValueError("SmoothSettings must be an object.")
        values = {}

    normalized = {}
    for key, (default, minimum, maximum) in SMOOTH_SETTING_RANGES.items():
        value = values.get(key, default)
        if isinstance(value, bool) or not isinstance(value, (int, float)):
            if strict:
                raise ValueError(f"SmoothSettings.{key} must be a finite number.")
            value = default
        try:
            numeric_value = float(value)
        except (OverflowError, ValueError):
            if strict:
                raise ValueError(f"SmoothSettings.{key} must be a finite number.")
            numeric_value = default
        if not math.isfinite(numeric_value):
            if strict:
                raise ValueError(f"SmoothSettings.{key} must be a finite number.")
            numeric_value = default
        normalized[key] = min(max(numeric_value, minimum), maximum)

    shadow_preset = values.get("ShadowPreset", "mc")
    if not isinstance(shadow_preset, str) or shadow_preset not in SHADOW_PRESET_NAMES:
        if strict:
            raise ValueError("SmoothSettings.ShadowPreset is invalid.")
        shadow_preset = "mc"
    normalized["ShadowPreset"] = shadow_preset
    normalized["CustomAlphas"] = NormalizeCustomAlphas(values.get("CustomAlphas"), strict)
    return normalized


#导入依赖

def GetAppPath() -> str:

    if globals().get("__compiled__"):
        return str(Path(__compiled__.containing_dir).resolve())

    if getattr(sys, "frozen", False):
        return str(Path(sys.executable).resolve().parent)

    script_dir = Path(__file__).resolve().parent
    if script_dir.name.lower() == "programpack":
        return str(script_dir.parent)
    return str(script_dir)

root : str = GetAppPath()

#获取根目录

def _ReplaceWithRetry(Src: str, Dst: str, Retries: int) -> None:
    for i in range(Retries):
        try:
            os.replace(Src, Dst)
            return
        except PermissionError:
            if i == Retries - 1:
                raise
            time.sleep(0.05)

def AtomicWriteJson(TargetPath: str, Data: dict, Retries: int = 3) -> None:
    Dir = os.path.dirname(TargetPath)
    os.makedirs(Dir, exist_ok=True)

    Fd, Tmp = tempfile.mkstemp(dir=Dir, prefix=".tmp_", suffix=".json")
    try:
        with os.fdopen(Fd, "w", encoding="utf-8") as f:
            json.dump(Data, f, ensure_ascii=False, indent=4)
            f.flush()
            os.fsync(f.fileno())
        _ReplaceWithRetry(Tmp, TargetPath, Retries)
        Tmp = None  
    finally:
        if Tmp is not None and os.path.exists(Tmp):
            os.unlink(Tmp)

#原子写入

LevelDic : dict = {0 : "OFF", 1 : "FATAL", 2 : "WARN", 3 : "IMPT", 4 : "INFO", 5 : "DEBUG", 6 : "TRACE", 7 : "ALL"}

def LogWriting(Level : int,  Partner : str, Opration : str) -> None:
    Now  = datetime.now()
    LogDate : str = Now.strftime("%Y%m%d")
    os.makedirs(os.path.join(root, "Logs", LogDate), exist_ok=True)
    Time : str = Now.isoformat(timespec="seconds")
    Level_ : str = LevelDic.get(Level, "木昆木")
    with open(os.path.join(root, "Logs", LogDate, "Core.log"), "a", encoding="utf-8") as log:
        log.write(f"[{Time}][{Level_}][CORE - {Partner}] : {Opration}\n")

#定义日志写入

LogWriting(4, "", "----- Program Begining! -----")
LogWriting(4, "", "Program Started Successfully!")
LogWriting(4, "", "")

#写入头日志

def CreateBasicGlobalConfig() -> None:
    ConfigPath : str = os.path.join(root, "GlobalConfig.json")
    if not os.path.exists(ConfigPath):
        config_data = {
            "Version": "b202611XX",
            "WorldSelected": "Default",
            "Settings": {
                "IsAlwaysOnTop": True,
                "IsAllowTranslucent": False,
                "IsAllowSmooth": False,
                "IsAllowAnimation": True,
                "IsAllowParticles": True,
                "ParticleQuality": 2,
                "IsAllowTint": True,
                "TintMode": "Biome",
                "TintGradientStartColor": "#7FB238",
                "TintGradientEndColor": "#315C29",
                "TintGradientStartAlpha": 255,
                "TintGradientEndAlpha": 255,
                "IsXRayMode": False
            },
            "IsEditing": False,
            "SmoothSettings": {
                "ShadowWidth": 1.0 / 3.0,
                "Softness": 1.5,
                "CornerWeight": 0.5,
                "Opacity": 1.0,
                "ShadowPreset": "mc",
                "CustomAlphas": [10, 18, 25, 30],
            },
        }
        with open(ConfigPath, "w", encoding="utf-8") as f:
            json.dump(config_data, f, ensure_ascii=False, indent=4)
        LogWriting(3, "GlobalConfigCreator", "Basic Global Config Created Successfully!")

#创建基本全局配置json

def IsHexColor(Value) -> bool:
    if not isinstance(Value, str):
        return False
    Text = Value.strip()
    if Text.startswith("#"):
        Text = Text[1:]
    if len(Text) != 6:
        return False
    try:
        int(Text, 16)
    except ValueError:
        return False
    return True

def NormalizeHexColor(Value) -> str:
    if not IsHexColor(Value):
        raise ValueError("Tint color must be a #RRGGBB string.")
    return "#" + Value.strip().lstrip("#").upper()

def NormalizeAlpha(Value) -> int:
    if type(Value) is not int:
        raise ValueError("Tint alpha must be an integer between 0 and 255.")
    return max(0, min(255, Value))

def CreateWorldConfig(WorldName : str, WorldSizeX : int = 16, WorldSizeY : int = 16, Layers : int = 3, WorldType : str = "Default") -> bool:
    WorldPath : str = os.path.join(root, "WorldData", WorldName)
    ConfigPath : str = os.path.join(WorldPath, "Config.json")

    #if not os.path.exists(WorldPath):
    os.makedirs(WorldPath, exist_ok=True)

    config_data = {
    "Version": 0,
    "WorldName": WorldName,
    "WorldSize": {"X": WorldSizeX, "Y": WorldSizeY},
    "WorldOrigin": [0, 0],
    "WorldOriginModeX": 2,  #水平：0 -> 左 1 -> 中 2 -> 右
    "WorldOriginModeY": 2,  #垂直：0 -> 上 1 -> 中 2 -> 下
    "WorldZoom": 1.0,
    "WorldLayers": Layers,
    "WorldType": WorldType
    }

    with open(ConfigPath, "w", encoding="utf-8") as f:
        json.dump(config_data, f, ensure_ascii=False, indent=4)
    LogWriting(4, "WorldCreator", "Basic World Config Created Successfully!")
    return True

def CreateWorldLayer(WorldName : str, LayerName : str, LayerSize : dict | None = None, Blocks : list | None = None) -> bool:
    
    if LayerSize is None:
        LayerSize = {"X" : 16, "Y" : 16}
    if Blocks is None:
        Row : list = ["minecraft:grass_block"] + ["EMPTY"] * (LayerSize["Y"]-1)
        Blocks =  [Row.copy() for _ in range(LayerSize["X"])]
    
    WorldPath : str = os.path.join(root, "WorldData", WorldName)
    LayerPath : str = os.path.join(WorldPath, f"{LayerName}.json")

    #if not os.path.exists(WorldPath):
    os.makedirs(WorldPath, exist_ok=True)

    LayerData = {
    "Version": 0,
    "LayerName": LayerName,
    "LayerSize": LayerSize,
    "Blocks": Blocks,
    }

    with open(LayerPath, "w", encoding="utf-8") as f:
        json.dump(LayerData, f, ensure_ascii=False, indent=4)
    LogWriting(4, "WorldCreator", f"Basic World Layer('{LayerName}') Created Successfully!")
    return True

#定义世界生成(基本)

HOTBAR_SLOT_COUNT : int = 9
HOTBAR_DEFAULT_SLOT : int = 1   # 默认选中第二栏

def CreateDefaultHotbarData() -> dict:
    Slots : list = [
        {"Type": "Tool", "Id": "minecraft:iron_shovel"},
        {"Type": "Block", "Id": "minecraft:stone"},
    ]
    while len(Slots) < HOTBAR_SLOT_COUNT:
        Slots.append({"Type": "Empty", "Id": ""})
    return {"SelectedSlot": HOTBAR_DEFAULT_SLOT, "Slots": Slots}

def GetHotbarPath(WorldName : str) -> str:
    return os.path.join(root, "WorldData", WorldName, "Hotbar.json")

def EnsureHotbarConfig(WorldName : str) -> None:
    """确保世界目录下存在可用的 Hotbar.json；损坏时备份后重建默认文件。"""
    HotbarPath : str = GetHotbarPath(WorldName)

    if not os.path.exists(HotbarPath):
        AtomicWriteJson(HotbarPath, CreateDefaultHotbarData())
        LogWriting(4, "Hotbar", f"Default Hotbar Created For World '{WorldName}'.")
        return

    try:
        with open(HotbarPath, "r", encoding="utf-8") as f:
            json.load(f)
        return
    except json.JSONDecodeError:
        pass
    except OSError as e:
        LogWriting(2, "Hotbar", f"Failed To Read Hotbar Of World '{WorldName}': {e}")
        return

    BasePath : str = os.path.join(root, "WorldData", WorldName, "Hotbar(Damaged)")
    DamagedPath : str = BasePath + ".json"
    Suffix : int = 1
    while os.path.exists(DamagedPath):
        DamagedPath = f"{BasePath}_{Suffix}.json"
        Suffix += 1

    try:
        os.replace(HotbarPath, DamagedPath)
    except OSError as e:
        LogWriting(2, "Hotbar",
                   f"Hotbar Of World '{WorldName}' Is Damaged But Backup Failed: {e}")
        return

    LogWriting(2, "Hotbar",
               f"Hotbar Of World '{WorldName}' Was Damaged, Backed Up To "
               f"'{os.path.basename(DamagedPath)}'.")
    AtomicWriteJson(HotbarPath, CreateDefaultHotbarData())

#快捷栏初始化

try:
    with open(os.path.join(root, "GlobalConfig.json"), "r", encoding="utf-8") as f:
        GlobalConfig : dict = json.load(f)

except FileNotFoundError:
    LogWriting(2, "Global", "GlobalConfig.json Not Found , Create A New One.")
    CreateBasicGlobalConfig()
    with open(os.path.join(root, "GlobalConfig.json"), "r", encoding="utf-8") as f:
        GlobalConfig : dict = json.load(f)
        
except json.JSONDecodeError:
    LogWriting(2, "THESEUS", "全局JSON爆掉辣,你看看你都干了什么!!!")
    LogWriting(3, "Global", "Recreating GlobalConfig.json!")
    os.replace(os.path.join(root, "GlobalConfig.json"), os.path.join(root, "GlobalConfig.bak"))
    CreateBasicGlobalConfig()
    with open(os.path.join(root, "GlobalConfig.json"), "r", encoding="utf-8") as f:
        GlobalConfig : dict = json.load(f)

config_migrated = False
if isinstance(GlobalConfig, dict) and "PackageSelected" in GlobalConfig:
    GlobalConfig.pop("PackageSelected")
    config_migrated = True

settings = GlobalConfig.get("Settings")
if isinstance(settings, dict) and "IsAllowSmooth" not in settings and "IsAllowSmmoth" in settings:
    settings["IsAllowSmooth"] = bool(settings.pop("IsAllowSmmoth"))
    config_migrated = True
if isinstance(settings, dict):
    for ColorKey, ColorDefault in (
        ("TintGradientStartColor", "#7FB238"),
        ("TintGradientEndColor", "#315C29"),
    ):
        if not IsHexColor(settings.get(ColorKey)):
            settings[ColorKey] = ColorDefault
            config_migrated = True
    for AlphaKey in ("TintGradientStartAlpha", "TintGradientEndAlpha"):
        if type(settings.get(AlphaKey)) is not int or not 0 <= settings[AlphaKey] <= 255:
            settings[AlphaKey] = 255
            config_migrated = True
    if type(settings.get("IsXRayMode")) is not bool:
        settings["IsXRayMode"] = False
        config_migrated = True
if config_migrated:
    AtomicWriteJson(os.path.join(root, "GlobalConfig.json"), GlobalConfig)

LogWriting(3, "Global", "Global Config Loaded Successfully!")

#读取全局配置文件

def WorldLoader(World : str | None = None) -> None | dict:
    
    RetRes : dict = {}

    if World is None:
        World = GlobalConfig.get("WorldSelected", "Default")

    ConfigPath : str = os.path.join(root, "WorldData", World, "Config.json")
    try:
        with open(ConfigPath, "r", encoding="utf-8") as f:
            WorldConfig_Temp = json.load(f)
            RetRes["WorldConfig"] = WorldConfig_Temp
            LogWriting(4, "WorldLoader", f"World '{World}' Config Loaded Successfully!")

    except FileNotFoundError:
        LogWriting(2, "WorldLoader", f"This World '{World}' Is Not Found!")
        return None

    except json.JSONDecodeError:
        LogWriting(1, "THESEUS", "这个JSON爆掉辣,你看看你都干了什么!")
        return None

    #读取世界配置
    for i in range(WorldConfig_Temp["WorldLayers"]):
        try:
            with open(os.path.join(root, "WorldData", World, f"Layer_{i}.json"), "r", encoding="utf-8") as f:
                
                RetRes["Layer_"+str(i)] = json.load(f)
                
                LogWriting(4, "WorldLoader", f"World '{World}' Layer_{i} Loaded Successfully!")

        except FileNotFoundError:
            LogWriting(2, "WorldLoader", f"This World '{World}' Has No Layer_{i}!")
            return None

        except json.JSONDecodeError:
            LogWriting(1, "THESEUS", "这个JSON爆掉辣,你看看你都干了什么!")
            return None
        
    #读取世界图层

    EnsureHotbarConfig(World)

    return RetRes

#定义世界加载

def CreateNewWorld(WorldName : str, WorldSize : dict | None = None, Layers : int = 5, WorldType : str = "Default") -> bool:

    if WorldSize is None:
        WorldSize = {"X" : 16, "Y" : 16}
    
    if os.path.exists(os.path.join(root, "WorldData", WorldName)):
        LogWriting(4, "WorldCreator", f"This World '{WorldName}' Is Already Existed, Create A New World.")
        while os.path.exists(os.path.join(root, "WorldData", WorldName)): WorldName += "-"
        CreateWorldConfig(WorldName=WorldName, WorldSizeX=WorldSize["X"], WorldSizeY=WorldSize["Y"], Layers=Layers, WorldType=WorldType)
        for i in range(Layers):
            CreateWorldLayer(WorldName=WorldName, LayerName="Layer_"+str(i), LayerSize=WorldSize)
    else:
        CreateWorldConfig(WorldName=WorldName, WorldSizeX=WorldSize["X"], WorldSizeY=WorldSize["Y"], Layers=Layers, WorldType=WorldType)
        for i in range(Layers):
            CreateWorldLayer(WorldName=WorldName, LayerName="Layer_"+str(i), LayerSize=WorldSize)
    LogWriting(4, "WorldCreator", f"World '{WorldName}' Created Succesfully!")

    return True

def CreateWorld(WorldName: str, WorldSize: dict, Layers: int = 5, WorldType: str = "Default") -> str | None:
    if not isinstance(WorldName, str) or not WorldName.strip():
        raise ValueError("World name must not be empty.")
    WorldName = WorldName.strip()
    if any(char in WorldName for char in '<>:"/\\|?*') or WorldName in {".", ".."}:
        raise ValueError("World name contains invalid characters.")
    if not isinstance(WorldSize, dict):
        raise ValueError("World size must be an object.")
    size_x = WorldSize.get("X")
    size_y = WorldSize.get("Y")
    if type(size_x) is not int or type(size_y) is not int or size_x < 1 or size_y < 1:
        raise ValueError("World dimensions must be positive integers.")
    if type(Layers) is not int or Layers < 1:
        raise ValueError("World layers must be a positive integer.")

    while os.path.exists(os.path.join(root, "WorldData", WorldName)):
        WorldName += "-"
    if CreateNewWorld(WorldName, {"X": size_x, "Y": size_y}, Layers, WorldType):
        return WorldName
    return None

#世界创建器

class Notifier:
    def __init__(self, host: str = "127.0.0.1", port: int = 45872):
        self._host = host
        self._port = port
        self._server = None
        self._clients: list[socket.socket] = []
        self._lock = threading.Lock()
        self._accept_thread = None
        self._first_connection = threading.Event()   # 首个客户端连上时置位

    def Start(self) -> bool:
        try:
            self._server = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            self._server.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            self._server.bind((self._host, self._port))
            self._server.listen(4)
        except OSError as e:
            LogWriting(1, "Notifier", f"Bind failed: {e}")
            return False

        self._accept_thread = threading.Thread(target=self._AcceptLoop, daemon=True)
        self._accept_thread.start()
        LogWriting(4, "Notifier", f"Listening on {self._host}:{self._port}")
        return True

    def _AcceptLoop(self) -> None:
        while True:
            try:
                conn, addr = self._server.accept()
            except OSError:
                return
            with self._lock:
                self._clients.append(conn)
            self._first_connection.set()
            threading.Thread(target=self._ClientLoop, args=(conn,), daemon=True).start()

    def WaitForConnection(self, timeout: float) -> bool:
        # self 是实例方法自动传入的，调用方不要手动传
        return self._first_connection.wait(timeout)

    def Notify(self, message: dict) -> None:
        line = (json.dumps(message, ensure_ascii=False) + "\n").encode("utf-8")
        with self._lock:
            dead = []
            for c in self._clients:
                try:
                    c.sendall(line)
                except OSError:
                    dead.append(c)
            for c in dead:
                try: c.close()
                except OSError: pass
                self._clients.remove(c)

    def Stop(self) -> None:
        with self._lock:
            for c in self._clients:
                try: c.close()
                except OSError: pass
            self._clients.clear()
        if self._server:
            self._server.close()
            self._server = None

    def _ClientLoop(self, conn: socket.socket) -> None:
        buffer = b""
        try:
            while True:
                data = conn.recv(4096)
                if not data:
                    break
                buffer += data
                while b"\n" in buffer:
                    line, buffer = buffer.split(b"\n", 1)
                    if not line.strip():
                        continue
                    try:
                        msg = json.loads(line.decode("utf-8"))
                    except json.JSONDecodeError:
                        continue
                    self._HandleCommand(conn, msg)
        except OSError:
            pass
        finally:
            with self._lock:
                if conn in self._clients:
                    self._clients.remove(conn)
            try: conn.close()
            except OSError: pass

    def _HandleCommand(self, conn: socket.socket, msg: dict) -> None:
        cmd = msg.get("cmd")
        result = {"ok": False, "error": "unknown command"}
        exit_request = None

        try:
            if cmd == "setEditing":
                result = {"ok": SetEditing(bool(msg.get("value", False)))}
            elif cmd == "setTranslucent":
                result = {"ok": SetTranslucent(bool(msg.get("value", False)))}
            elif cmd == "setSmooth":
                value = msg.get("value", False)
                if type(value) is not bool:
                    raise ValueError("Smooth setting must be a boolean.")
                result = {"ok": SetSmooth(value)}
            elif cmd == "setAnimation":
                value = msg.get("value")
                if type(value) is not bool:
                    raise ValueError("Animation setting must be a boolean.")
                result = {"ok": SetAnimation(value), "value": value}
            elif cmd == "setTintSettings":
                enabled = msg.get("enabled")
                if type(enabled) is not bool:
                    raise ValueError("Tint enabled must be a boolean.")
                mode = msg.get("mode", "Biome")
                start_color = msg.get("startColor")
                end_color = msg.get("endColor")
                start_alpha = msg.get("startAlpha")
                end_alpha = msg.get("endAlpha")
                result = {
                    "ok": SetTintSettings(
                        enabled, mode, start_color, end_color, start_alpha, end_alpha),
                    "enabled": GlobalConfig["Settings"]["IsAllowTint"],
                    "mode": GlobalConfig["Settings"]["TintMode"],
                    "startColor": GlobalConfig["Settings"].get(
                        "TintGradientStartColor", "#7FB238"),
                    "endColor": GlobalConfig["Settings"].get(
                        "TintGradientEndColor", "#315C29"),
                    "startAlpha": GlobalConfig["Settings"].get(
                        "TintGradientStartAlpha", 255),
                    "endAlpha": GlobalConfig["Settings"].get(
                        "TintGradientEndAlpha", 255),
                }
            elif cmd == "setSmoothSettings":
                smooth_settings = msg.get("settings")
                if not isinstance(smooth_settings, dict):
                    raise ValueError("Smooth settings must be an object.")
                result = {
                    "ok": SetSmoothSettings(smooth_settings),
                    "smoothSettings": NormalizeSmoothSettings(GlobalConfig.get("SmoothSettings")),
                }
            elif cmd == "changeWorld":
                result = {"ok": ChangeWorld(msg.get("world", "Default"))}
            elif cmd == "setZoom":
                result = {"ok": SetWorldZoom(msg.get("world", "Default"), float(msg.get("zoom", 1.0)))}
            elif cmd == "setWorldOrigin":
                world = msg.get("world")
                origin = msg.get("origin")
                mode_x = msg.get("modeX")
                mode_y = msg.get("modeY")
                if not isinstance(world, str) or not world:
                    raise ValueError("SetWorldOrigin requires a world name.")
                if (
                    not isinstance(origin, list)
                    or len(origin) != 2
                    or any(type(value) is not int for value in origin)
                ):
                    raise ValueError("Origin must contain two integer offsets.")
                if type(mode_x) is not int or mode_x not in (0, 1, 2):
                    raise ValueError("modeX must be 0, 1, or 2.")
                if type(mode_y) is not int or mode_y not in (0, 1, 2):
                    raise ValueError("modeY must be 0, 1, or 2.")
                result = {
                    "ok": SetWorldOrigin(world, origin, mode_x, mode_y),
                    "world": world,
                    "origin": origin,
                    "modeX": mode_x,
                    "modeY": mode_y,
                }
            elif cmd == "toggleTop":
                result = {"ok": ChangeAlwaysOnTop()}
            elif cmd == "getStatus":
                settings = GlobalConfig.get("Settings", {})
                if not isinstance(settings, dict):
                    settings = {}
                pack_config = LoadNamespacePackConfig("minecraft")
                particle_quality = settings.get("ParticleQuality", 2)
                if type(particle_quality) is not int:
                    particle_quality = 2
                tint_mode = settings.get("TintMode", "Biome")
                if tint_mode not in ("Biome", "SystemTheme", "CustomGradient", "None"):
                    tint_mode = "Biome"
                tint_start = settings.get("TintGradientStartColor", "#7FB238")
                if not IsHexColor(tint_start):
                    tint_start = "#7FB238"
                tint_end = settings.get("TintGradientEndColor", "#315C29")
                if not IsHexColor(tint_end):
                    tint_end = "#315C29"
                tint_start_alpha = settings.get("TintGradientStartAlpha", 255)
                if type(tint_start_alpha) is not int or not 0 <= tint_start_alpha <= 255:
                    tint_start_alpha = 255
                tint_end_alpha = settings.get("TintGradientEndAlpha", 255)
                if type(tint_end_alpha) is not int or not 0 <= tint_end_alpha <= 255:
                    tint_end_alpha = 255
                result = {"ok": True, "editing": GlobalConfig.get("IsEditing", False),
                        "world": GlobalConfig.get("WorldSelected", "Default"),
                        "translucent": bool(settings.get("IsAllowTranslucent", False)),
                        "smooth": bool(settings.get("IsAllowSmooth", False)),
                        "animationsEnabled": bool(settings.get("IsAllowAnimation", True)),
                        "alwaysOnTop": bool(settings.get("IsAlwaysOnTop", True)),
                        "packName": "minecraft",
                        "textureSelected": pack_config["TextureSelected"],
                        "fallbackTexture": pack_config["FallbackTexture"],
                        "particlesEnabled": bool(settings.get("IsAllowParticles", True)),
                        "particleQuality": max(1, min(3, particle_quality)),
                        "tintEnabled": bool(settings.get("IsAllowTint", True)),
                        "tintMode": tint_mode,
                        "tintStartColor": NormalizeHexColor(tint_start),
                        "tintEndColor": NormalizeHexColor(tint_end),
                        "tintStartAlpha": tint_start_alpha,
                        "tintEndAlpha": tint_end_alpha,
                        "smoothSettings": NormalizeSmoothSettings(GlobalConfig.get("SmoothSettings"))}
            elif cmd == "createWorld":
                world = CreateWorld(
                    msg.get("world"),
                    {"X": msg.get("sizeX"), "Y": msg.get("sizeY")},
                    msg.get("layers", 5),
                )
                result = {"ok": world is not None, "world": world}
            elif cmd == "setBlock":
                world = msg.get("world")
                block_id = msg.get("block")
                x, y, z = msg.get("x"), msg.get("y"), msg.get("z")
                state = msg.get("state")
                is_forced = msg.get("isForced", msg.get("force", False))
                if not isinstance(world, str) or type(x) is not int or type(y) is not int or type(z) is not int:
                    raise ValueError("SetBlock requires a world name and integer coordinates.")
                if not isinstance(block_id, str) or not block_id:
                    raise ValueError("Block ID must not be empty.")
                if state is not None and not isinstance(state, dict):
                    raise ValueError("State must be an object or null.")
                if type(is_forced) is not bool:
                    raise ValueError("isForced must be a boolean.")
                result = {
                    "ok": SetBlock(
                        world, x, y, z, block_id,
                        State=state, IsForced=is_forced,
                    )
                }
            elif cmd == "placeBlock":
                world = msg.get("world")
                x, y = msg.get("x"), msg.get("y")
                block_id = msg.get("block")
                state = msg.get("state")
                z = msg.get("z")
                if not isinstance(world, str) or type(x) is not int or type(y) is not int:
                    raise ValueError("PlaceBlock requires a world name and integer coordinates.")
                if not isinstance(block_id, str) or not block_id:
                    raise ValueError("Block ID must not be empty.")
                if state is not None and not isinstance(state, dict):
                    raise ValueError("State must be an object or null.")
                if z is not None and type(z) is not int:
                    raise ValueError("z must be an integer or null.")
                result = {"ok": PlaceBlock(
                    X=x, Y=y, BlockID=block_id, Z=z, WorldName=world, State=state)}
            elif cmd == "breakBlock":
                world = msg.get("world")
                x, y = msg.get("x"), msg.get("y")
                z = msg.get("z")
                if not isinstance(world, str) or type(x) is not int or type(y) is not int:
                    raise ValueError("BreakBlock requires a world name and integer coordinates.")
                if z is not None and type(z) is not int:
                    raise ValueError("z must be an integer or null.")
                result = {"ok": BreakBlock(X=x, Y=y, Z=z, WorldName=world)}
            elif cmd == "fillBlocks":
                world = msg.get("world")
                block_id = msg.get("block")
                scope = msg.get("scope")
                state = msg.get("state")
                if not isinstance(world, str):
                    raise ValueError("FillBlocks requires a world name.")
                if not isinstance(block_id, str) or not block_id:
                    raise ValueError("Block ID must not be empty.")
                if state is not None and not isinstance(state, dict):
                    raise ValueError("State must be an object or null.")
                if (
                    not isinstance(scope, list)
                    or len(scope) != 6
                    or any(type(value) is not int for value in scope)
                ):
                    raise ValueError("Scope must contain six integer coordinates.")
                result = {"ok": FillBlocks(block_id, scope, world, State=state)}
            elif cmd == "copyLayer":
                world = msg.get("world")
                chosen, target = msg.get("chosen"), msg.get("target")
                if not isinstance(world, str) or type(chosen) is not int or type(target) is not int:
                    raise ValueError("CopyLayer requires a world name and integer layer indexes.")
                result = {"ok": CopyLayerTo(world, chosen, target)}
            elif cmd == "addLayer":
                world = msg.get("world")
                if not isinstance(world, str):
                    raise ValueError("AddLayers requires a world name.")
                result = {"ok": AddLayers(world)}
            elif cmd == "renameWorld":
                old_name, new_name = msg.get("world"), msg.get("newName")
                if not isinstance(old_name, str) or not old_name:
                    raise ValueError("A source world name is required.")
                if not isinstance(new_name, str) or not new_name.strip():
                    raise ValueError("A new world name is required.")
                new_name = new_name.strip()
                if any(char in new_name for char in '<>:"/\\|?*') or new_name in {".", ".."}:
                    raise ValueError("World name contains invalid characters.")
                result = {"ok": ChangeWorldName(old_name, new_name), "world": new_name}
            elif cmd == "changePackage":
                LogWriting(2, "TexturePack", "Ignoring obsolete changePackage command.")
                result = {"ok": False, "error": "Use changeTexturePack instead."}
            elif cmd == "changeTexturePack":
                texture_selected = msg.get("textureSelected")
                namespace = msg.get("namespace", "minecraft")
                if not isinstance(texture_selected, str) or not texture_selected:
                    raise ValueError("A texture pack name is required.")
                if not isinstance(namespace, str) or not namespace:
                    raise ValueError("A namespace is required.")
                result = {
                    "ok": ChangeTexturePack(namespace, texture_selected),
                    "namespace": namespace,
                    "textureSelected": texture_selected,
                    "fallbackTexture": LoadNamespacePackConfig(namespace)["FallbackTexture"],
                }
            elif cmd == "setParticles":
                enabled = msg.get("enabled")
                quality = msg.get("quality")
                if type(enabled) is not bool or type(quality) is not int:
                    raise ValueError("setParticles requires a boolean 'enabled' and an integer 'quality'.")
                result = {"ok": SetParticles(enabled, quality)}
            elif cmd == "exit":
                exit_code = msg.get("code", 0)
                reason = msg.get("reason", "CORE stopped from UI.")
                if type(exit_code) is not int or not isinstance(reason, str):
                    raise ValueError("Exit requires an integer code and a reason string.")
                result = {"ok": True}
                exit_request = (exit_code, reason)
            # 按需继续添加
        except Exception as e:
            result = {"ok": False, "error": str(e)}

        try:
            conn.sendall((json.dumps(result, ensure_ascii=False) + "\n").encode("utf-8"))
        except OSError:
            pass
        if exit_request is not None:
            Exit(*exit_request)

NotifierInstance = Notifier("127.0.0.1", 45872)
if not NotifierInstance.Start():
    LogWriting(1, "Notifier", "Notifier start failed, renderer 将无法收到刷新通知")
    sys.exit(-1)
#启动通信

#跨进程通信类

    #GlobalConfig.json

def ChangeAlwaysOnTop() -> bool:
    global GlobalConfig
    GlobalConfig["Settings"]["IsAlwaysOnTop"] = not GlobalConfig["Settings"]["IsAlwaysOnTop"]
    AtomicWriteJson(os.path.join(root, "GlobalConfig.json"), GlobalConfig)
    NotifierInstance.Notify({
    "type": "configChanged",
    "key": "IsAlwaysOnTop",
    "value": GlobalConfig["Settings"]["IsAlwaysOnTop"]})
    LogWriting(4, "Global", f"GlobalConfig.json IsAlwaysOnTop Statue Changed To {GlobalConfig["Settings"]["IsAlwaysOnTop"]}")
    return True

def ChangeWorld(TargetWorld : str) -> bool:
    global GlobalConfig
    if WorldLoader(TargetWorld):
        LogWriting(4, "WorldLoader", f"World '{TargetWorld}' Is Available , Write To GlobalConfig.json.")
        GlobalConfig["WorldSelected"] = TargetWorld
        AtomicWriteJson(os.path.join(root, "GlobalConfig.json"), GlobalConfig)
        NotifierInstance.Notify({
        "type": "worldChanged",
        "key": "WorldSelected",
        "value": GlobalConfig["WorldSelected"]})
        LogWriting(4, "Global", f"GlobalConfig.json WorldSelected Statue Changed To '{GlobalConfig["WorldSelected"]}'")
        return True
    else:
        LogWriting(2, "WorldLoader", f"World '{TargetWorld}' Is Unavailable , Choose An Other World Or Creat It!")
        return False

def LoadNamespacePackConfig(namespace: str) -> dict:
    if (
        not isinstance(namespace, str)
        or not namespace
        or any(char in namespace for char in '<>:"/\\|?*')
        or namespace in {".", ".."}
    ):
        raise ValueError("Invalid resource namespace.")

    config_root = os.path.join(root, "Package", "ConfigPack")
    global_path = os.path.join(config_root, "PackConfig.json")
    local_path = os.path.join(config_root, namespace, "PackConfig.json")

    def ReadConfig(path):
        if not os.path.isfile(path):
            return {}
        with open(path, "r", encoding="utf-8") as file:
            config = json.load(file)
        if not isinstance(config, dict):
            raise ValueError(f"{path} must contain a JSON object.")
        return config

    global_config = ReadConfig(global_path)
    local_config = ReadConfig(local_path)
    values = {
        "TextureSelected": local_config.get(
            "TextureSelected", global_config.get("TextureSelected", "Default")
        ),
        "FallbackTexture": local_config.get(
            "FallbackTexture", global_config.get("FallbackTexture", "Default")
        ),
    }
    for key, value in values.items():
        if (
            not isinstance(value, str)
            or not value
            or any(char in value for char in '<>:"/\\|?*')
            or value in {".", ".."}
        ):
            raise ValueError(f"{key} in PackConfig.json is invalid.")
    return values


def ChangeTexturePack(Namespace: str, TextureSelected: str) -> bool:
    settings = LoadNamespacePackConfig(Namespace)
    if (
        not isinstance(TextureSelected, str)
        or not TextureSelected
        or any(char in TextureSelected for char in '<>:"/\\|?*')
        or TextureSelected in {".", ".."}
    ):
        raise ValueError("Invalid texture pack name.")

    package_dir = os.path.join(root, "Package", "TexturePack", TextureSelected)
    if not os.path.isdir(package_dir):
        LogWriting(2, "TexturePack", f"Texture pack '{TextureSelected}' not found.")
        return False

    config_path = os.path.join(root, "Package", "ConfigPack", Namespace, "PackConfig.json")
    os.makedirs(os.path.dirname(config_path), exist_ok=True)
    local_config = {
        "TextureSelected": TextureSelected,
        "FallbackTexture": settings["FallbackTexture"],
    }
    AtomicWriteJson(config_path, local_config)
    NotifierInstance.Notify({
        "type": "texturePackChanged",
        "namespace": Namespace,
        "textureSelected": TextureSelected,
        "fallbackTexture": settings["FallbackTexture"],
    })
    LogWriting(4, "TexturePack", f"Namespace '{Namespace}' now uses '{TextureSelected}'.")
    return True

def SetParticles(Enabled: bool, Quality: int) -> bool:
    Settings = GlobalConfig.setdefault("Settings", {})
    Settings["IsAllowParticles"] = bool(Enabled)
    Settings["ParticleQuality"] = max(1, min(3, int(Quality))) # 限制在 1~3 档
    
    AtomicWriteJson(os.path.join(root, "GlobalConfig.json"), GlobalConfig)
    NotifierInstance.Notify({
        "type": "particlesChanged",
        "enabled": Settings["IsAllowParticles"],
        "quality": Settings["ParticleQuality"]
    })
    LogWriting(4, "Global", f"Particles updated: Enabled={Enabled}, Quality={Quality}")
    return True

def SetTintSettings(
    Enabled: bool,
    Mode: str,
    StartColor: str | None = None,
    EndColor: str | None = None,
    StartAlpha: int | None = None,
    EndAlpha: int | None = None,
) -> bool:
    if type(Enabled) is not bool:
        raise ValueError("Tint enabled must be a boolean.")
    if not isinstance(Mode, str) or Mode not in (
        "Biome", "SystemTheme", "CustomGradient", "None"
    ):
        Mode = "Biome"

    Settings = GlobalConfig.setdefault("Settings", {})
    if not isinstance(Settings, dict):
        raise ValueError("GlobalConfig.Settings must be an object.")
    Settings["IsAllowTint"] = Enabled
    Settings["TintMode"] = Mode
    if StartColor is not None:
        Settings["TintGradientStartColor"] = NormalizeHexColor(StartColor)
    if EndColor is not None:
        Settings["TintGradientEndColor"] = NormalizeHexColor(EndColor)
    if StartAlpha is not None:
        Settings["TintGradientStartAlpha"] = NormalizeAlpha(StartAlpha)
    if EndAlpha is not None:
        Settings["TintGradientEndAlpha"] = NormalizeAlpha(EndAlpha)

    AtomicWriteJson(os.path.join(root, "GlobalConfig.json"), GlobalConfig)
    NotifierInstance.Notify({
        "type": "tintChanged",
        "enabled": Enabled,
        "mode": Mode,
        "startColor": Settings.get("TintGradientStartColor", "#7FB238"),
        "endColor": Settings.get("TintGradientEndColor", "#315C29"),
        "startAlpha": Settings.get("TintGradientStartAlpha", 255),
        "endAlpha": Settings.get("TintGradientEndAlpha", 255),
    })
    LogWriting(4, "Global", f"Tint updated: Enabled={Enabled}, Mode={Mode}, "
                            f"Gradient={Settings.get('TintGradientStartColor')}"
                            f"->{Settings.get('TintGradientEndColor')}, "
                            f"Alpha={Settings.get('TintGradientStartAlpha')}"
                            f"->{Settings.get('TintGradientEndAlpha')}")
    return True

def SetEditing(State: bool) -> bool:
    GlobalConfig["IsEditing"] = bool(State)
    AtomicWriteJson(os.path.join(root, "GlobalConfig.json"), GlobalConfig)
    NotifierInstance.Notify({"type": "editingChanged", "value": bool(State)})
    LogWriting(4, "Global", f"GlobalConfig.json IsEditing Changed To {bool(State)}")
    return True


def SetTranslucent(State: bool) -> bool:
    Settings = GlobalConfig.setdefault("Settings", {})
    Settings["IsAllowTranslucent"] = bool(State)
    AtomicWriteJson(os.path.join(root, "GlobalConfig.json"), GlobalConfig)
    NotifierInstance.Notify({"type": "translucentChanged", "value": bool(State)})
    LogWriting(4, "Global", f"GlobalConfig.json IsAllowTranslucent Changed To {bool(State)}")
    return True


def SetSmooth(State: bool) -> bool:
    Settings = GlobalConfig.setdefault("Settings", {})
    Settings["IsAllowSmooth"] = bool(State)
    AtomicWriteJson(os.path.join(root, "GlobalConfig.json"), GlobalConfig)
    NotifierInstance.Notify({"type": "smoothChanged", "value": bool(State)})
    LogWriting(4, "Global", f"GlobalConfig.json IsAllowSmooth Changed To {bool(State)}")
    return True


def SetAnimation(State: bool) -> bool:
    Settings = GlobalConfig.setdefault("Settings", {})
    if not isinstance(Settings, dict):
        raise ValueError("GlobalConfig.Settings must be an object.")
    Settings["IsAllowAnimation"] = State
    AtomicWriteJson(os.path.join(root, "GlobalConfig.json"), GlobalConfig)
    NotifierInstance.Notify({"type": "animationChanged", "value": State})
    LogWriting(4, "Global", f"GlobalConfig.json IsAllowAnimation Changed To {State}")
    return True


def SetSmoothSettings(Settings: dict) -> bool:
    global GlobalConfig
    if not isinstance(Settings, dict):
        raise ValueError("SmoothSettings must be an object.")
    current = NormalizeSmoothSettings(GlobalConfig.get("SmoothSettings"))
    current.update(Settings)
    normalized = NormalizeSmoothSettings(current, strict=True)
    GlobalConfig["SmoothSettings"] = normalized
    AtomicWriteJson(os.path.join(root, "GlobalConfig.json"), GlobalConfig)
    NotifierInstance.Notify({
        "type": "smoothSettingsChanged",
        "value": normalized,
    })
    LogWriting(4, "Global", f"SmoothSettings updated: {normalized}")
    return True
   
    #WorldConfig.json & Layers
   
        #Config.json

def ChangeWorldName(OldName: str, NewName: str) -> bool:
    if not NewName or NewName == OldName:
        return False

    OldPath : str = os.path.join(root, "WorldData", OldName)
    NewPath : str = os.path.join(root, "WorldData", NewName)

    if os.path.exists(NewPath):
        LogWriting(2, "WorldEditor", f"Target '{NewName}' Already Exists.")
        return False

    Loaded : dict | None = WorldLoader(OldName)

    if Loaded is None:
        LogWriting(2, "WorldEditor", f"World '{OldName}' Unavailable.")
        return False

    WorldConfig_Temp : dict = Loaded["WorldConfig"]

    # 1. 先改 Config.json 里的 WorldName 字段
    WorldConfig_Temp["WorldName"] = NewName
    AtomicWriteJson(os.path.join(OldPath, "Config.json"), WorldConfig_Temp)

    # 2. 目录改名
    try:
        os.replace(OldPath, NewPath)
    except OSError as e:
        LogWriting(1, "WorldEditor", f"Rename Failed: {e}")
        return False

    # 3. 如果改的是当前选中的世界，更新 GlobalConfig 并通知
    if GlobalConfig.get("WorldSelected") == OldName:
        GlobalConfig["WorldSelected"] = NewName
        AtomicWriteJson(os.path.join(root, "GlobalConfig.json"), GlobalConfig)
        NotifierInstance.Notify({"type": "worldRenamed", "oldName": OldName, "newName": NewName})

    LogWriting(4, "WorldEditor", f"World '{OldName}' Renamed To '{NewName}'.")
    return True

def SetWorldOrigin(WorldName: str, NewOrigin: list[int], ModeX: int, ModeY: int) -> bool:
    if not (isinstance(NewOrigin, list) and len(NewOrigin) == 2 and all(isinstance(n, int) for n in NewOrigin)):
        LogWriting(2, "WorldEditor", f"Invalid NewOrigin: {NewOrigin}")
        return False
    if not (ModeX in (0, 1, 2) and ModeY in (0, 1, 2)):
        LogWriting(2, "WorldEditor", f"Invalid ModeX or ModeY: {ModeX}, {ModeY}")
        return False

    Loaded : dict | None = WorldLoader(WorldName)
    if Loaded is None:
        LogWriting(2, "WorldEditor", f"World '{WorldName}' Origin Changed Fail , World Unavailable!")
        return False

    WorldConfig_Temp : dict = Loaded["WorldConfig"]
    WorldConfig_Temp["WorldOrigin"] = NewOrigin
    WorldConfig_Temp["WorldOriginModeX"] = ModeX
    WorldConfig_Temp["WorldOriginModeY"] = ModeY
    AtomicWriteJson(os.path.join(root, "WorldData", WorldName, "Config.json"), WorldConfig_Temp)

    if GlobalConfig.get("WorldSelected") == WorldName:
        NotifierInstance.Notify({
            "type": "worldOriginChanged",
            "world": WorldName,
            "origin": NewOrigin,
            "modeX": ModeX,
            "modeY": ModeY
        })

    LogWriting(4, "WorldEditor", f"World '{WorldName}' Origin Changed To '{NewOrigin}' with Modes ({ModeX}, {ModeY}).")
    return True

def SetWorldZoom(WorldName : str, NewZoom : float) -> bool:
    if not (0.25 <= NewZoom <= 8.0):
        LogWriting(2, "WorldEditor", f"Zoom {NewZoom} Out Of Range [0.25, 8.0]")
        return False

    Loaded : dict | None = WorldLoader(WorldName)
    if Loaded is None:
        LogWriting(2, "WorldEditor", f"World '{WorldName}' Zoom Changed Fail , World Unavailable!")
        return False

    WorldConfig_Temp : dict = Loaded["WorldConfig"]
    WorldConfig_Temp["WorldZoom"] = NewZoom
    AtomicWriteJson(os.path.join(root, "WorldData", WorldName, "Config.json"), WorldConfig_Temp)

    if GlobalConfig.get("WorldSelected") == WorldName:
        NotifierInstance.Notify({"type": "worldZoomChanged", "world": WorldName, "zoom": NewZoom})

    LogWriting(4, "WorldEditor", f"World '{WorldName}' Zoom Changed To '{NewZoom}'.")
    return True

def ZoomAdd(WorldName : str, ZoomStep : float) -> bool:
    Loaded : dict | None = WorldLoader(WorldName)
    if Loaded is None:
        LogWriting(2, "WorldEditor", f"World '{WorldName}' Zoom Changed Fail , World Unavailable!")
        return False

    WorldConfig_Temp : dict = Loaded["WorldConfig"]
    NewZoom : float = round(WorldConfig_Temp["WorldZoom"] + ZoomStep, 3)

    if NewZoom > 8.0:
        return SetWorldZoom(WorldName=WorldName, NewZoom=8.0)
    if NewZoom < 0.25:
        return SetWorldZoom(WorldName=WorldName, NewZoom=0.25)

    WorldConfig_Temp["WorldZoom"] = NewZoom
    AtomicWriteJson(os.path.join(root, "WorldData", WorldName, "Config.json"), WorldConfig_Temp)

    if GlobalConfig.get("WorldSelected") == WorldName:
        NotifierInstance.Notify({"type": "worldZoomChanged", "world": WorldName, "zoom": NewZoom})

    LogWriting(4, "WorldEditor", f"World '{WorldName}' Zoom Added To '{NewZoom}'.")
    return True

def _BlockID(Block):
    return Block.get("id", "") if isinstance(Block, dict) else Block


def _IsBedBlockID(BlockID):
    if not isinstance(BlockID, str):
        return False
    BareID = BlockID.split(":", 1)[-1]
    return BareID == "bed" or BareID.endswith("_bed")


def _BedOtherCellX(X, State):
    State = State if isinstance(State, dict) else {}
    Facing = str(State.get("facing", "north")).lower()
    Part = str(State.get("part", "foot")).lower()
    if Part not in ("head", "foot"):
        return None
    if Facing == "east":
        Offset = 1 if Part == "head" else -1
    elif Facing == "west":
        Offset = -1 if Part == "head" else 1
    else:
        return None
    return X + Offset


def _BedBaseForPlaceholder(Layer, X, Y):
    Blocks = Layer.get("Blocks") if isinstance(Layer, dict) else None
    if not isinstance(Blocks, list):
        return None
    for CandidateX in (X - 1, X + 1):
        if not (0 <= CandidateX < len(Blocks)):
            continue
        Column = Blocks[CandidateX]
        if not isinstance(Column, list) or not (0 <= Y < len(Column)):
            continue
        Candidate = Column[Y]
        if not _IsBedBlockID(_BlockID(Candidate)):
            continue
        State = Candidate.get("state") if isinstance(Candidate, dict) else None
        if _BedOtherCellX(CandidateX, State) == X:
            return CandidateX
    return None


def SetBlock(WorldName : str, X : int, Y : int, Z : int, BlockID : str,
             State : dict | None = None, IsForced : bool | None = None) -> bool:
    if IsForced is None:
        IsForced = False

    Loaded : dict | None = WorldLoader(WorldName)
    if Loaded is None:
        LogWriting(2, "WorldEditor", f"World '{WorldName}' Unavailable For Place.")
        return False

    WorldConfig_Temp : dict = Loaded["WorldConfig"]
    SizeX : int = WorldConfig_Temp["WorldSize"]["X"]
    SizeY : int = WorldConfig_Temp["WorldSize"]["Y"]
    Layers : int = WorldConfig_Temp["WorldLayers"]

    if not (0 <= X < SizeX and 0 <= Y < SizeY and 0 <= Z < Layers):
        LogWriting(2, "WorldEditor", f"Place Out Of Range: ({X},{Y},{Z}) In World:'{WorldName}'")
        return False

    LayerKey : str = f"Layer_{Z}"
    Layer_Temp : dict = Loaded[LayerKey]
    Current = Layer_Temp["Blocks"][X][Y]

    # 兼容字符串与对象两种存储形态
    if isinstance(Current, dict):
        CurrentID = Current.get("id", "")
    else:
        CurrentID = Current

    BareBlockID = BlockID.split(":", 1)[1] if ":" in BlockID else BlockID
    IsDoor = BareBlockID.endswith("_door")
    if IsDoor:
        if Y <= 0:
            LogWriting(2, "WorldEditor",
                       f"Cannot Place Door At ({X},{Y},{Z}) Without Support Below.")
            return False

        Below = Layer_Temp["Blocks"][X][Y - 1]
        BelowID = Below.get("id", "") if isinstance(Below, dict) else Below
        if BelowID == "EMPTY":
            LogWriting(2, "WorldEditor",
                       f"Cannot Place Door At ({X},{Y},{Z}) Over Empty Area.")
            return False
        if BelowID == "(door)":
            LogWriting(2, "WorldEditor",
                       f"Cannot Place Door Over Door Placeholder.")
            return False

        if not IsForced and CurrentID != "EMPTY":
            LogWriting(2, "WorldEditor",
                       f"Door Cell ({X},{Y},{Z}) Not Air In World:'{WorldName}', Place Rejected.")
            return False
        if Y + 1 >= SizeY:
            LogWriting(2, "WorldEditor",
                       f"Cannot Place Door At ({X},{Y},{Z}): No Space Above For Upper Half.")
            return False

        Above = Layer_Temp["Blocks"][X][Y + 1]
        AboveID = Above.get("id", "") if isinstance(Above, dict) else Above
        ExistingDoorWithPlaceholder = (
            isinstance(CurrentID, str)
            and CurrentID != "EMPTY"
            and (CurrentID.split(":", 1)[1] if ":" in CurrentID else CurrentID).endswith("_door")
            and AboveID == "(door)"
        )
        if AboveID != "EMPTY" and not ExistingDoorWithPlaceholder:
            LogWriting(2, "WorldEditor",
                       f"Cannot Place Door At ({X},{Y},{Z}) With Occupied Upper Cell.")
            return False

        BedChanges = []
        if CurrentID == "(bed)":
            BedBaseX = _BedBaseForPlaceholder(Layer_Temp, X, Y)
            if BedBaseX is not None:
                Layer_Temp["Blocks"][BedBaseX][Y] = "EMPTY"
                BedChanges.append({"x": BedBaseX, "y": Y, "id": "EMPTY"})
        elif _IsBedBlockID(CurrentID):
            BedPartnerX = _BedOtherCellX(
                X, Current.get("state") if isinstance(Current, dict) else None
            )
            if BedPartnerX is not None and 0 <= BedPartnerX < SizeX:
                if _BlockID(Layer_Temp["Blocks"][BedPartnerX][Y]) == "(bed)":
                    Layer_Temp["Blocks"][BedPartnerX][Y] = "EMPTY"
                    BedChanges.append({"x": BedPartnerX, "y": Y, "id": "EMPTY"})

        DoorValue = {"id": BlockID, "state": State} if State else BlockID
        Layer_Temp["Blocks"][X][Y] = DoorValue
        Layer_Temp["Blocks"][X][Y + 1] = "(door)"

        Layer_Temp["Version"] = Layer_Temp.get("Version", 0) + 1
        AtomicWriteJson(os.path.join(root, "WorldData", WorldName, f"{LayerKey}.json"), Layer_Temp)

        if WorldName == GlobalConfig.get("WorldSelected"):
            baseChange = {"x": X, "y": Y, "id": BlockID}
            if State:
                baseChange["state"] = State
            changes = BedChanges + [baseChange]
            changes.append({"x": X, "y": Y + 1, "id": "(door)"})
            NotifierInstance.Notify({
                "type": "layerChanged",
                "layer": Z,
                "changes": changes,
            })

        LogWriting(4, "WorldEditor",
                   f"Door In World:'{WorldName}' ({X},{Y},{Z}) -> '{BlockID}'.")
        return True

    if _IsBedBlockID(BlockID):
        Facing = str((State or {}).get("facing", "north")).lower()
        Part = str((State or {}).get("part", "foot")).lower()
        if Facing not in ("north", "south", "east", "west") or Part not in ("head", "foot"):
            LogWriting(2, "WorldEditor", f"Invalid bed state at ({X},{Y},{Z}): {State}.")
            return False

        PartnerX = _BedOtherCellX(X, {"facing": Facing, "part": Part})
        if PartnerX is not None:
            if not (0 <= PartnerX < SizeX):
                LogWriting(2, "WorldEditor",
                           f"Bed At ({X},{Y},{Z}) Needs An In-Bounds Partner Cell.")
                return False

        if not IsForced and CurrentID != "EMPTY":
            LogWriting(2, "WorldEditor",
                       f"Target Cell ({X},{Y},{Z}) Not Air In World:'{WorldName}', Place Rejected.")
            return False

        OldPlaceholderBaseX = (
            _BedBaseForPlaceholder(Layer_Temp, X, Y)
            if CurrentID == "(bed)"
            else None
        )
        ExistingPartnerID = None
        OldPartnerX = (
            _BedOtherCellX(X, Current.get("state"))
            if isinstance(Current, dict) and _IsBedBlockID(CurrentID)
            else None
        )
        OldPartnerID = None
        if OldPartnerX is not None and 0 <= OldPartnerX < SizeX:
            OldPartnerID = _BlockID(Layer_Temp["Blocks"][OldPartnerX][Y])
        if PartnerX is not None:
            ExistingPartner = Layer_Temp["Blocks"][PartnerX][Y]
            ExistingPartnerID = _BlockID(ExistingPartner)
            ExistingBedPlaceholder = ExistingPartnerID == "(bed)" and OldPartnerX == PartnerX
            ReplacedPlaceholderBase = PartnerX == OldPlaceholderBaseX
            if ExistingPartnerID != "EMPTY" and not ExistingBedPlaceholder and not ReplacedPlaceholderBase:
                LogWriting(2, "WorldEditor",
                           f"Bed Partner Cell ({PartnerX},{Y},{Z}) Is Occupied.")
                return False

        NewValue = {"id": BlockID, "state": State} if State else BlockID
        if Current == NewValue and (
            (PartnerX is None and OldPartnerID != "(bed)") or
            (PartnerX is not None and ExistingPartnerID == "(bed)" and OldPartnerX == PartnerX)
        ):
            return True

        Changes = []
        if OldPlaceholderBaseX is not None:
            Layer_Temp["Blocks"][OldPlaceholderBaseX][Y] = "EMPTY"
            Changes.append({"x": OldPlaceholderBaseX, "y": Y, "id": "EMPTY"})
        if CurrentID == "(door)" and Y > 0:
            Below = Layer_Temp["Blocks"][X][Y - 1]
            BelowID = _BlockID(Below)
            BareBelow = BelowID.split(":", 1)[-1] if isinstance(BelowID, str) else ""
            if BareBelow.endswith("_door"):
                Layer_Temp["Blocks"][X][Y - 1] = "EMPTY"
                Changes.append({"x": X, "y": Y - 1, "id": "EMPTY"})
        elif (
            isinstance(CurrentID, str)
            and CurrentID.split(":", 1)[-1].endswith("_door")
            and Y + 1 < SizeY
        ):
            Above = Layer_Temp["Blocks"][X][Y + 1]
            if _BlockID(Above) == "(door)":
                Layer_Temp["Blocks"][X][Y + 1] = "EMPTY"
                Changes.append({"x": X, "y": Y + 1, "id": "EMPTY"})
        if OldPartnerX is not None and OldPartnerX != PartnerX:
            if OldPartnerID == "(bed)":
                Layer_Temp["Blocks"][OldPartnerX][Y] = "EMPTY"
                Changes.append({"x": OldPartnerX, "y": Y, "id": "EMPTY"})

        Layer_Temp["Blocks"][X][Y] = NewValue
        BaseChange = {"x": X, "y": Y, "id": BlockID}
        if State:
            BaseChange["state"] = State
        Changes.append(BaseChange)
        if PartnerX is not None:
            Layer_Temp["Blocks"][PartnerX][Y] = "(bed)"
            Changes.append({"x": PartnerX, "y": Y, "id": "(bed)"})

        Layer_Temp["Version"] = Layer_Temp.get("Version", 0) + 1
        AtomicWriteJson(os.path.join(root, "WorldData", WorldName, f"{LayerKey}.json"), Layer_Temp)

        if WorldName == GlobalConfig.get("WorldSelected"):
            NotifierInstance.Notify({
                "type": "layerChanged",
                "layer": Z,
                "changes": Changes,
            })

        LogWriting(4, "WorldEditor",
                   f"Bed In World:'{WorldName}' ({X},{Y},{Z}) -> '{BlockID}'.")
        return True

    if not IsForced and CurrentID != "EMPTY":
        LogWriting(2, "WorldEditor",
                   f"Target Cell ({X},{Y},{Z}) Not Air In World:'{WorldName}', Place Rejected.")
        return False

    # 构造新值：有 State 写成对象，无 State 写成纯字符串
    if State:
        NewValue = {"id": BlockID, "state": State}
    else:
        NewValue = BlockID

    # 幂等短路
    if Current == NewValue:
        return True

    Changes = [{"x": X, "y": Y, "id": BlockID}]
    if State:
        Changes[0]["state"] = State

    # 替换门底格或占位格时同步清理另一半。
    if CurrentID == "(door)" and Y > 0:
        Below = Layer_Temp["Blocks"][X][Y - 1]
        BelowID = Below.get("id", "") if isinstance(Below, dict) else Below
        BareBelow = BelowID.split(":", 1)[1] if isinstance(BelowID, str) and ":" in BelowID else BelowID
        if isinstance(BareBelow, str) and BareBelow.endswith("_door"):
            Layer_Temp["Blocks"][X][Y - 1] = "EMPTY"
            Changes.append({"x": X, "y": Y - 1, "id": "EMPTY"})
    elif isinstance(CurrentID, str) and CurrentID.split(":", 1)[-1].endswith("_door") and Y + 1 < SizeY:
        Above = Layer_Temp["Blocks"][X][Y + 1]
        AboveID = Above.get("id", "") if isinstance(Above, dict) else Above
        if AboveID == "(door)":
            Layer_Temp["Blocks"][X][Y + 1] = "EMPTY"
            Changes.append({"x": X, "y": Y + 1, "id": "EMPTY"})
    elif CurrentID == "(bed)":
        BedBaseX = _BedBaseForPlaceholder(Layer_Temp, X, Y)
        if BedBaseX is not None:
            Layer_Temp["Blocks"][BedBaseX][Y] = "EMPTY"
            Changes.append({"x": BedBaseX, "y": Y, "id": "EMPTY"})
    elif _IsBedBlockID(CurrentID):
        OldPartnerX = _BedOtherCellX(
            X, Current.get("state") if isinstance(Current, dict) else None
        )
        if OldPartnerX is not None and 0 <= OldPartnerX < SizeX:
            OldPartnerID = _BlockID(Layer_Temp["Blocks"][OldPartnerX][Y])
            if OldPartnerID == "(bed)":
                Layer_Temp["Blocks"][OldPartnerX][Y] = "EMPTY"
                Changes.append({"x": OldPartnerX, "y": Y, "id": "EMPTY"})

    Layer_Temp["Blocks"][X][Y] = NewValue
    Layer_Temp["Version"] = Layer_Temp.get("Version", 0) + 1
    AtomicWriteJson(os.path.join(root, "WorldData", WorldName, f"{LayerKey}.json"), Layer_Temp)

    if WorldName == GlobalConfig.get("WorldSelected"):
        NotifierInstance.Notify({
            "type": "layerChanged",
            "layer": Z,
            "changes": Changes
        })

    LogWriting(4, "WorldEditor", f"Block In World:'{WorldName}' ({X},{Y},{Z}) -> '{BlockID}'.")
    return True

def PlaceBlock(X : int, Y : int, BlockID : str,
               Z : int | None = None,
               WorldName : str | None = None,
               State : dict | None = None) -> bool:
    if WorldName is None:
        WorldName = GlobalConfig.get("WorldSelected", "Default")

    Loaded : dict | None = WorldLoader(WorldName)
    if Loaded is None:
        LogWriting(2, "WorldEditor", f"World '{WorldName}' Unavailable For Place.")
        return False

    WorldConfig_Temp : dict = Loaded["WorldConfig"]
    SizeX : int = WorldConfig_Temp["WorldSize"]["X"]
    SizeY : int = WorldConfig_Temp["WorldSize"]["Y"]
    Layers : int = WorldConfig_Temp["WorldLayers"]

    if not (0 <= X < SizeX and 0 <= Y < SizeY):
        LogWriting(2, "WorldEditor", f"Place Out Of Range: ({X},{Y}) In World:'{WorldName}'")
        return False

    # 指定图层：只尝试在该层放置
    if Z is not None:
        if type(Z) is not int or not (0 <= Z < Layers):
            LogWriting(2, "WorldEditor",
                       f"Place Layer Out Of Range: ({X},{Y},{Z}) In World:'{WorldName}'")
            return False

        Cell = Loaded[f"Layer_{Z}"]["Blocks"][X][Y]
        CellID = Cell.get("id", "") if isinstance(Cell, dict) else Cell
        if CellID != "EMPTY":
            LogWriting(2, "WorldEditor",
                       f"Target Cell ({X},{Y},{Z}) Not Air In World:'{WorldName}', Place Rejected.")
            return False

        return SetBlock(WorldName=WorldName, X=X, Y=Y, Z=Z,
                        BlockID=BlockID, State=State)

    # 从顶层向下找第一个非空气方块（兼容字符串与对象）
    i : int = Layers - 1
    while i >= 0:
        Cell = Loaded[f"Layer_{i}"]["Blocks"][X][Y]
        CellID = Cell.get("id", "") if isinstance(Cell, dict) else Cell
        if CellID == "EMPTY":
            i -= 1
        else:
            break

    TargetZ : int = i + 1
    if TargetZ >= Layers:
        LogWriting(2, "WorldEditor", f"Cannot Place At ({X},{Y}) In World:'{WorldName}', Column Full.")
        return False

    return SetBlock(WorldName=WorldName, X=X, Y=Y, Z=TargetZ,
                    BlockID=BlockID, State=State)

def BreakBlock(X : int, Y : int, Z : int | None = None,
               WorldName : str | None = None) -> bool:
    if WorldName is None:
        WorldName = GlobalConfig.get("WorldSelected", "Default")

    Loaded : dict | None = WorldLoader(WorldName)
    if Loaded is None:
        LogWriting(2, "WorldEditor", f"World '{WorldName}' Unavailable For Place.")
        return False

    WorldConfig_Temp : dict = Loaded["WorldConfig"]
    SizeX : int = WorldConfig_Temp["WorldSize"]["X"]
    SizeY : int = WorldConfig_Temp["WorldSize"]["Y"]
    Layers : int = WorldConfig_Temp["WorldLayers"]

    if not (0 <= X < SizeX and 0 <= Y < SizeY):
        LogWriting(2, "WorldEditor", f"Break Out Of Range: ({X},{Y}) In World:'{WorldName}'")
        return False

    # 指定图层：只对该层做破坏判定
    if Z is not None:
        if type(Z) is not int or not (0 <= Z < Layers):
            LogWriting(2, "WorldEditor",
                       f"Break Layer Out Of Range: ({X},{Y},{Z}) In World:'{WorldName}'")
            return False

        Cell = Loaded[f"Layer_{Z}"]["Blocks"][X][Y]
        CellID = Cell.get("id", "") if isinstance(Cell, dict) else Cell
        if CellID == "EMPTY":
            LogWriting(2, "WorldEditor",
                       f"No Block To Break At ({X},{Y},{Z}) In World:'{WorldName}'.")
            return False

        return SetBlock(WorldName=WorldName, X=X, Y=Y, Z=Z,
                        BlockID="EMPTY", IsForced=True)

    i : int = Layers - 1
    while i >= 0:
        Cell = Loaded[f"Layer_{i}"]["Blocks"][X][Y]
        CellID = Cell.get("id", "") if isinstance(Cell, dict) else Cell
        if CellID == "EMPTY":
            i -= 1
        else:
            break

    TargetZ : int = i
    if TargetZ < 0:
        LogWriting(2, "WorldEditor", f"No Block To Break At ({X},{Y}) In World:'{WorldName}'.")
        return False
    if TargetZ >= Layers:
        LogWriting(2, "WorldEditor", f"Cannot Break At ({X},{Y}) In World:'{WorldName}', Column Full.")
        return False

    return SetBlock(WorldName=WorldName, X=X, Y=Y, Z=TargetZ,
                    BlockID="EMPTY", IsForced=True)

def FillBlocks(BlockID, Scope : list | None = None, WorldName : str | None = None,
               State : dict | None = None) -> bool:
    #Scope:[beginx, endx, beginy, endy, beginz, endz]
    if WorldName is None:
        WorldName = GlobalConfig.get("WorldSelected", "Default")

    if Scope is None:
        LogWriting(2, "WorldEditor", "Fill Block Error: No Scope")
        return False
    if State is not None and not isinstance(State, dict):
        LogWriting(2, "WorldEditor", "Fill Block Error: State must be an object.")
        return False

    AppliedState = State if State else None
    BlockValue = {"id": BlockID, "state": AppliedState} if AppliedState else BlockID

    Loaded : dict | None = WorldLoader(WorldName)
    if Loaded is None:
        LogWriting(2, "WorldEditor", f"World '{WorldName}' Unavailable For Place.")
        return False

    WorldConfig_Temp : dict = Loaded["WorldConfig"]
    SizeX : int = WorldConfig_Temp["WorldSize"]["X"]
    SizeY : int = WorldConfig_Temp["WorldSize"]["Y"]
    Layers : int = WorldConfig_Temp["WorldLayers"]

    for z in range(Scope[4], Scope[5]+1):
        for x in range(Scope[0], Scope[1]+1):
            for y in range(Scope[2], Scope[3]+1):

                if not (0 <= x < SizeX and 0 <= y < SizeY and 0 <= z < Layers):
                    LogWriting(2, "WorldEditor", f"Place Out Of Range: ({x},{y},{z}) In World:'{WorldName}'")
                    return False

                LayerKey : str = f"Layer_{z}"
                Layer_Temp : dict = Loaded[LayerKey]
                Current = Layer_Temp["Blocks"][x][y]

                # 兼容 dict / 字符串
                CurrentID = Current.get("id", "") if isinstance(Current, dict) else Current
                CurrentState = Current.get("state") if isinstance(Current, dict) else None

                if CurrentID == BlockID and CurrentState == AppliedState:
                    continue

                Layer_Temp["Blocks"][x][y] = BlockValue
                Layer_Temp["Version"] = Layer_Temp.get("Version", 0) + 1
                AtomicWriteJson(os.path.join(root, "WorldData", WorldName, f"{LayerKey}.json"), Layer_Temp)

    if WorldName == GlobalConfig.get("WorldSelected"):
        NotifierInstance.Notify({
            "type": "worldChanged",
            "key": "WorldSelected",
            "value": GlobalConfig["WorldSelected"]})
    return True

def CopyLayerTo(WorldName : str, Chosen : int, Target : int) -> bool:
    if WorldName is None:
        WorldName = GlobalConfig.get("WorldSelected", "Default")

    TargetPath : str = os.path.join(root, "WorldData", WorldName, f"Layer_{Target}.json")

    Loaded : dict | None = WorldLoader(WorldName)
    if Loaded is None:
        LogWriting(2, "WorldEditor", f"World '{WorldName}' Unavailable For Place.")
        return False

    Layers : int = Loaded["WorldConfig"]["WorldLayers"]

    if 0 <= Chosen < Layers and 0 <= Target < Layers:
        ChosenLayer : dict = Loaded[f"Layer_{Chosen}"]
        AtomicWriteJson(TargetPath=TargetPath, Data=ChosenLayer)
        LogWriting(4, "WorldEditor", f"Layer_{Chosen} Copy To Layer_{Target} Successfully!")
        if WorldName == GlobalConfig.get("WorldSelected"):
            NotifierInstance.Notify({
                "type": "worldChanged",
                "key": "WorldSelected",
                "value": GlobalConfig["WorldSelected"]})
        return True
    else:
        LogWriting(4, "WorldEditor", f"Layer_{Chosen} Copy To Layer_{Target} Fail! Invalid index.")
        return False

def AddLayers(WorldName : str | None = None) -> bool:
    if WorldName is None:
        WorldName = GlobalConfig.get("WorldSelected", "Default")

    WorldConfigPath : str = os.path.join(root, "WorldData", WorldName, "Config.json")

    Loaded : dict | None = WorldLoader(WorldName)
    if Loaded is None:
        LogWriting(2, "WorldEditor", f"World '{WorldName}' Unavailable For Place.")
        return False

    WorldConfig_Temp : dict = Loaded["WorldConfig"]
    NewIndex : int = WorldConfig_Temp["WorldLayers"]
    if CreateWorldLayer(WorldName=WorldName, LayerName=f"Layer_{NewIndex}",
                        LayerSize=WorldConfig_Temp["WorldSize"]):
        WorldConfig_Temp["WorldLayers"] = NewIndex + 1
        AtomicWriteJson(WorldConfigPath, WorldConfig_Temp)
        LogWriting(4, "WorldEditor", f"Layer_{NewIndex} Created Successfully!")
        if WorldName == GlobalConfig.get("WorldSelected"):
            NotifierInstance.Notify({
                "type": "worldChanged",
                "key": "WorldSelected",
                "value": GlobalConfig["WorldSelected"]})
        return True
    return False

#状态更新定义

RepullTimes : int = 0
RendererProc : subprocess.Popen | None = None

def LaunchRenderer() -> subprocess.Popen | None:
    RendererPath = os.path.join(
        root, "bin", "Debug", "net10.0-windows", "MCDesktop.exe")

    LogWriting(4, "RendererPuller", "Renderer Pulling.")

    try:
        proc = subprocess.Popen([RendererPath, "--root", root])
    except OSError as e:
        LogWriting(1, "RendererPuller", f"Launch Failed: {e}")
        return None

    # 等待 renderer 连上 Notifier：这是"真正就绪"的信号
    if NotifierInstance.WaitForConnection(timeout=5.0):
        LogWriting(4, "RendererPuller", "Renderer Ready (CONNECTED).")
        return proc

    LogWriting(2, "RendererPuller", "Renderer Never Connected, Killing.")

    try:
        if proc.poll() is None:        # 进程还活着才 kill
            proc.kill()
            proc.wait(timeout=2.0)
    except subprocess.TimeoutExpired:
        LogWriting(2, "RendererPuller", "Renderer Did Not Exit After Kill , Abandoned.")
    except OSError as e:
        LogWriting(2, "RendererPuller", f"Kill Failed: {e}")

    return None

def CrashSolver() -> None:
    global RepullTimes, RendererProc
    while True:
        proc = LaunchRenderer()

        if proc is None:
            RepullTimes += 1
            if RepullTimes >= 5:
                Exit(-1, "Renderer Failed To Launch Over 5 Times.")
            LogWriting(2, "RendererPuller", f"Retrying ({RepullTimes}).")
            time.sleep(1)
            continue

        RepullTimes = 0
        RendererProc = proc
        code = proc.wait()
        RendererProc = None

        if code == 0:
            LogWriting(4, "RendererPuller", "Renderer Exited Normally.")
            Exit(0, "Renderer Closed By User.")
            return

        LogWriting(2, "RendererPuller", f"Renderer Crashed, Code={code}.")

#拉起渲染测

def Exit(ExitCode: int, Reason: str = "") -> None:
    """
    统一退出入口：
      1. 记录退出原因
      2. 杀掉渲染进程（如果还活着）
      3. 停掉 Notifier（关闭监听 socket 和所有客户端连接）
      4. os._exit(ExitCode)
    os._exit 跳过 finally/atexit，所以上面每一步都必须显式完成。
    """
    global RendererProc

    if Reason:
        LogWriting(4 if ExitCode == 0 else 1, "Shutdown", f"Exit Code={ExitCode} , Reason: {Reason}")
    else:
        LogWriting(4 if ExitCode == 0 else 1, "Shutdown", f"Exit Code={ExitCode}")

    # 1. 砍渲染进程
    if RendererProc is not None:
        try:
            if RendererProc.poll() is None:
                RendererProc.kill()
                try:
                    RendererProc.wait(timeout=2.0)
                except subprocess.TimeoutExpired:
                    LogWriting(2, "Shutdown", "Renderer Did Not Exit After Kill , Abandoned.")
            LogWriting(4, "Shutdown", "Renderer Terminated.")
        except OSError as e:
            LogWriting(2, "Shutdown", f"Kill Renderer Failed: {e}")
        RendererProc = None

    # 2. 停 Notifier
    try:
        NotifierInstance.Stop()
        LogWriting(4, "Shutdown", "Notifier Stopped.")
    except Exception as e:
        LogWriting(2, "Shutdown", f"Stop Notifier Failed: {e}")

    # 3. 立即退出（跳过 finally/atexit）
    os._exit(ExitCode)

#退出事件

def Main() -> None:
    Selected : str = GlobalConfig.get("WorldSelected", "Default")
    SelectedPath : str = os.path.join(root, "WorldData", Selected)

    if not WorldLoader(Selected):
        LogWriting(2, "WorldLoader", f"World '{Selected}' Load Failed, Trying To Recover")

        # 只有目录存在时才备份；不存在就跳过备份，直接回退
        if os.path.exists(SelectedPath):
            DamagedBase : str = SelectedPath + "(Damaged)"
            DamagedPath : str = DamagedBase
            Suffix : int = 1
            while os.path.exists(DamagedPath):
                DamagedPath = f"{DamagedBase}_{Suffix}"
                Suffix += 1
            try:
                os.replace(SelectedPath, DamagedPath)
                LogWriting(2, "WorldLoader", f"Damaged World Moved To '{os.path.basename(DamagedPath)}'")
            except OSError as e:
                LogWriting(1, "WorldLoader", f"Failed To Move Damaged World: {e}")

        # 无论原来是否存在，都回退到 Default，并写回 GlobalConfig
        GlobalConfig["WorldSelected"] = "Default"
        AtomicWriteJson(os.path.join(root, "GlobalConfig.json"), GlobalConfig)

        if not WorldLoader("Default"):
            CreateNewWorld(WorldName="Default")
            if WorldLoader("Default"):
                LogWriting(4, "WorldLoader", "New Default World Created And Loaded Successfully!")
            else:
                LogWriting(1, "WorldLoader", "Even Default World Failed, Check WorldData/Default/")
        else:
            LogWriting(4, "WorldLoader", "Default World Loaded Successfully!")
    else:
        LogWriting(4, "WorldLoader", f"World '{Selected}' Loaded Successfully!")

    threading.Thread(target=CrashSolver).start()
    #拉起渲染进程

#主函数

if __name__ == "__main__":
    try:
        Main()
    except Exception as e:
        LogWriting(1, "Main", f"Unhandled Exception: {e}")
        Exit(-1, "Unhandled Exception In Main.")
