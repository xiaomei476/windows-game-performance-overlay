using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;

namespace GameOverlay
{
    sealed class FrameStats
    {
        public double? Fps, Low;
        public int Count;
        public string ProcessName;
        public bool Desktop;
    }

    sealed class FrameCapture : IDisposable
    {
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly object stateLock = new object();
        readonly Dictionary<string, FrameHistory> chains = new Dictionary<string, FrameHistory>();
        readonly string session = "GameOverlay-" + Guid.NewGuid().ToString("N");
        readonly string executable;
        readonly Process process;
        readonly int testProcessId;
        int pidColumn = -1, chainColumn = -1, frameColumn = -1, timeColumn = -1, nameColumn = -1;
        int targetPid;
        double targetSince;
        double lastPrune;
        string error;

        public FrameCapture(int testProcessId)
        {
            this.testProcessId = testProcessId;
            executable = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PresentMon-2.6.0-x64.exe");
            if (!File.Exists(executable))
            {
                error = "缺少同目录的 PresentMon";
                return;
            }
            var startInfo = Command("--output_stdout --no_console_stats --v1_metrics "
                + "--no_track_display --no_track_gpu --no_track_input --session_name " + session);
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;
            if (testProcessId > 0)
                startInfo.Arguments += " --process_id " + testProcessId.ToString(CultureInfo.InvariantCulture);
            process = new Process { StartInfo = startInfo };
            process.OutputDataReceived += (sender, evt) => ReadLine(evt.Data);
            process.ErrorDataReceived += (sender, evt) =>
            {
                if (!String.IsNullOrWhiteSpace(evt.Data) && evt.Data.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0)
                    lock (stateLock) error = evt.Data.Trim();
            };
            try
            {
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }
            catch (Win32Exception ex)
            {
                error = "启动采集失败 (" + ex.NativeErrorCode + ")";
                process.Dispose();
                process = null;
            }
        }

        ProcessStartInfo Command(string arguments)
        {
            return new ProcessStartInfo(executable, arguments) {
                WorkingDirectory = Path.GetDirectoryName(executable),
                UseShellExecute = false,
                CreateNoWindow = true
            };
        }

        public string Status
        {
            get
            {
                lock (stateLock)
                {
                    if (error != null) return error;
                    if (process == null) return "帧采集已停止";
                    return process.HasExited ? "帧采集已停止 (" + process.ExitCode + ")" : "帧采集运行中";
                }
            }
        }

        public bool Running { get { return process != null && !process.HasExited; } }

        public void Track(int pid)
        {
            if (testProcessId > 0) pid = testProcessId;
            lock (stateLock)
            {
                if (pid == targetPid) return;
                targetPid = pid;
                targetSince = clock.Elapsed.TotalSeconds;
                chains.Clear();
            }
        }

        void ReadLine(string line)
        {
            if (String.IsNullOrEmpty(line)) return;
            if (line.StartsWith("Application,", StringComparison.Ordinal))
            {
                var header = line.Split(',');
                pidColumn = Array.IndexOf(header, "ProcessID");
                chainColumn = Array.IndexOf(header, "SwapChainAddress");
                frameColumn = Array.FindIndex(header,
                    field => String.Equals(field, "MsBetweenPresents", StringComparison.OrdinalIgnoreCase));
                timeColumn = Array.IndexOf(header, "TimeInSeconds");
                nameColumn = Array.IndexOf(header, "Application");
                return;
            }

            if (pidColumn < 0 || chainColumn < 0 || frameColumn < 0 || timeColumn < 0 || nameColumn < 0) return;
            int pid;
            var columns = line.Split(',');
            if (columns.Length <= Math.Max(timeColumn, frameColumn) || !Int32.TryParse(columns[pidColumn], out pid))
                return;

            lock (stateLock)
            {
                if (pid != targetPid || pid == 0) return;
                double ms, presentTime;
                if (!Double.TryParse(columns[frameColumn], NumberStyles.Float, CultureInfo.InvariantCulture, out ms)
                    || !Double.TryParse(columns[timeColumn], NumberStyles.Float, CultureInfo.InvariantCulture, out presentTime)
                    || ms <= 0 || ms > 2000 || Double.IsNaN(ms)) return;

                string key = columns[chainColumn];
                double now = clock.Elapsed.TotalSeconds;
                if (now - lastPrune >= 2)
                {
                    foreach (string expired in chains.Where(entry => now - entry.Value.LastArrival > 2.5)
                        .Select(entry => entry.Key).ToArray())
                        chains.Remove(expired);
                    lastPrune = now;
                }
                FrameHistory chain;
                if (!chains.TryGetValue(key, out chain))
                {
                    if (chains.Count >= 64) return;
                    chain = new FrameHistory(columns[nameColumn].Trim('"'));
                    chains.Add(key, chain);
                }
                chain.Add(presentTime, ms, now);
            }
        }

        public FrameStats Snapshot()
        {
            lock (stateLock)
            {
                double now = clock.Elapsed.TotalSeconds;
                if (!Running || now - targetSince < 0.6) return new FrameStats();

                var chain = chains.Values.Where(item => now - item.LastArrival < 2)
                    .OrderByDescending(item => item.RecentCount).FirstOrDefault();
                return chain == null ? new FrameStats() : chain.Snapshot(now);
            }
        }

        public static double? LowFps(double[] milliseconds)
        {
            if (milliseconds.Length < 100) return null;
            Array.Sort(milliseconds);
            int count = (int)Math.Ceiling(milliseconds.Length / 100.0);
            double sum = 0;
            for (int i = milliseconds.Length - count; i < milliseconds.Length; i++) sum += milliseconds[i];
            return 1000 * count / sum;
        }

        public void Dispose()
        {
            if (process == null) return;
            try
            {
                if (!process.HasExited)
                {
                    using (var stop = Process.Start(Command("--session_name " + session + " --terminate_existing_session")))
                    {
                        if (!stop.WaitForExit(1500)) stop.Kill();
                    }
                    if (!process.WaitForExit(1500)) process.Kill();
                }
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            finally { process.Dispose(); }
        }

    }

    sealed class FrameHistory
    {
        const double LowWindowSeconds = 10;
        readonly string name;
        readonly Queue<Frame> recent = new Queue<Frame>();
        readonly Queue<Frame> history = new Queue<Frame>();
        double lastPresent;

        public double LastArrival { get; private set; }
        public int RecentCount { get { return recent.Count; } }

        public FrameHistory(string name) { this.name = name; }

        public void Clear()
        {
            recent.Clear();
            history.Clear();
        }

        public void Add(double time, double ms, double now)
        {
            if (now - LastArrival > 2 || time < lastPresent) Clear();
            LastArrival = now;
            lastPresent = time;
            var frame = new Frame { Time = time, Ms = ms };
            recent.Enqueue(frame);
            history.Enqueue(frame);
            while (time - recent.Peek().Time > 1) recent.Dequeue();
            while (time - history.Peek().Time > LowWindowSeconds) history.Dequeue();
        }

        public FrameStats Snapshot(double now)
        {
            if (now - LastArrival >= 2 || recent.Count < 2) return new FrameStats();
            double fps = 1000.0 * recent.Count / recent.Sum(frame => frame.Ms);
            double? low = FrameCapture.LowFps(history.Select(frame => frame.Ms).ToArray());
            return new FrameStats { Fps = fps, Low = low, Count = history.Count, ProcessName = name };
        }

        struct Frame
        {
            public double Time, Ms;
        }
    }
}
