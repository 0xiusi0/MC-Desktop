// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace MCDesktop
{
    /// <summary>DXGI 枚举到的一块显卡。</summary>
    public sealed class GpuAdapterInfo
    {
        public string Name { get; init; }
        public uint VendorId { get; init; }
        public uint DeviceId { get; init; }
        public long DedicatedVideoMemory { get; init; }
        public bool IsSoftware { get; init; }

        /// <summary>
        /// GL_VENDOR 里应该出现的关键字，用于校验驱动是否真的按偏好切换了显卡。
        /// 认不出来时返回 null（跳过校验）。
        /// </summary>
        public string ExpectedGlVendor => VendorId switch
        {
            0x10DE => "NVIDIA",
            0x8086 => "Intel",
            0x1002 => "AMD",       // AMD 的 GL_VENDOR 历史上是 "ATI Technologies Inc."
            0x5143 => "Qualcomm",
            0x13B5 => "ARM",
            _ => null,
        };

        public override string ToString() =>
            $"{Name} [vendor=0x{VendorId:X4}, device=0x{DeviceId:X4}, " +
            $"vram={DedicatedVideoMemory / (1024 * 1024)}MiB{(IsSoftware ? ", software" : "")}]";
    }

    /// <summary>本机的显卡能力分级。</summary>
    public enum GpuTier
    {
        /// <summary>枚举不到任何硬件显卡（只有软件渲染器），只能用 GDI+。</summary>
        None,
        /// <summary>只有核显 / 没有可区分的独立显卡。</summary>
        Integrated,
        /// <summary>存在独立显卡，可以让 Windows 把本进程调度到“高性能”显卡上。</summary>
        HighPerformance,
    }

    /// <summary>
    /// 通过 DXGI 枚举显卡。只用 <c>IDXGIFactory1::EnumAdapters1</c>，
    /// 不创建 D3D 设备，因此没有任何副作用，也不会占用显卡。
    /// </summary>
    internal static class GpuEnumerator
    {
        private const uint AdapterFlagSoftware = 0x2;
        // 低于这个显存的一律当作虚拟/软件适配器（虚拟显示器、远程桌面等）
        private const long MinimumRealVideoMemory = 64L * 1024 * 1024;
        // 达到这个显存才认为是独立显卡（核显通常只上报 128~512 MiB dedicated）
        private const long DiscreteVideoMemoryThreshold = 1024L * 1024 * 1024;

        [DllImport("dxgi.dll", ExactSpelling = true)]
        private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct AdapterDesc1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string Description;
            public uint VendorId;
            public uint DeviceId;
            public uint SubSysId;
            public uint Revision;
            public UIntPtr DedicatedVideoMemory;
            public UIntPtr DedicatedSystemMemory;
            public UIntPtr SharedSystemMemory;
            public long AdapterLuid;
            public uint Flags;
        }

        // 方法顺序必须与原生 vtable 一致；未调用的方法只占位，签名随意。
        [ComImport]
        [Guid("770aae78-f26f-4dba-a829-253c83d1b387")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIFactory1
        {
            int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
            int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
            int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
            int GetParent(ref Guid riid, out IntPtr parent);
            int EnumAdapters(uint index, out IntPtr adapter);
            int MakeWindowAssociation(IntPtr windowHandle, uint flags);
            int GetWindowAssociation(out IntPtr windowHandle);
            int CreateSwapChain(IntPtr device, IntPtr desc, out IntPtr swapChain);
            int CreateSoftwareAdapter(IntPtr module, out IntPtr adapter);
            [PreserveSig]
            int EnumAdapters1(uint index, out IDXGIAdapter1 adapter);
            int IsCurrent();
        }

        [ComImport]
        [Guid("29038f61-3839-4626-91fd-086879011a05")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIAdapter1
        {
            int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
            int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
            int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
            int GetParent(ref Guid riid, out IntPtr parent);
            int EnumOutputs(uint index, out IntPtr output);
            int GetDesc(IntPtr desc);
            int CheckInterfaceSupport(ref Guid interfaceName, out long umdVersion);
            [PreserveSig]
            int GetDesc1(out AdapterDesc1 desc);
        }

        /// <summary>
        /// 枚举全部适配器。返回值表示 DXGI 本身是否可用；
        /// 可用但列表为空 = 本机确实没有可用显卡。
        /// </summary>
        public static bool TryEnumerate(out List<GpuAdapterInfo> adapters)
        {
            adapters = new List<GpuAdapterInfo>();

            IntPtr factoryPtr = IntPtr.Zero;
            IDXGIFactory1 factory = null;
            try
            {
                Guid iid = typeof(IDXGIFactory1).GUID;
                if (CreateDXGIFactory1(ref iid, out factoryPtr) < 0 || factoryPtr == IntPtr.Zero)
                    return false;

                factory = (IDXGIFactory1)Marshal.GetObjectForIUnknown(factoryPtr);

                for (uint index = 0; index < 32; index++)
                {
                    if (factory.EnumAdapters1(index, out IDXGIAdapter1 adapter) < 0)
                        break;

                    try
                    {
                        if (adapter.GetDesc1(out AdapterDesc1 desc) < 0)
                            continue;

                        adapters.Add(new GpuAdapterInfo
                        {
                            Name = desc.Description?.Trim() ?? string.Empty,
                            VendorId = desc.VendorId,
                            DeviceId = desc.DeviceId,
                            DedicatedVideoMemory = (long)desc.DedicatedVideoMemory.ToUInt64(),
                            IsSoftware = (desc.Flags & AdapterFlagSoftware) != 0,
                        });
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(adapter);
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                Logger.Warn("GPU", "DXGI adapter enumeration failed: " + ex.Message);
                adapters.Clear();
                return false;
            }
            finally
            {
                if (factory != null) Marshal.ReleaseComObject(factory);
                else if (factoryPtr != IntPtr.Zero) Marshal.Release(factoryPtr);
            }
        }

        /// <summary>判定分级，并给出“被认定为高性能”的那块显卡（可能是 null）。</summary>
        public static GpuTier Classify(IReadOnlyList<GpuAdapterInfo> adapters, out GpuAdapterInfo selected)
        {
            selected = null;
            if (adapters == null) return GpuTier.None;

            List<GpuAdapterInfo> real = adapters
                .Where(a => !a.IsSoftware && a.DedicatedVideoMemory >= MinimumRealVideoMemory)
                .OrderByDescending(a => a.DedicatedVideoMemory)
                .ToList();

            if (real.Count == 0)
            {
                // 退一步：显存信息不可信的适配器也算数（部分老驱动的 DedicatedVideoMemory 为 0）
                real = adapters.Where(a => !a.IsSoftware).ToList();
                if (real.Count == 0) return GpuTier.None;
            }

            selected = real[0];
            if (real.Count == 1)
            {
                // 只有一块显卡：没有可挑选的余地，但仍按它的能力给它正确分级
                return selected.DedicatedVideoMemory >= DiscreteVideoMemoryThreshold
                    ? GpuTier.HighPerformance
                    : GpuTier.Integrated;
            }

            if (selected.DedicatedVideoMemory >= DiscreteVideoMemoryThreshold)
                return GpuTier.HighPerformance;

            // 显存都不大时，靠厂商区分：与次选不同厂商（典型为 CPU 厂商的核显 + 另一家的独显）
            if (selected.VendorId != real[1].VendorId)
                return GpuTier.HighPerformance;

            return GpuTier.Integrated;
        }
    }
}
