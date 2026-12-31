// Designed & Programmed By Theseus_Xiusi
using System;
using System.IO;
using System.Text.Json;
using System.Windows.Forms;

namespace MCDesktop
{
    internal static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // 任何未处理异常都只写日志，不弹模态对话框（否则会卡住退出流程）
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) =>
                Logger.Error("Crash", "Unhandled UI exception: " + e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
                Logger.Error("Crash", "Unhandled exception: " + e.ExceptionObject);

            string root = null;
            int awaitPid = 0;
            bool skipGpuBootstrap = false;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--root" && i + 1 < args.Length)
                {
                    root = args[++i];
                }
                else if (args[i] == "--await-pid" && i + 1 < args.Length)
                {
                    int.TryParse(args[i + 1], out awaitPid);
                    i++;
                }
                else if (args[i] == "--no-gpu-bootstrap")
                {
                    skipGpuBootstrap = true;
                }
            }

            // 没传 --root 就自己往上找：以 GlobalConfig.json 所在目录为根
            // （否则会把默认配置写进输出目录，世界反而读不到原来的配置）
            if (string.IsNullOrWhiteSpace(root))
                root = WorldLoader.FindRoot(AppContext.BaseDirectory) ?? AppContext.BaseDirectory;

            // 早于 WorldManager 初始化日志，否则启动期（含显卡决策）的日志会全部丢失
            Logger.Init(root);

            // 连接状态集契约自检（程序化 47 格掩码表 + Compact5 归并）
            if (Environment.GetEnvironmentVariable("MCDESKTOP_CONN_SELFTEST") == "1")
            {
                string selfTestError = ConnectorStateSet.SelfTest();
                if (selfTestError != null)
                    Logger.Error("ConnStateSet", "SelfTest FAILED: " + selfTestError);

                selfTestError = ConnectorTextureGenerator.SelfTest();
                if (selfTestError != null)
                    Logger.Error("ConnGen", "SelfTest FAILED: " + selfTestError);

                selfTestError = StructureBootstrap.SelfTest();
                if (selfTestError != null)
                    Logger.Error("Structures", "SelfTest FAILED: " + selfTestError);
            }

            // 自重启后先确认 root/世界没跑偏（P0-1 的观测点）
            Logger.Info("Startup", $"Process {Environment.ProcessId} started: root='{root}'" +
                                   (awaitPid > 0 ? $", await-pid={awaitPid}" : string.Empty) +
                                   (args.Length > 0 ? $", args=[{string.Join(' ', args)}]" : string.Empty));

            // 上一实例（GPU 偏好/后端切换触发的重启）退出前不要抢 TCP 端口
            GpuBootstrap.WaitForPreviousInstance(awaitPid);

            // 渲染后端由 GlobalConfig.json 的 Settings.UseHardwareAcceleration 决定。
            // 读不到配置时按默认值（硬件加速）处理；真正初始化 OpenGL 失败时
            // GlRenderHost 内部会自动回退到 GDI+，不会白屏。
            //
            // 启动前还会按本机显卡情况确定 Windows 的显卡偏好：需要切换时本进程会
            // 拉起新实例并退出，所以这里返回 true 必须立刻结束当前进程。
            if (!skipGpuBootstrap && GpuBootstrap.TryApply(root))
                return;

            bool useGl = ReadUseHardwareAcceleration(root);

            RenderHostBase host = useGl
                ? new GlRenderHost(root)
                : new GdiRenderHost(root);

            host.Run();
        }

        internal static bool ReadUseHardwareAcceleration(string root)
        {
            try
            {
                string path = Path.Combine(root, "GlobalConfig.json");
                if (!File.Exists(path)) return true;

                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(stream);

                if (doc.RootElement.TryGetProperty("Settings", out var settings) &&
                    settings.ValueKind == JsonValueKind.Object &&
                    settings.TryGetProperty("UseHardwareAcceleration", out var flag) &&
                    (flag.ValueKind == JsonValueKind.True || flag.ValueKind == JsonValueKind.False))
                    return flag.GetBoolean();
            }
            catch (Exception)
            {
                // 读不出来就用默认值，GlRenderHost 自带回退
            }

            return true;
        }
    }
}
