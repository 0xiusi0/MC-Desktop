// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;

namespace MCDesktop
{
    /// <summary>
    /// 启动期的显卡选择：
    ///
    /// 1. 有独显 → 把本进程的 Windows 显卡偏好写成“高性能”，重启后 OpenGL 上下文就落在独显上；
    /// 2. 只有核显 → 仍然写“高性能”，Windows 会自动落到唯一的核显（无需重启）；
    /// 3. 完全枚举不到显卡 → 把 GlobalConfig 的 UseHardwareAcceleration 改为 false 并重启，改走 GDI+。
    ///
    /// 重启由本进程自己发起：新实例带 <c>--await-pid</c> 等待旧进程退出，避免抢占 TCP 端口；
    /// 同时用环境变量标记一次，保证「改写失败 → 反复重启」不会发生。
    /// </summary>
    internal static class GpuBootstrap
    {
        internal const string RestartGuardVariable = "MCDESKTOP_GPU_RESTARTED";

        /// <summary>旧实例最长等待时间；超时后继续启动，由端口占用检查给出明确错误。</summary>
        private static readonly TimeSpan PreviousInstanceTimeout = TimeSpan.FromSeconds(10);

        /// <summary>首选（高性能）显卡对应的 GL_VENDOR 关键字，供 GL 上下文创建后校验。</summary>
        public static string ExpectedGlVendor { get; private set; }

        /// <summary>本机所有非软件渲染器对应的 GL_VENDOR 关键字（用于放宽校验）。</summary>
        public static IReadOnlyList<string> AvailableGlVendors => _availableGlVendors;

        /// <summary>当前 OpenGL 上下文实际落到的 vendor / renderer（供 UI 显示）。</summary>
        public static string ActiveGlRenderer { get; internal set; }

        private static readonly List<string> _availableGlVendors = new List<string>();

        /// <summary>
        /// 做出显卡决策。返回 true 表示已经安排重启，调用方必须立即退出。
        /// </summary>
        public static bool TryApply(string root)
        {
            if (Environment.GetEnvironmentVariable(RestartGuardVariable) == "1")
            {
                Logger.Info("GPU", "GPU bootstrap skipped (process was already restarted once).");
                DescribeMachine();
                return false;
            }

            if (!Program.ReadUseHardwareAcceleration(root))
            {
                Logger.Info("GPU", "UseHardwareAcceleration=false; GPU detection skipped, " +
                                   "the user explicitly chose the GDI+ backend.");
                return false;
            }

            if (!DescribeMachine())
            {
                Logger.Warn("GPU", "DXGI unavailable; keeping the current GPU preference.");
                return false;
            }

            // UI 里选中的显卡优先：有明确选择时不再看 AutoSelectHighPerformanceGpu
            string preferredGpu = ReadPreferredGpu(root);
            bool hasPreferred = !string.IsNullOrWhiteSpace(preferredGpu);

            GpuTier tier = LastTier;

            if (tier == GpuTier.None)
            {
                Logger.Warn("GPU", "No usable GPU; switching to the GDI+ backend and restarting.");
                if (!WriteUseHardwareAcceleration(root, false))
                {
                    Logger.Error("GPU", "Failed to persist UseHardwareAcceleration=false; " +
                                        "continuing with the OpenGL backend.");
                    return false;
                }

                if (ScheduleRestart("no GPU available -> GDI+"))
                    return true;

                // 拉不起新进程：把配置改回去，当前进程继续用 OpenGL 跑完这次会话
                WriteUseHardwareAcceleration(root, true);
                Logger.Error("GPU", "Could not restart with the GDI+ backend; " +
                                    "keeping OpenGL for this session.");
                return false;
            }

            if (!hasPreferred && !ReadAutoSelection(root))
            {
                Logger.Info("GPU", "AutoSelectHighPerformanceGpu=false; GPU preference left untouched.");
                ExpectedGlVendor = null;
                return false;
            }

            // 目标偏好：Windows 只有两档可用——挑中"高性能那块"就写 HighPerformance，
            // 挑中别的（核显）就写 PowerSaving。
            int desiredPreference = GpuPreference.HighPerformance;
            if (hasPreferred)
            {
                GpuAdapterInfo chosen = FindAdapter(preferredGpu);
                if (chosen == null)
                {
                    Logger.Warn("GPU", $"首选显卡 '{preferredGpu}' 不在本机枚举列表里，" +
                                       "回退到自动选择（高性能）。");
                }
                else
                {
                    bool isHighPerformance = LastSelected == null ||
                        string.Equals(LastSelected.Name, chosen.Name, StringComparison.OrdinalIgnoreCase);
                    desiredPreference = isHighPerformance
                        ? GpuPreference.HighPerformance
                        : GpuPreference.PowerSaving;
                    ExpectedGlVendor = chosen.ExpectedGlVendor;
                    Logger.Info("GPU", $"UI 首选显卡 = '{chosen.Name}' → " +
                                       $"目标偏好 {GpuPreference.Describe(desiredPreference)}");
                }
            }

            string exePath = GetExecutableKeyPath();
            if (string.Equals(Path.GetFileName(exePath), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
            {
                // 通过 `dotnet MCDesktop.dll` 启动时进程宿主是 dotnet.exe，
                // 写它的偏好会波及所有 .NET 程序，宁可不切换。
                Logger.Info("GPU", "dotnet host detected; skipping the GPU preference write " +
                                   "(writing it would affect every .NET app). " +
                                   "Publish or run MCDesktop.exe directly to test GPU selection.");
                return false;
            }

            // 用户自己设过的偏好（例如在 Windows 里选“省电”）不覆盖，只提示；
            // 但 UI 里明确挑过显卡时按 UI 的选择走。
            GpuPreference.Snapshot snapshot = GpuPreference.Capture(exePath);
            if (snapshot.HasPreference && !hasPreferred)
            {
                if (snapshot.Preference == GpuPreference.HighPerformance)
                {
                    Logger.Info("GPU", $"GPU preference already {GpuPreference.Describe(snapshot.Preference)}.");
                }
                else
                {
                    Logger.Info("GPU", $"Detected a manual GPU preference " +
                                       $"({GpuPreference.Describe(snapshot.Preference)}); skipping the automatic " +
                                       "switch. Clear that registry entry (or set " +
                                       "AutoSelectHighPerformanceGpu=false) if you want the renderer to choose.");
                }

                return false;
            }

            bool changed = GpuPreference.Ensure(exePath, desiredPreference, out string detail);
            Logger.Info("GPU", detail);

            if (!changed)
                return false;

            if (LastRealAdapterCount <= 1)
            {
                // 只有一块显卡：偏好写进去也不会改变实际使用的显卡，没必要为此重启
                Logger.Info("GPU", "Only one GPU present; preference recorded without restarting.");
                return false;
            }

            if (ScheduleRestart("GPU preference updated to " + GpuPreference.Describe(desiredPreference)))
                return true;

            // 拉不起新进程：回滚注册表，当前进程继续用现有显卡运行
            GpuPreference.TryRestore(exePath, snapshot, out string restoreDetail);
            Logger.Error("GPU", "Automatic GPU switch failed; continuing on the current GPU. " + restoreDetail);
            return false;
        }

        /// <summary>
        /// 运行期切换首选显卡（UI 的候选框）：
        /// 把选择落到 Windows 的按应用显卡偏好，需要时自己拉起新实例。
        /// 返回 true 表示已经安排重启，调用方必须立刻退出进程。
        /// </summary>
        public static bool TrySwitchTo(string preferredName, out string detail)
        {
            detail = string.Empty;

            if (string.IsNullOrWhiteSpace(preferredName))
            {
                detail = "已切换到自动选择，重启渲染端后生效。";
                return false;
            }

            if (Environment.GetEnvironmentVariable(RestartGuardVariable) == "1")
            {
                detail = "本进程已经因显卡切换重启过一次，避免循环不再重启；下次启动时生效。";
                return false;
            }

            string exePath = GetExecutableKeyPath();
            if (string.IsNullOrEmpty(exePath) ||
                string.Equals(Path.GetFileName(exePath), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
            {
                detail = "当前以 dotnet 宿主运行，写显卡偏好会影响所有 .NET 程序，已跳过；" +
                         "用发布后的 MCDesktop.exe 启动即可生效。";
                return false;
            }

            if (!DescribeMachine())
            {
                detail = "DXGI 不可用，无法切换显卡。";
                return false;
            }

            GpuAdapterInfo chosen = FindAdapter(preferredName);
            if (chosen == null)
            {
                detail = $"本机枚举不到显卡 '{preferredName}'。";
                return false;
            }

            bool isHighPerformance = LastSelected == null ||
                string.Equals(LastSelected.Name, chosen.Name, StringComparison.OrdinalIgnoreCase);
            int preference = isHighPerformance
                ? GpuPreference.HighPerformance
                : GpuPreference.PowerSaving;

            GpuPreference.Snapshot snapshot = GpuPreference.Capture(exePath);
            bool changed = GpuPreference.Ensure(exePath, preference, out string ensureDetail);
            Logger.Info("GPU", $"切换首选显卡 → '{chosen.Name}' ({GpuPreference.Describe(preference)}): {ensureDetail}");

            if (!changed)
            {
                detail = $"Windows 显卡偏好已是 {GpuPreference.Describe(preference)}，无需重启。";
                return false;
            }

            if (LastRealAdapterCount <= 1)
            {
                detail = "本机只有一块可用显卡，偏好已记录，无需重启。";
                return false;
            }

            if (ScheduleRestart($"GPU switch requested -> {chosen.Name}"))
            {
                detail = $"正在重启渲染端以切到 '{chosen.Name}'。";
                return true;
            }

            GpuPreference.TryRestore(exePath, snapshot, out string restoreDetail);
            detail = "无法拉起新实例，显卡切换已回滚：" + restoreDetail;
            return false;
        }

        /// <summary>
        /// 当前 Windows 上本进程的显卡偏好（读注册表），供 UI 显示"已生效/待重启"。
        /// </summary>
        public static int? ReadCurrentPreference()
        {
            string exePath = GetExecutableKeyPath();
            if (string.IsNullOrEmpty(exePath)) return null;

            GpuPreference.Snapshot snapshot = GpuPreference.Capture(exePath);
            return snapshot.HasPreference ? snapshot.Preference : (int?)null;
        }

        private static GpuAdapterInfo FindAdapter(string name)
        {
            for (int i = 0; i < LastAdapters.Count; i++)
            {
                GpuAdapterInfo adapter = LastAdapters[i];
                if (adapter.IsSoftware) continue;
                if (string.Equals(adapter.Name, name, StringComparison.OrdinalIgnoreCase))
                    return adapter;
            }
            return null;
        }

        private static string ReadPreferredGpu(string root)
        {
            GlobalConfigData config = ReadConfig(root);
            return config?.Settings?.PreferredGpu ?? string.Empty;
        }

        /// <summary>最近一次 <see cref="DescribeMachine"/> 的结果，供后续判断复用。</summary>
        private static GpuTier LastTier { get; set; }
        private static GpuAdapterInfo LastSelected { get; set; }
        private static int LastRealAdapterCount { get; set; }
        private static readonly List<GpuAdapterInfo> LastAdapters = new List<GpuAdapterInfo>();

        /// <summary>
        /// 枚举并记录本机显卡情况（只读，不写注册表也不写配置）。
        /// 同时更新 <see cref="ExpectedGlVendor"/>，供 GL 上下文创建后校验。
        /// 返回 false 表示 DXGI 不可用。
        /// </summary>
        private static bool DescribeMachine()
        {
            if (!GpuEnumerator.TryEnumerate(out var adapters))
                return false;

            LastTier = GpuEnumerator.Classify(adapters, out GpuAdapterInfo selected);
            LastSelected = selected;
            LastRealAdapterCount = adapters.Count(a => !a.IsSoftware);
            ExpectedGlVendor = LastTier == GpuTier.None ? null : selected?.ExpectedGlVendor;

            LastAdapters.Clear();
            LastAdapters.AddRange(adapters);

            _availableGlVendors.Clear();
            foreach (GpuAdapterInfo adapter in adapters)
            {
                if (adapter.IsSoftware) continue;
                string keyword = adapter.ExpectedGlVendor;
                if (!string.IsNullOrEmpty(keyword) && !_availableGlVendors.Contains(keyword))
                    _availableGlVendors.Add(keyword);
            }

            Logger.Info("GPU", $"adapters={adapters.Count}: " +
                               (adapters.Count == 0 ? "<none>" : string.Join(" | ", adapters)));
            Logger.Info("GPU", $"tier={LastTier} highPerformanceAdapter={selected?.Name ?? "<none>"}");
            return true;
        }

        /// <summary>
        /// 写入与读取必须用同一个规范化路径，否则会出现“写进去了但读不到”、每次启动都重启。
        /// </summary>
        private static string GetExecutableKeyPath()
        {
            string path = Environment.ProcessPath;
            if (string.IsNullOrEmpty(path))
            {
                try { path = Application.ExecutablePath; } catch (Exception) { }
            }

            if (string.IsNullOrEmpty(path)) return null;

            try { path = Path.GetFullPath(path); } catch (Exception) { }

            try
            {
                FileSystemInfo target = File.ResolveLinkTarget(path, true);
                if (target != null) path = Path.GetFullPath(target.FullName);
            }
            catch (Exception)
            {
                // 不是链接或无权解析，保持原样
            }

            return GetLongPath(path);
        }

        /// <summary>把 8.3 短路径转成完整路径；失败时原样返回。</summary>
        private static string GetLongPath(string path)
        {
            try
            {
                var buffer = new StringBuilder(1024);
                uint length = GetLongPathName(path, buffer, (uint)buffer.Capacity);
                if (length == 0) return path;
                if (length < buffer.Capacity) return buffer.ToString(0, (int)length);

                var larger = new StringBuilder((int)length + 1);
                return GetLongPathName(path, larger, (uint)larger.Capacity) > 0 ? larger.ToString() : path;
            }
            catch (Exception)
            {
                return path;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetLongPathName(string shortPath, StringBuilder longPath, uint bufferLength);

        /// <summary>新实例等待旧实例释放资源（主要是 TCP 端口）后再继续启动。</summary>
        public static void WaitForPreviousInstance(int processId)
        {
            if (processId <= 0) return;

            TimeSpan timeout = PreviousInstanceTimeout;

            Process previous;
            try
            {
                previous = Process.GetProcessById(processId);
            }
            catch (ArgumentException)
            {
                return;   // 进程已经不存在
            }
            catch (Exception ex)
            {
                Logger.Warn("Startup", "Cannot inspect the previous instance: " + ex.Message);
                return;
            }

            using (previous)
            {
                try
                {
                    if (previous.HasExited) return;

                    Logger.Info("Startup", $"Waiting for the previous instance (pid={processId}) to exit " +
                                           $"(timeout {timeout.TotalSeconds:0}s)...");

                    // 到点返回 false；不强制结束旧进程（它可能正在原子写 Hotbar.json 等文件）
                    if (!previous.WaitForExit((int)timeout.TotalMilliseconds))
                    {
                        Logger.Warn("Startup", $"Previous instance (pid={processId}) did not exit within " +
                                               $"{timeout.TotalSeconds:0}s; continuing startup anyway " +
                                               "(the TCP port may still be occupied).");
                        return;
                    }

                    Logger.Info("Startup", $"Previous instance (pid={processId}) exited; continuing startup.");
                }
                catch (Exception ex)
                {
                    Logger.Warn("Startup", "Waiting for the previous instance failed: " + ex.Message);
                }
            }
        }

        /// <summary>
        /// 拉起新实例。原命令行参数原样转发（尤其 <c>--root</c>），再追加
        /// <c>--await-pid &lt;当前pid&gt;</c>。用 <see cref="ProcessStartInfo.ArgumentList"/>
        /// 让运行时按 Windows 规则处理引号，路径含空格时不会被拆开。
        /// 返回 false 表示没能拉起新进程，调用方需要回滚并继续运行。
        /// </summary>
        private static bool ScheduleRestart(string reason)
        {
            string executable = Environment.ProcessPath;
            if (string.IsNullOrEmpty(executable))
            {
                Logger.Error("GPU", "Cannot restart: executable path is unknown.");
                return false;
            }

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = executable,
                    WorkingDirectory = Path.GetDirectoryName(executable) ?? AppContext.BaseDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };

                string[] arguments = Environment.GetCommandLineArgs();
                for (int i = 1; i < arguments.Length; i++)
                {
                    if (arguments[i] == "--await-pid")
                    {
                        i++;   // 丢掉上一次重启留下的等待参数
                        continue;
                    }

                    startInfo.ArgumentList.Add(arguments[i]);
                }

                startInfo.ArgumentList.Add("--await-pid");
                startInfo.ArgumentList.Add(Environment.ProcessId.ToString());
                startInfo.Environment[RestartGuardVariable] = "1";

                Logger.Info("GPU", $"Restarting renderer ({reason}): {executable} " +
                                   $"[{string.Join(' ', startInfo.ArgumentList)}]");
                Process.Start(startInfo);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Error("GPU", "Failed to start the replacement process: " + ex);
                return false;
            }
        }

        // ---------- GlobalConfig 读写（此时 WorldManager 还没创建） ----------

        private static string ConfigPath(string root) => Path.Combine(root, "GlobalConfig.json");

        private static GlobalConfigData ReadConfig(string root)
        {
            try
            {
                string path = ConfigPath(root);
                if (!File.Exists(path)) return null;

                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                return JsonSerializer.Deserialize<GlobalConfigData>(stream,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch (Exception ex)
            {
                Logger.Warn("GPU", "Failed to read GlobalConfig.json: " + ex.Message);
                return null;
            }
        }

        private static bool ReadAutoSelection(string root)
        {
            GlobalConfigData config = ReadConfig(root);
            return config?.Settings?.AutoSelectHighPerformanceGpu ?? true;
        }

        private static bool WriteUseHardwareAcceleration(string root, bool value)
        {
            try
            {
                GlobalConfigData config = ReadConfig(root);
                if (config == null)
                {
                    Logger.Error("GPU", "GlobalConfig.json is missing; cannot change the backend.");
                    return false;
                }

                config.Settings ??= new GlobalSettings();
                config.Settings.UseHardwareAcceleration = value;
                return WorldManager.AtomicWriteJson(ConfigPath(root), config);
            }
            catch (Exception ex)
            {
                Logger.Error("GPU", "Failed to write GlobalConfig.json: " + ex.Message);
                return false;
            }
        }
    }
}
