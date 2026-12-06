using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace GameOverlay
{
    sealed class Metrics
    {
        public double? Cpu, ClockGhz, Gpu, Temperature, Send, Receive;
        public ulong RamUsed, RamTotal, GpuUsed, GpuTotal;
        public bool IncludesSharedMemory;
        public int? Wifi;
        public string WifiLabel
        {
            get
            {
                if (!Wifi.HasValue) return "未知";
                if (Wifi < 0) return "未连";
                if (Wifi >= 80) return "强";
                if (Wifi >= 60) return "良";
                if (Wifi >= 40) return "中";
                return "弱";
            }
        }
    }

    sealed class Sensors : IDisposable
    {
        readonly Counters counters = new Counters();
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly IntPtr processorFrequency, processorPerformance;
        readonly IntPtr dedicatedMemory, sharedMemory;
        readonly Adapter adapter;
        IntPtr wlan, gpu;
        bool nvmlInitialized;
        ulong lastIdle, lastCpuTime;
        long lastSent, lastReceived;
        double lastNetworkTime;
        string lastAdapter;

        public Sensors()
        {
            processorFrequency = counters.Add(@"\Processor Information(_Total)\Processor Frequency");
            processorPerformance = counters.Add(@"\Processor Information(_Total)\% Processor Performance");
            adapter = Adapter.FindNvidia();
            if (adapter != null)
            {
                var instance = String.Format("luid_0x{0:x8}_0x{1:x8}_phys_0", adapter.HighLuid, adapter.LowLuid);
                dedicatedMemory = counters.Add(@"\GPU Adapter Memory(" + instance + @")\Dedicated Usage");
                sharedMemory = counters.Add(@"\GPU Adapter Memory(" + instance + @")\Shared Usage");
            }
            try
            {
                nvmlInitialized = nvmlInit_v2() == 0;
                if (nvmlInitialized) nvmlDeviceGetHandleByIndex_v2(0, out gpu);
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        public Metrics Sample()
        {
            var result = new Metrics();
            counters.Collect();
            ulong idle, kernel, user;
            if (GetSystemTimes(out idle, out kernel, out user))
            {
                ulong total = kernel + user;
                if (lastCpuTime > 0 && total > lastCpuTime && idle >= lastIdle)
                    result.Cpu = Math.Max(0, 100.0 * (1 - (double)(idle - lastIdle) / (total - lastCpuTime)));
                lastIdle = idle;
                lastCpuTime = total;
            }
            double? frequency = counters.Value(processorFrequency);
            double? performance = counters.Value(processorPerformance);
            if (frequency > 0 && performance > 0)
                result.ClockGhz = frequency * performance / 100000;

            var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf(typeof(MemoryStatus)) };
            if (GlobalMemoryStatusEx(ref memory))
            {
                result.RamTotal = memory.Total;
                result.RamUsed = memory.Total - memory.Available;
            }

            if (gpu != IntPtr.Zero)
            {
                GpuUtilization utilization;
                uint temperature;
                if (nvmlDeviceGetUtilizationRates(gpu, out utilization) == 0) result.Gpu = utilization.Gpu;
                if (nvmlDeviceGetTemperature(gpu, 0, out temperature) == 0) result.Temperature = temperature;
            }

            double? dedicated = counters.Value(dedicatedMemory);
            double? shared = counters.Value(sharedMemory);
            if (adapter != null && dedicated >= 0 && shared >= 0)
            {
                result.GpuTotal = adapter.Dedicated + adapter.Shared;
                result.GpuUsed = (ulong)(dedicated.Value + shared.Value);
                result.IncludesSharedMemory = true;
            }
            else if (gpu != IntPtr.Zero)
            {
                GpuMemory vram;
                if (nvmlDeviceGetMemoryInfo(gpu, out vram) == 0)
                {
                    result.GpuTotal = vram.Total;
                    result.GpuUsed = vram.Used;
                }
            }
            ReadNetwork(result);
            return result;
        }

        void ReadNetwork(Metrics result)
        {
            try
            {
                var adapters = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(nic => nic.OperationalStatus == OperationalStatus.Up).ToArray();
                var wifi = adapters.FirstOrDefault(nic => nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211);
                var ethernet = adapters.FirstOrDefault(nic => nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet
                    && nic.GetIPProperties().GatewayAddresses.Count > 0);
                result.Wifi = wifi == null ? (int?)-1 : WifiQuality(wifi.Id);
                var active = ethernet ?? wifi;
                if (active == null)
                {
                    lastAdapter = null;
                    return;
                }

                var stats = active.GetIPStatistics();
                var now = clock.Elapsed.TotalSeconds;
                if (active.Id == lastAdapter && now > lastNetworkTime
                    && stats.BytesSent >= lastSent && stats.BytesReceived >= lastReceived)
                {
                    result.Send = 8 * (stats.BytesSent - lastSent) / (now - lastNetworkTime);
                    result.Receive = 8 * (stats.BytesReceived - lastReceived) / (now - lastNetworkTime);
                }
                lastAdapter = active.Id;
                lastNetworkTime = now;
                lastSent = stats.BytesSent;
                lastReceived = stats.BytesReceived;
            }
            catch (NetworkInformationException)
            {
                lastAdapter = null;
            }
        }

        int? WifiQuality(string id)
        {
            Guid guid;
            if (!Guid.TryParse(id, out guid)) return null;
            uint version;
            if (wlan == IntPtr.Zero && WlanOpenHandle(2, IntPtr.Zero, out version, out wlan) != 0)
                return null;
            uint size;
            IntPtr data;
            // The realtime connection quality query does not request SSID or location.
            const int RealtimeConnectionQuality = 19;
            if (WlanQueryInterface(wlan, ref guid, RealtimeConnectionQuality, IntPtr.Zero, out size,
                out data, IntPtr.Zero) != 0) return null;
            try { return size >= 8 ? (int?)Marshal.ReadInt32(data, 4) : null; }
            finally { WlanFreeMemory(data); }
        }

        public void Dispose()
        {
            counters.Dispose();
            if (wlan != IntPtr.Zero) WlanCloseHandle(wlan, IntPtr.Zero);
            if (nvmlInitialized) nvmlShutdown();
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MemoryStatus
        {
            public uint Length, Load;
            public ulong Total, Available, PageTotal, PageAvailable, VirtualTotal, VirtualAvailable, Extended;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct GpuUtilization { public uint Gpu, Memory; }
        [StructLayout(LayoutKind.Sequential)]
        struct GpuMemory { public ulong Total, Free, Used; }

        [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
        [DllImport("wlanapi.dll")] static extern int WlanOpenHandle(uint version, IntPtr reserved, out uint negotiated, out IntPtr handle);
        [DllImport("wlanapi.dll")] static extern int WlanCloseHandle(IntPtr handle, IntPtr reserved);
        [DllImport("wlanapi.dll")] static extern int WlanQueryInterface(IntPtr handle, ref Guid guid, int opcode,
            IntPtr reserved, out uint size, out IntPtr data, IntPtr valueType);
        [DllImport("wlanapi.dll")] static extern void WlanFreeMemory(IntPtr memory);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlInit_v2();
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlShutdown();
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetUtilizationRates(IntPtr dev, out GpuUtilization utilization);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetTemperature(IntPtr dev, uint kind, out uint temperature);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetMemoryInfo(IntPtr dev, out GpuMemory memory);
    }

    sealed class Counters : IDisposable
    {
        IntPtr query;
        public Counters() { PdhOpenQueryW(null, IntPtr.Zero, out query); }

        public IntPtr Add(string path)
        {
            IntPtr counter;
            return query != IntPtr.Zero && PdhAddEnglishCounterW(query, path, IntPtr.Zero, out counter) == 0
                ? counter : IntPtr.Zero;
        }

        public void Collect() { if (query != IntPtr.Zero) PdhCollectQueryData(query); }

        public double? Value(IntPtr counter)
        {
            CounterValue value;
            if (counter == IntPtr.Zero || PdhGetFormattedCounterValue(counter, 0x8200, IntPtr.Zero, out value) != 0
                || value.Status > 1 || Double.IsNaN(value.Data) || Double.IsInfinity(value.Data))
                return null;
            return value.Data;
        }

        public void Dispose() { if (query != IntPtr.Zero) PdhCloseQuery(query); }

        [StructLayout(LayoutKind.Explicit)]
        struct CounterValue
        {
            [FieldOffset(0)] public uint Status;
            [FieldOffset(8)] public double Data;
        }

        [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int PdhOpenQueryW(string source, IntPtr data, out IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int PdhAddEnglishCounterW(IntPtr query, string path, IntPtr data, out IntPtr counter);
        [DllImport("pdh.dll")] static extern int PdhCollectQueryData(IntPtr query);
        [DllImport("pdh.dll")] static extern int PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out CounterValue value);
        [DllImport("pdh.dll")] static extern int PdhCloseQuery(IntPtr query);
    }

    sealed class Adapter
    {
        public uint HighLuid, LowLuid;
        public ulong Dedicated, Shared;

        public static Adapter FindNvidia()
        {
            var factoryId = new Guid("7b7166ec-21c7-44ae-b21a-c9ae321ae369");
            IntPtr factory;
            if (CreateDXGIFactory(ref factoryId, out factory) != 0) return null;
            try
            {
                // IDXGIFactory::EnumAdapters and IDXGIAdapter::GetDesc vtable slots.
                var enumerate = (EnumAdapters)Method(factory, 7, typeof(EnumAdapters));
                for (uint index = 0; ; index++)
                {
                    IntPtr adapter;
                    if (enumerate(factory, index, out adapter) != 0) return null;
                    try
                    {
                        Description description;
                        var describe = (GetDescription)Method(adapter, 8, typeof(GetDescription));
                        if (describe(adapter, out description) == 0 && description.Vendor == 0x10de)
                            return new Adapter {
                                HighLuid = description.HighLuid, LowLuid = description.LowLuid,
                                Dedicated = description.Video.ToUInt64() + description.System.ToUInt64(),
                                Shared = description.Shared.ToUInt64()
                            };
                    }
                    finally { Marshal.Release(adapter); }
                }
            }
            finally { Marshal.Release(factory); }
        }

        static Delegate Method(IntPtr instance, int slot, Type type)
        {
            return Marshal.GetDelegateForFunctionPointer(
                Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size), type);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct Description
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Name;
            public uint Vendor, Device, Subsystem, Revision;
            public UIntPtr Video, System, Shared;
            public uint LowLuid, HighLuid;
        }

        [DllImport("dxgi.dll")] static extern int CreateDXGIFactory(ref Guid riid, out IntPtr factory);
        delegate int EnumAdapters(IntPtr self, uint index, out IntPtr adapter);
        delegate int GetDescription(IntPtr self, out Description description);
    }
}
