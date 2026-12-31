// Designed & Programmed By Theseus_Xiusi
using System;
using System.IO;
using System.Text;

namespace MCDesktop
{
    public static class Logger
    {
        private static readonly object _lock = new object();
        private static string _root;

        /// <summary>
        /// 由 MainForm 在 WorldLoader.Load 成功后调用，传入真实根目录。
        /// </summary>
        public static void Init(string root)
        {
            _root = root;
        }

        public static void Info(string partner, string message) => Write("INFO", partner, message);
        public static void Warn(string partner, string message) => Write("WARN", partner, message);
        public static void Error(string partner, string message) => Write("ERROR", partner, message);

        private static void Write(string level, string partner, string message)
        {
            if (string.IsNullOrEmpty(_root)) return;

            try
            {
                var now = DateTime.Now;
                string dir = Path.Combine(_root, "Logs", now.ToString("yyyyMMdd"));
                Directory.CreateDirectory(dir);

                string path = Path.Combine(dir, "Renderer.log");
                string line = $"[{now:yyyy-MM-ddTHH:mm:ss}][{level}][RENDERER - {partner}] : {message}\n";

                lock (_lock)
                {
                    File.AppendAllText(path, line, Encoding.UTF8);
                }
            }
            catch
            {
                // 日志失败不能影响主流程，静默吞掉
            }
        }
    }
}