// Turns the numbers into plain words, and remembers slowdowns so you can look back at them.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace HardwareManager
{
    enum Level { Good, Warn, Bad }

    class Verdict
    {
        public Level Level;
        public string Code, Title, Detail;
    }

    static class Names
    {
        static readonly Dictionary<string, string> Known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            { "chrome", "Google Chrome" }, { "msedge", "Microsoft Edge" }, { "firefox", "Firefox" },
            { "Code", "VS Code" }, { "vmmemWSL", "Linux (WSL / Docker)" }, { "vmmem", "Virtual machine" },
            { "Memory Compression", "Windows compressed memory" }, { "MsMpEng", "Windows antivirus (Defender)" },
            { "svchost", "Windows services" }, { "dwm", "Windows desktop drawing" }, { "explorer", "Windows Explorer" },
            { "System", "Windows system" }, { "msedgewebview2", "Web views inside other apps" },
            { "SearchIndexer", "Windows search indexing" }, { "TiWorker", "Windows Update (installing)" } };
        static readonly Dictionary<string, string> cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static string Of(AppInfo a)
        {
            string n;
            if (Known.TryGetValue(a.Key, out n) || cache.TryGetValue(a.Key, out n)) return n;
            n = a.Key;
            try
            {
                using (var p = Process.GetProcessById(a.Pids[0]))
                {
                    var d = p.MainModule.FileVersionInfo.FileDescription;
                    if (!string.IsNullOrWhiteSpace(d)) n = d.Trim();
                }
            }
            catch { }   // protected processes don't let us look; the exe name is fine
            cache[a.Key] = n;
            return n;
        }

        public static string Size(long bytes)
        {
            double mb = bytes / 1048576.0;
            return mb >= 1024 ? (mb / 1024).ToString("0.0") + " GB" : mb.ToString("0") + " MB";
        }

        public static string Rate(double bytesPerSec)
        {
            double mb = bytesPerSec / 1048576.0;
            return mb >= 0.1 ? mb.ToString("0.0") + " MB/s" : (bytesPerSec / 1024).ToString("0") + " KB/s";
        }
    }

    static class Doctor
    {
        static AppInfo Top(Sample s, Func<AppInfo, double> by) { return s.Apps.OrderByDescending(by).FirstOrDefault(); }

        public static Verdict Check(Sample s)
        {
            var cpu = Top(s, a => a.Cpu);
            var mem = Top(s, a => a.Memory);
            var io = Top(s, a => a.DiskPerSec);
            string cpuText = cpu == null ? "" : Names.Of(cpu) + " is using the most (" + cpu.Cpu.ToString("0") + "%). ";
            string memText = mem == null ? "" : Names.Of(mem) + " is the biggest (" + Names.Size(mem.Memory) + "). ";

            if (s.MemPercent >= 90)
                return V(Level.Bad, "memory", "Memory is almost full", memText + "Windows is shuffling data to disk, which causes stutter. Close something big.");
            if (s.Cpu >= 85)
                return V(Level.Bad, "cpu", "Processor is maxed out", cpuText + "Pick it below and press Calm down.");
            if (s.CpuSpeed >= 0 && s.CpuSpeed < 75 && s.Cpu >= 50)
                return V(Level.Bad, "throttle", "Processor is being held back",
                    "It is busy but running at " + s.CpuSpeed.ToString("0") + "% of normal speed. Usually heat or power saving: check vents and your G-Helper / Armoury Crate mode.");
            if (s.GpuTemp >= 86)
                return V(Level.Bad, "heat", "Graphics card is very hot", s.GpuTemp + " °C. Lift the back of the laptop, clear the vents, or use a stronger fan mode.");
            if (s.Disk >= 90)
                return V(Level.Warn, "disk", "Disk is flat out", (io == null ? "" : Names.Of(io) + " is moving the most data (" + Names.Rate(io.DiskPerSec) + "). ") + "Apps will open slowly until it finishes.");
            if (s.MemPercent >= 80)
                return V(Level.Warn, "memory-tight", "Memory is getting tight", memText + "Closing it or some browser tabs gives you headroom.");
            if (s.DiskFreePercent < 10)
                return V(Level.Warn, "space", "Drive is nearly full", "Only " + s.DiskFreeGB.ToString("0") + " GB free. Windows slows down with little free space.");
            if (s.OnBattery)
                return V(Level.Warn, "battery", "Running on battery", "The laptop lowers its speed to save power. Plug in if it feels sluggish.");
            return V(Level.Good, "ok", "Looks fine right now", "If it lags, press Ctrl+Alt+L and I'll save what was happening.");
        }

        static Verdict V(Level l, string code, string title, string detail)
        {
            return new Verdict { Level = l, Code = code, Title = title, Detail = detail };
        }
    }

    // A small text file of past slowdowns, kept next to the app.
    class Journal
    {
        public readonly string Path;
        string lastCode = "";
        int streak;
        readonly Dictionary<string, DateTime> lastSaved = new Dictionary<string, DateTime>();

        public Journal()
        {
            Path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "slowdowns.txt");
        }

        // Saves a problem only if it lasts two readings, and at most once every 5 minutes per kind.
        public bool Watch(Sample s, Verdict v)
        {
            bool real = v.Level == Level.Bad || v.Code == "disk";
            streak = real && v.Code == lastCode ? streak + 1 : 1;
            lastCode = v.Code;
            if (!real || streak != 2) return false;
            DateTime t;
            if (lastSaved.TryGetValue(v.Code, out t) && s.Time - t < TimeSpan.FromMinutes(5)) return false;
            lastSaved[v.Code] = s.Time;
            Save(s, v.Title);
            return true;
        }

        public void Save(Sample s, string title)
        {
            var lines = new List<string>();
            lines.Add(s.Time.ToString("ddd d MMM, h:mm:ss tt") + "  -  " + title);
            lines.Add(string.Format("   Processor {0:0}%   Memory {1:0}%{2}{3}{4}", s.Cpu, s.MemPercent,
                s.Disk >= 0 ? "   Disk " + s.Disk.ToString("0") + "%" : "",
                s.CpuSpeed >= 0 ? "   Speed " + s.CpuSpeed.ToString("0") + "%" : "",
                s.OnBattery ? "   On battery" : ""));
            lines.Add("   Busiest:  " + string.Join(", ", s.Apps.OrderByDescending(a => a.Cpu).Take(3).Select(a => Names.Of(a) + " " + a.Cpu.ToString("0") + "%").ToArray()));
            lines.Add("   Biggest:  " + string.Join(", ", s.Apps.OrderByDescending(a => a.Memory).Take(3).Select(a => Names.Of(a) + " " + Names.Size(a.Memory)).ToArray()));
            lines.Add("");
            try
            {
                if (File.Exists(Path) && new FileInfo(Path).Length > 200 * 1024)
                {
                    var old = File.ReadAllLines(Path);
                    File.WriteAllLines(Path, old.Skip(old.Length / 2).ToArray());
                }
                File.AppendAllLines(Path, lines);
            }
            catch { }
        }
    }
}
