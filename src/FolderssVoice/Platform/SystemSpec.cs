using System;
using System.IO;
using System.Runtime.InteropServices;
using FolderssVoice.Core;
using Microsoft.Win32;

namespace FolderssVoice.Platform
{
    /// <summary>
    /// 이 PC 사양 읽기(설정 > 녹음기 > [설치]의 판정용). 항목마다 따로 읽고 실패하면 그 항목만 모름(null)으로 둔다 — 탭이 깨지지 않게.
    /// GPU는 DXGI(전용 메모리가 64비트라 4GB 넘는 카드도 맞게 나옴 — WMI AdapterRAM은 4GB 상한이라 쓰지 않는다).
    /// </summary>
    internal static class SystemSpec
    {
        private static readonly Lazy<(string Name, long? Memory, int Vendor)> Gpu = new Lazy<(string, long?, int)>(ReadGpu);
        private static readonly Lazy<string> Cpu = new Lazy<string>(ReadCpuName);

        /// <param name="modelFolder">디스크 여유를 볼 폴더(없어도 드라이브만 있으면 된다).</param>
        public static PcSpec Read(string modelFolder)
        {
            var spec = new PcSpec { LogicalCores = Environment.ProcessorCount, CpuName = Cpu.Value };
            try
            {
                var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
                if (GlobalMemoryStatusEx(ref status))
                {
                    spec.TotalMemory = (long)status.ullTotalPhys;
                    spec.FreeMemory = (long)status.ullAvailPhys;
                }
            }
            catch (Exception) { }
            try
            {
                string root = Path.GetPathRoot(Path.GetFullPath(modelFolder));
                if (!string.IsNullOrEmpty(root))
                    spec.DiskFree = new DriveInfo(root).AvailableFreeSpace;
            }
            catch (Exception) { }
            var gpu = Gpu.Value;
            spec.GpuName = gpu.Name;
            spec.GpuMemory = gpu.Memory;
            spec.GpuVendorId = gpu.Vendor;
            return spec;
        }

        private static string ReadCpuName()
        {
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                    return (key?.GetValue("ProcessorNameString") as string)?.Trim();
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>하드웨어 어댑터 중 전용 메모리가 가장 큰 것(소프트웨어 어댑터·Microsoft Basic Render Driver 제외).</summary>
        private static (string, long?, int) ReadGpu()
        {
            IDXGIFactory1 factory = null;
            try
            {
                var iid = typeof(IDXGIFactory1).GUID;
                if (CreateDXGIFactory1(ref iid, out var obj) < 0 || obj == null)
                    return (null, null, 0);
                factory = (IDXGIFactory1)obj;
                string bestName = null;
                long bestMemory = -1;
                int bestVendor = 0;
                for (uint i = 0; i < 16; i++)
                {
                    if (factory.EnumAdapters1(i, out var adapter) < 0 || adapter == null)
                        break;      // DXGI_ERROR_NOT_FOUND
                    try
                    {
                        if (adapter.GetDesc1(out var desc) < 0)
                            continue;
                        if ((desc.Flags & 2) != 0 || desc.VendorId == 0x1414)     // DXGI_ADAPTER_FLAG_SOFTWARE, Microsoft
                            continue;
                        long memory = (long)desc.DedicatedVideoMemory.ToUInt64();
                        if (memory > bestMemory)
                        {
                            bestMemory = memory;
                            bestName = (desc.Description ?? "").Trim();
                            bestVendor = (int)desc.VendorId;
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(adapter);
                    }
                }
                return bestName == null ? (null, null, 0) : (bestName, bestMemory, bestVendor);
            }
            catch (Exception)
            {
                return (null, null, 0);
            }
            finally
            {
                if (factory != null)
                    Marshal.ReleaseComObject(factory);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength, dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX status);

        [DllImport("dxgi.dll")]
        private static extern int CreateDXGIFactory1(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object factory);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DXGI_ADAPTER_DESC1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
            public uint VendorId, DeviceId, SubSysId, Revision;
            public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
            public uint AdapterLuidLow;
            public int AdapterLuidHigh;
            public uint Flags;
        }

        // COM 선언: 앞선 메서드는 vtable 순서를 맞추기 위한 자리(쓰지 않음).
        [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIFactory1
        {
            void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();             // IDXGIObject
            void EnumAdapters(); void MakeWindowAssociation(); void GetWindowAssociation(); void CreateSwapChain(); void CreateSoftwareAdapter();   // IDXGIFactory
            [PreserveSig] int EnumAdapters1(uint index, out IDXGIAdapter1 adapter);
            [PreserveSig] bool IsCurrent();
        }

        [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIAdapter1
        {
            void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();             // IDXGIObject
            void EnumOutputs(); void GetDesc(); void CheckInterfaceSupport();                                          // IDXGIAdapter
            [PreserveSig] int GetDesc1(out DXGI_ADAPTER_DESC1 desc);
        }
    }
}
