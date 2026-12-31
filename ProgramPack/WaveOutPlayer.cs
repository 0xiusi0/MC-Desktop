// Designed & Programmed By Theseus_Xiusi
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace MCDesktop
{
    /// <summary>
    /// winmm waveOut 播放 16 位 PCM。
    /// 每次播放打开一个独立设备句柄，Windows 自己混音，所以同一帧里的多个音效互不打断。
    /// 播放线程是阻塞的，调用方必须放在后台线程（AudioManager 就是这么用的）。
    /// </summary>
    internal static class WaveOutPlayer
    {
        private const int WaveMapper = -1;
        private const int TimeBytes = 4;
        private const int WaveFormatPcm = 1;

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct WaveFormatEx
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WaveHdr
        {
            public IntPtr lpData;
            public int dwBufferLength;
            public int dwBytesRecorded;
            public IntPtr dwUser;
            public int dwFlags;
            public int dwLoops;
            public IntPtr lpNext;
            public IntPtr reserved;
        }

        // MMTIME 是 wType + 8 字节 union
        [StructLayout(LayoutKind.Sequential)]
        private struct MmTime
        {
            public uint wType;
            public uint Value;
            public uint ValueHigh;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WaveOutCaps
        {
            public ushort wMid;
            public ushort wPid;
            public uint vDriverVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szPname;
            public uint dwFormats;
            public ushort wChannels;
            public ushort wReserved1;
            public uint dwSupport;
        }

        [DllImport("winmm.dll")]
        private static extern int waveOutGetID(IntPtr hwo, out int deviceId);

        [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
        private static extern int waveOutGetDevCaps(int deviceId, ref WaveOutCaps caps, int size);

        [DllImport("winmm.dll")]
        private static extern int waveOutOpen(out IntPtr hwo, int deviceId,
            ref WaveFormatEx format, IntPtr callback, IntPtr instance, int flags);

        [DllImport("winmm.dll")]
        private static extern int waveOutPrepareHeader(IntPtr hwo, ref WaveHdr header, int size);

        [DllImport("winmm.dll")]
        private static extern int waveOutUnprepareHeader(IntPtr hwo, ref WaveHdr header, int size);

        [DllImport("winmm.dll")]
        private static extern int waveOutWrite(IntPtr hwo, ref WaveHdr header, int size);

        [DllImport("winmm.dll")]
        private static extern int waveOutGetPosition(IntPtr hwo, ref MmTime time, int size);

        [DllImport("winmm.dll")]
        private static extern int waveOutClose(IntPtr hwo);

        [DllImport("winmm.dll")]
        private static extern int waveOutReset(IntPtr hwo);

        /// <summary>
        /// 第一次真正播放时记下实际输出设备名。WAVE_MAPPER 解析到哪台设备取决于系统默认设置，
        /// 排查"没声音"时这行日志是最直接的线索。
        /// </summary>
        private static void LogDeviceOnce(IntPtr handle)
        {
            if (_deviceLogged) return;
            _deviceLogged = true;

            if (waveOutGetID(handle, out int deviceId) != 0) return;

            var caps = new WaveOutCaps();
            if (waveOutGetDevCaps(deviceId, ref caps, Marshal.SizeOf<WaveOutCaps>()) != 0) return;

            Logger.Info("Audio", $"waveOut device #{deviceId}: {caps.szPname} " +
                                 $"({caps.wChannels}ch, formats=0x{caps.dwFormats:X8})");
        }

        private static bool _deviceLogged;

        /// <summary>
        /// 阻塞播放一段 PCM。返回 false 表示设备打不开或写入失败（静默降级，不抛异常）。
        /// </summary>
        public static bool Play(short[] samples, int sampleRate, int channels,
            CancellationToken token, out string error)
        {
            error = null;

            if (samples == null || samples.Length == 0)
            {
                error = "empty buffer";
                return false;
            }

            int blockAlign = channels * sizeof(short);
            var format = new WaveFormatEx
            {
                wFormatTag = WaveFormatPcm,
                nChannels = (ushort)channels,
                nSamplesPerSec = (uint)sampleRate,
                nBlockAlign = (ushort)blockAlign,
                wBitsPerSample = 16,
                nAvgBytesPerSec = (uint)(sampleRate * blockAlign),
                cbSize = 0,
            };

            int result = waveOutOpen(out IntPtr handle, WaveMapper, ref format,
                IntPtr.Zero, IntPtr.Zero, 0);
            if (result != 0)
            {
                error = $"waveOutOpen failed ({result})";
                return false;
            }

            GCHandle pin = default;
            try
            {
                LogDeviceOnce(handle);

                pin = GCHandle.Alloc(samples, GCHandleType.Pinned);

                var header = new WaveHdr
                {
                    lpData = pin.AddrOfPinnedObject(),
                    dwBufferLength = samples.Length * sizeof(short),
                };

                int headerSize = Marshal.SizeOf<WaveHdr>();

                if (waveOutPrepareHeader(handle, ref header, headerSize) != 0)
                {
                    error = "waveOutPrepareHeader failed";
                    return false;
                }

                if (waveOutWrite(handle, ref header, headerSize) != 0)
                {
                    error = "waveOutWrite failed";
                    return false;
                }

                WaitForCompletion(handle, header.dwBufferLength, sampleRate, blockAlign, token);
                waveOutUnprepareHeader(handle, ref header, headerSize);
                return true;
            }
            finally
            {
                if (pin.IsAllocated) pin.Free();
                waveOutReset(handle);
                waveOutClose(handle);
            }
        }

        /// <summary>
        /// 轮询已播字节数。驱动不支持 TIME_BYTES 时退回按时长死等（音效最长 1 秒，可接受）。
        /// </summary>
        private static void WaitForCompletion(IntPtr handle, int totalBytes,
            int sampleRate, int blockAlign, CancellationToken token)
        {
            long durationMs = (long)totalBytes * 1000 / Math.Max(1, sampleRate * blockAlign);
            long budgetMs = durationMs + 2000;

            var watch = Stopwatch.StartNew();

            while (watch.ElapsedMilliseconds < budgetMs)
            {
                if (token.IsCancellationRequested) return;

                var time = new MmTime { wType = TimeBytes };
                if (waveOutGetPosition(handle, ref time, Marshal.SizeOf<MmTime>()) != 0)
                {
                    // 驱动不支持按字节查询：退回按时长等待
                    Thread.Sleep((int)Math.Min(durationMs, int.MaxValue));
                    return;
                }

                if (time.Value >= (uint)totalBytes) return;
                Thread.Sleep(8);
            }
        }
    }
}
