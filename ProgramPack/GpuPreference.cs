// Designed & Programmed By Theseus_Xiusi
using System;
using Microsoft.Win32;

namespace MCDesktop
{
    /// <summary>
    /// Windows 的“按应用指定显卡”偏好（设置 → 系统 → 屏幕 → 显示卡）。
    ///
    /// 该偏好保存在 <c>HKCU\Software\Microsoft\DirectX\UserGpuPreferences</c>，
    /// 值名是可执行文件完整路径，数据形如 <c>SwapEffectUpgradeEnable=0;GpuPreference=1;</c>。
    /// 只有进程启动时才会读取，因此改写之后必须重启渲染端才会生效。
    /// </summary>
    internal static class GpuPreference
    {
        private const string RegistryKeyPath = @"Software\Microsoft\DirectX\UserGpuPreferences";
        private const string TokenName = "GpuPreference";

        /// <summary>由 Windows 决定（默认）。</summary>
        public const int LetWindowsDecide = 0;
        /// <summary>省电（核显）。</summary>
        public const int PowerSaving = 1;
        /// <summary>高性能（独显；没有独显时 Windows 会自动落到核显）。</summary>
        public const int HighPerformance = 2;

        public static string Describe(int preference) => preference switch
        {
            PowerSaving => "PowerSaving(1)",
            HighPerformance => "HighPerformance(2)",
            LetWindowsDecide => "LetWindowsDecide(0)",
            _ => $"value({preference})",
        };

        /// <summary>某个 exe 的原始偏好记录，用于“切换失败时回滚”。</summary>
        public readonly struct Snapshot
        {
            /// <summary>注册表里是否存在该 exe 的值。</summary>
            public bool Exists { get; init; }
            /// <summary>原始字符串（可能含其它 token）。</summary>
            public string Raw { get; init; }
            /// <summary>能否从中解析出 GpuPreference。</summary>
            public bool HasPreference { get; init; }
            /// <summary>解析出的值；<see cref="HasPreference"/> 为 false 时无意义。</summary>
            public int Preference { get; init; }
        }

        /// <summary>记录当前值（只读注册表），用于失败回滚。</summary>
        public static Snapshot Capture(string executablePath)
        {
            if (string.IsNullOrWhiteSpace(executablePath)) return default;

            try
            {
                using RegistryKey key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, false);
                if (key?.GetValue(executablePath) is not string raw) return default;

                bool parsed = TryParse(raw, out int preference);
                return new Snapshot
                {
                    Exists = true,
                    Raw = raw,
                    HasPreference = parsed,
                    Preference = preference,
                };
            }
            catch (Exception ex)
            {
                Logger.Warn("GPU", "Failed to read GPU preference: " + ex.Message);
                return default;
            }
        }

        /// <summary>
        /// 回滚到 <see cref="Capture"/> 记录的状态：原本不存在就删掉这一项，
        /// 原本存在就把原始字符串整条写回（其它 token 不会丢）。
        /// </summary>
        public static bool TryRestore(string executablePath, Snapshot snapshot, out string detail)
        {
            detail = string.Empty;
            if (string.IsNullOrWhiteSpace(executablePath))
            {
                detail = "GPU preference rollback skipped: executable path is unknown.";
                return false;
            }

            try
            {
                using RegistryKey key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, true);
                if (key == null)
                {
                    detail = "GPU preference rollback skipped: registry key is not writable.";
                    return false;
                }

                if (!snapshot.Exists)
                {
                    key.DeleteValue(executablePath, false);
                    detail = "GPU preference rolled back (entry removed).";
                    return true;
                }

                key.SetValue(executablePath, snapshot.Raw ?? string.Empty, RegistryValueKind.String);
                detail = "GPU preference rolled back to its previous value.";
                return true;
            }
            catch (Exception ex)
            {
                detail = "GPU preference rollback failed: " + ex.Message;
                return false;
            }
        }

        /// <summary>读取当前进程对应的偏好；不存在或读取失败时返回 false。</summary>
        public static bool TryRead(string executablePath, out int preference)
        {
            preference = LetWindowsDecide;
            Snapshot snapshot = Capture(executablePath);
            if (!snapshot.HasPreference) return false;
            preference = snapshot.Preference;
            return true;
        }

        /// <summary>
        /// 确保偏好为 <paramref name="preference"/>。返回是否真的改变了注册表值。
        /// 其它 token（如 SwapEffectUpgradeEnable）会被原样保留。
        /// </summary>
        public static bool Ensure(string executablePath, int preference, out string detail)
        {
            detail = string.Empty;
            if (string.IsNullOrWhiteSpace(executablePath))
            {
                detail = "Cannot set GPU preference: executable path is unknown.";
                return false;
            }

            try
            {
                using RegistryKey key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath, true);
                if (key == null)
                {
                    detail = "Cannot set GPU preference: registry key is not writable.";
                    return false;
                }

                string existing = key.GetValue(executablePath) as string;
                int current = LetWindowsDecide;
                bool hasValue = existing != null && TryParse(existing, out current);

                if (hasValue && current == preference)
                {
                    detail = $"GPU preference already {Describe(preference)}.";
                    return false;
                }

                string updated = BuildValue(existing, preference);
                key.SetValue(executablePath, updated, RegistryValueKind.String);

                // 回读校验：写不进去（例如组策略）时不要触发重启，否则会来回重启
                if (key.GetValue(executablePath) is not string verify ||
                    !TryParse(verify, out int written) || written != preference)
                {
                    detail = "GPU preference write could not be verified; keeping current GPU.";
                    return false;
                }

                detail = $"GPU preference {Describe(current)} -> {Describe(preference)} (applies at the next launch).";
                return true;
            }
            catch (Exception ex)
            {
                detail = "Failed to write GPU preference: " + ex.Message;
                return false;
            }
        }

        private static bool TryParse(string raw, out int preference)
        {
            preference = LetWindowsDecide;
            foreach (string token in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = token.Trim();
                if (!trimmed.StartsWith(TokenName + "=", StringComparison.OrdinalIgnoreCase))
                    continue;

                string value = trimmed.Substring(TokenName.Length + 1).Trim();
                if (int.TryParse(value, out int parsed))
                {
                    preference = parsed;
                    return true;
                }
            }

            return false;
        }

        private static string BuildValue(string existing, int preference)
        {
            var builder = new System.Text.StringBuilder();

            if (!string.IsNullOrWhiteSpace(existing))
            {
                foreach (string token in existing.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    string trimmed = token.Trim();
                    if (trimmed.Length == 0) continue;
                    if (trimmed.StartsWith(TokenName + "=", StringComparison.OrdinalIgnoreCase)) continue;
                    builder.Append(trimmed).Append(';');
                }
            }

            builder.Append(TokenName).Append('=').Append(preference).Append(';');
            return builder.ToString();
        }
    }
}
