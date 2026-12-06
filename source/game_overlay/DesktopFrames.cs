using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace GameOverlay
{
    // The DWM scheduler publishes one SCHEDULE_PRESENT/Stop event per composition pass.
    sealed class DesktopFrameCapture : IDisposable
    {
        const ushort PresentComplete = 16;
        const ulong SchedulingKeyword = 0x80;
        const uint TraceRealTime = 0x100;
        const uint WnodeTracedGuid = 0x20000;
        const uint ReadRawTimestamp = 0x1000;
        const uint ReadEventRecord = 0x10000000;
        const uint StopTrace = 1;
        const uint EnableProvider = 1;
        const uint EventIdFilter = 0x80000200;
        const uint SessionAlreadyExists = 183;
        const int WatchdogInterval = 2000;
        static readonly Guid DwmProvider = new Guid("9e9bba3c-2e38-40cb-99f4-9e8281425164");
        readonly string name = "OverlayDesktop-" + Guid.NewGuid().ToString("N");
        readonly object gate = new object();
        readonly FrameHistory frames = new FrameHistory("桌面合成");
        readonly EventCallback callback;
        readonly int sessionId;
        uint compositorPid;
        ulong session;
        ulong handle = UInt64.MaxValue;
        long lastTimestamp;
        Thread consumer;
        Timer watchdog;
        int watching;
        bool disposed;
        volatile bool broken;

        public uint Error { get; private set; }

        // True while the desktop capture is unusable, for example after the compositor was recycled.
        public bool Broken { get { return broken; } }

        public DesktopFrameCapture()
        {
            using (var current = Process.GetCurrentProcess()) sessionId = current.SessionId;
            callback = OnEvent;
            compositorPid = FindCompositor();
            Error = StartSession();
            if (Error != 0)
            {
                StopSession();
                return;
            }
            StartConsumer();
            watchdog = new Timer(Watch, null, WatchdogInterval, WatchdogInterval);
        }

        uint StartSession()
        {
            if (compositorPid == 0) return 1168; // ERROR_NOT_FOUND
            IntPtr properties = CreateProperties();
            try
            {
                uint status = StartTraceW(out session, name, properties);
                if (status == SessionAlreadyExists)
                {
                    // A previous session with the same name is still shutting down.
                    ControlTraceW(0, name, properties, StopTrace);
                    session = 0;
                    status = StartTraceW(out session, name, properties);
                }
                if (status != 0) { session = 0; return status; }
            }
            finally { Marshal.FreeHGlobal(properties); }

            uint enabled = EnablePresentEvents();
            if (enabled != 0) return enabled;

            IntPtr loggerName = Marshal.StringToHGlobalUni(name);
            try
            {
                var input = new TraceLogfile {
                    LoggerName = loggerName, Mode = TraceRealTime | ReadRawTimestamp | ReadEventRecord,
                    EventRecordCallback = Marshal.GetFunctionPointerForDelegate(callback)
                };
                handle = OpenTraceW(ref input);
                return handle == UInt64.MaxValue ? (uint)Marshal.GetLastWin32Error() : 0;
            }
            finally { Marshal.FreeHGlobal(loggerName); }
        }

        uint EnablePresentEvents()
        {
            // EVENT_FILTER_EVENT_ID: include flag, reserved byte, event count, event IDs.
            byte[] ids = { 1, 0, 1, 0, (byte)PresentComplete, 0 };
            var pinned = GCHandle.Alloc(ids, GCHandleType.Pinned);
            IntPtr filter = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(FilterDescriptor)));
            try
            {
                Marshal.StructureToPtr(new FilterDescriptor {
                    Data = pinned.AddrOfPinnedObject(), Size = (uint)ids.Length, Type = EventIdFilter
                }, filter, false);
                var parameters = new EnableParameters { Version = 2, Filter = filter, Count = 1 };
                var provider = DwmProvider;
                return EnableTraceEx2(session, ref provider, EnableProvider, 5, SchedulingKeyword, 0, 0, ref parameters);
            }
            finally
            {
                Marshal.FreeHGlobal(filter);
                pinned.Free();
            }
        }

        void StartConsumer()
        {
            consumer = new Thread(() => ProcessTrace(new[] { handle }, 1, IntPtr.Zero, IntPtr.Zero));
            consumer.IsBackground = true;
            consumer.Name = "Desktop frame capture";
            consumer.Start();
        }

        void OnEvent(ref EventHeader evt)
        {
            if (evt.Provider != DwmProvider || evt.Id != PresentComplete) return;
            double now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
            lock (gate)
            {
                if (evt.ProcessId != compositorPid) return;
                long previous = lastTimestamp;
                if (evt.Timestamp <= previous) return;
                lastTimestamp = evt.Timestamp;
                if (previous == 0) return;

                double time = evt.Timestamp / (double)Stopwatch.Frequency;
                double ms = (evt.Timestamp - previous) * (1000.0 / Stopwatch.Frequency);
                if (ms > 2000)
                {
                    frames.Clear();
                    return;
                }
                frames.Add(time, ms, now);
                broken = false;
            }
        }

        public FrameStats Snapshot()
        {
            lock (gate)
            {
                double now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
                var result = frames.Snapshot(now);
                result.Desktop = true;
                return result;
            }
        }

        // dwm.exe is recycled whenever the display stack resets. The cached compositor id then
        // never matches the events again, so the desktop frame rate silently stops updating.
        void Watch(object unused)
        {
            if (Interlocked.Exchange(ref watching, 1) != 0) return;
            try
            {
                uint cached;
                bool live;
                lock (gate)
                {
                    if (disposed) return;
                    cached = compositorPid;
                    live = consumer != null && consumer.IsAlive;
                }
                if (live && IsCompositorAlive(cached)) return;

                uint fresh = FindCompositor();
                lock (gate)
                {
                    if (disposed) return;
                    if (fresh != 0 && fresh != cached) compositorPid = fresh;
                    frames.Clear();
                    lastTimestamp = 0;
                    broken = true;
                }
                RestartSession();
            }
            finally { Volatile.Write(ref watching, 0); }
        }

        void RestartSession()
        {
            Thread old;
            lock (gate)
            {
                if (disposed) return;
                StopSession();
                old = consumer;
                consumer = null;
            }
            if (old != null && old.IsAlive) old.Join(1000);
            lock (gate)
            {
                if (disposed) return;
                if (handle != UInt64.MaxValue) { CloseTrace(handle); handle = UInt64.MaxValue; }
                Error = StartSession();
                if (Error != 0) { StopSession(); return; }
                StartConsumer();
            }
        }

        uint FindCompositor()
        {
            try
            {
                foreach (var process in Process.GetProcessesByName("dwm"))
                {
                    using (process)
                    {
                        try { if (process.SessionId == sessionId) return (uint)process.Id; }
                        catch (InvalidOperationException) { }
                    }
                }
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            return 0;
        }

        static bool IsCompositorAlive(uint pid)
        {
            if (pid == 0) return false;
            try
            {
                using (var process = Process.GetProcessById((int)pid))
                {
                    if (process.HasExited) return false;
                    return String.Equals(process.ProcessName, "dwm", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch (Win32Exception) { return false; }
        }

        // Test hook: pretends the compositor was recycled so the watchdog has to rebind.
        internal void SimulateCompositorLoss()
        {
            lock (gate)
            {
                if (disposed) return;
                compositorPid = uint.MaxValue;
                frames.Clear();
                lastTimestamp = 0;
                broken = true;
            }
        }

        void StopSession()
        {
            if (session == 0) return;
            IntPtr properties = CreateProperties();
            try { ControlTraceW(session, name, properties, StopTrace); }
            finally { Marshal.FreeHGlobal(properties); }
            session = 0;
        }

        public void Dispose()
        {
            Timer timer;
            Thread worker;
            ulong trace;
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                timer = watchdog;
                watchdog = null;
                StopSession();
                trace = handle;
                handle = UInt64.MaxValue;
                worker = consumer;
                consumer = null;
            }
            if (timer != null) timer.Dispose();
            if (trace != UInt64.MaxValue) CloseTrace(trace);
            if (worker != null && worker.IsAlive) worker.Join(2000);
            GC.KeepAlive(callback);
        }

        IntPtr CreateProperties()
        {
            int size = Marshal.SizeOf(typeof(TraceProperties));
            int length = size + (name.Length + 1) * sizeof(char);
            var pointer = Marshal.AllocHGlobal(length);
            Marshal.Copy(new byte[length], 0, pointer, length);
            var properties = new TraceProperties {
                BlockSize = (uint)length, ClockType = 1, Flags = WnodeTracedGuid,
                BufferSizeKB = 4, Mode = TraceRealTime, FlushTimerSeconds = 1, LoggerNameOffset = (uint)size
            };
            Marshal.StructureToPtr(properties, pointer, false);
            return pointer;
        }

        // x64 layouts from evntrace.h. Fields not used by the consumer are reserved here.
        [StructLayout(LayoutKind.Explicit, Size = 120)]
        struct TraceProperties
        {
            [FieldOffset(0)] public uint BlockSize;
            [FieldOffset(40)] public uint ClockType;
            [FieldOffset(44)] public uint Flags;
            [FieldOffset(48)] public uint BufferSizeKB;
            [FieldOffset(64)] public uint Mode;
            [FieldOffset(68)] public uint FlushTimerSeconds;
            [FieldOffset(116)] public uint LoggerNameOffset;
        }

        [StructLayout(LayoutKind.Explicit, Size = 448)]
        struct TraceLogfile
        {
            [FieldOffset(8)] public IntPtr LoggerName;
            [FieldOffset(28)] public uint Mode;
            [FieldOffset(424)] public IntPtr EventRecordCallback;
        }

        [StructLayout(LayoutKind.Explicit, Size = 80)]
        struct EventHeader
        {
            [FieldOffset(12)] public uint ProcessId;
            [FieldOffset(16)] public long Timestamp;
            [FieldOffset(24)] public Guid Provider;
            [FieldOffset(40)] public ushort Id;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct FilterDescriptor
        {
            public IntPtr Data;
            public uint Size, Type;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct EnableParameters
        {
            public uint Version, Property, Flags;
            public Guid Source;
            public IntPtr Filter;
            public uint Count;
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        delegate void EventCallback([In] ref EventHeader evt);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern uint StartTraceW(out ulong handle, string name, IntPtr properties);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern uint ControlTraceW(ulong handle, string name, IntPtr properties, uint code);
        [DllImport("advapi32.dll")]
        static extern uint EnableTraceEx2(ulong handle, ref Guid provider, uint code, byte level,
            ulong anyKeyword, ulong allKeywords, uint timeout, ref EnableParameters parameters);
        [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
        static extern ulong OpenTraceW(ref TraceLogfile input);
        [DllImport("advapi32.dll")]
        static extern uint ProcessTrace(ulong[] handles, uint count, IntPtr start, IntPtr end);
        [DllImport("advapi32.dll")]
        static extern uint CloseTrace(ulong handle);
    }
}
