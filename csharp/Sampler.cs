// Reads system and per-app usage. Built to be cheap: one kernel call returns every process.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace HardwareManager
{
    class AppInfo
    {
        public string Key;               // exe name without ".exe"
        public List<int> Pids = new List<int>();
        public double Cpu;               // % of the whole processor
        public long Memory;              // private working set, bytes (what Task Manager shows)
        public double DiskPerSec;        // bytes/s read+written (includes network and device I/O)
        public bool IsWindows;           // runs in session 0 or is a core Windows process
    }

    class Sample
    {
        public DateTime Time;
        public double Cpu, MemPercent, MemUsedGB, MemTotalGB;
        public double Disk = -1, CpuSpeed = -1;      // -1 = not available
        public int Gpu = -1, GpuTemp = -1;
        public double DiskFreePercent = 100, DiskFreeGB;
        public bool OnBattery;
        public List<AppInfo> Apps = new List<AppInfo>();
    }

    class Sampler
    {
        [DllImport("ntdll.dll")]
        static extern int NtQuerySystemInformation(int cls, IntPtr buf, int len, out int needed);
        [DllImport("kernel32.dll")]
        static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [StructLayout(LayoutKind.Sequential)]
        class MEMORYSTATUSEX
        {
            public uint dwLength = 64; public uint dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }
        [DllImport("kernel32.dll")]
        static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX m);

        static readonly HashSet<string> Core = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "System", "Registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "svchost",
            "fontdrvhost", "dwm", "explorer", "sihost", "Memory Compression", "Secure System", "MsMpEng",
            "vmmem", "vmmemWSL", "conhost", "ctfmon", "taskhostw", "ShellExperienceHost", "StartMenuExperienceHost" };

        struct Prev { public long Created, CpuTicks, Io; }
        Dictionary<int, Prev> prev = new Dictionary<int, Prev>();
        long prevIdle, prevKernel, prevUser;
        readonly Stopwatch clock = new Stopwatch();
        IntPtr buffer = IntPtr.Zero;
        int bufferSize = 512 * 1024;
        readonly int cores = Environment.ProcessorCount;

        PerformanceCounter diskIdle, cpuPerf;
        volatile bool countersReady;

        public Sampler()
        {
            // Performance counters are slow to open the first time, so do it off the UI thread.
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { diskIdle = new PerformanceCounter("PhysicalDisk", "% Idle Time", "_Total"); diskIdle.NextValue(); }
                catch { diskIdle = null; }
                try { cpuPerf = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total"); cpuPerf.NextValue(); }
                catch { cpuPerf = null; }
                countersReady = true;
            });
        }

        public Sample Take(bool readGpu)
        {
            var s = new Sample { Time = DateTime.Now };
            double elapsed = clock.IsRunning ? clock.Elapsed.TotalSeconds : 0;
            clock.Restart();

            long idle, kernel, user;
            GetSystemTimes(out idle, out kernel, out user);
            long total = (kernel - prevKernel) + (user - prevUser);   // kernel time includes idle
            if (prevKernel != 0 && total > 0) s.Cpu = Clamp(100.0 * (total - (idle - prevIdle)) / total);
            prevIdle = idle; prevKernel = kernel; prevUser = user;

            var m = new MEMORYSTATUSEX();
            GlobalMemoryStatusEx(m);
            s.MemTotalGB = m.ullTotalPhys / 1073741824.0;
            s.MemUsedGB = (m.ullTotalPhys - m.ullAvailPhys) / 1073741824.0;
            s.MemPercent = m.dwMemoryLoad;

            if (countersReady)
            {
                try { if (diskIdle != null) s.Disk = Clamp(100 - diskIdle.NextValue()); } catch { }
                try { if (cpuPerf != null) s.CpuSpeed = cpuPerf.NextValue(); } catch { }
            }

            try
            {
                var d = new System.IO.DriveInfo(Environment.GetEnvironmentVariable("SystemDrive") + "\\");
                s.DiskFreePercent = 100.0 * d.AvailableFreeSpace / d.TotalSize;
                s.DiskFreeGB = d.AvailableFreeSpace / 1073741824.0;
            }
            catch { }

            s.OnBattery = System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Offline;

            // Asking the NVIDIA card anything can wake it up, so only when asked and plugged in.
            if (readGpu && !s.OnBattery) Gpu.Read(out s.Gpu, out s.GpuTemp);
            else Gpu.Release();

            ReadProcesses(s, elapsed);
            return s;
        }

        static double Clamp(double v) { return v < 0 ? 0 : v > 100 ? 100 : v; }

        void ReadProcesses(Sample s, double elapsed)
        {
            if (buffer == IntPtr.Zero) buffer = Marshal.AllocHGlobal(bufferSize);
            int needed, status;
            while ((status = NtQuerySystemInformation(5, buffer, bufferSize, out needed)) == unchecked((int)0xC0000004))
            {
                bufferSize = needed + 64 * 1024;
                Marshal.FreeHGlobal(buffer);
                buffer = Marshal.AllocHGlobal(bufferSize);
            }
            if (status != 0) return;

            var apps = new Dictionary<string, AppInfo>(StringComparer.OrdinalIgnoreCase);
            var now = new Dictionary<int, Prev>();
            long offset = 0;
            while (true)
            {
                IntPtr p = new IntPtr(buffer.ToInt64() + offset);
                int next = Marshal.ReadInt32(p, 0);
                int pid = (int)Marshal.ReadInt64(p, 80);
                if (pid != 0)   // skip the "System Idle Process"
                {
                    int nameBytes = (ushort)Marshal.ReadInt16(p, 56);
                    IntPtr namePtr = Marshal.ReadIntPtr(p, 64);
                    string name = namePtr == IntPtr.Zero ? "System" : Marshal.PtrToStringUni(namePtr, nameBytes / 2);
                    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);

                    var cur = new Prev
                    {
                        Created = Marshal.ReadInt64(p, 32),
                        CpuTicks = Marshal.ReadInt64(p, 40) + Marshal.ReadInt64(p, 48),
                        Io = Marshal.ReadInt64(p, 232) + Marshal.ReadInt64(p, 240)
                    };
                    now[pid] = cur;

                    AppInfo a;
                    if (!apps.TryGetValue(name, out a)) apps[name] = a = new AppInfo { Key = name, IsWindows = Core.Contains(name) };
                    a.Pids.Add(pid);
                    a.Memory += Marshal.ReadInt64(p, 8);
                    if (Marshal.ReadInt32(p, 100) == 0) a.IsWindows = true;

                    Prev old;
                    if (elapsed > 0 && prev.TryGetValue(pid, out old) && old.Created == cur.Created)
                    {
                        a.Cpu += Clamp((cur.CpuTicks - old.CpuTicks) / (elapsed * 1e7 * cores) * 100);
                        a.DiskPerSec += Math.Max(0, cur.Io - old.Io) / elapsed;
                    }
                }
                if (next == 0) break;
                offset += next;
            }
            prev = now;
            s.Apps.AddRange(apps.Values);
        }
    }

    // NVIDIA's own library, already installed with the driver. Much lighter than running nvidia-smi.
    static class Gpu
    {
        [StructLayout(LayoutKind.Sequential)] struct Util { public uint gpu, memory; }
        [DllImport("nvml.dll")] static extern int nvmlInit_v2();
        [DllImport("nvml.dll")] static extern int nvmlShutdown();
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetHandleByIndex_v2(uint i, out IntPtr dev);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetUtilizationRates(IntPtr dev, out Util u);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetTemperature(IntPtr dev, int sensor, out uint temp);
        static bool open, missing;
        static IntPtr device;

        public static void Read(out int load, out int temp)
        {
            load = -1; temp = -1;
            if (missing) return;
            try
            {
                if (!open)
                {
                    if (nvmlInit_v2() != 0) return;
                    open = true;
                    if (nvmlDeviceGetHandleByIndex_v2(0, out device) != 0) return;
                }
                Util u; uint t;
                if (nvmlDeviceGetUtilizationRates(device, out u) == 0) load = (int)u.gpu;
                if (nvmlDeviceGetTemperature(device, 0, out t) == 0) temp = (int)t;
            }
            catch (DllNotFoundException) { missing = true; }
            catch (EntryPointNotFoundException) { missing = true; }
        }

        public static void Release()
        {
            if (!open) return;
            open = false;
            try { nvmlShutdown(); } catch { }
        }
    }
}
