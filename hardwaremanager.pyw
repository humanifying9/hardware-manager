"""Hardware Manager: a small tray app that shows why the laptop is slow. Styled after G-Helper."""
import ctypes as C
import os
import shutil
import subprocess
import sys
import time
import tkinter as tk
import winreg
from tkinter import messagebox

import winapi as win

HERE = os.path.dirname(os.path.abspath(__file__))
JOURNAL = os.path.join(HERE, "slowdowns.txt")
RUN_KEY = r"Software\Microsoft\Windows\CurrentVersion\Run"

BACK, CARD, HOVER, TEXT, DIM = "#1c1c1c", "#2b2b2b", "#373737", "#f0f0f0", "#a0a0a0"
BLUE, GREEN, ORANGE, RED = "#3aaeef", "#06b48a", "#f0a500", "#ff4848"
FONT, SMALL, BOLD, BIG = ("Segoe UI", 9), ("Segoe UI", 8), ("Segoe UI Semibold", 10), ("Segoe UI Semibold", 15)

CORE = {n.lower() for n in (
    "System", "Registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "svchost",
    "fontdrvhost", "dwm", "explorer", "sihost", "Memory Compression", "Secure System", "MsMpEng",
    "vmmem", "vmmemWSL", "conhost", "ctfmon", "taskhostw", "ShellExperienceHost", "StartMenuExperienceHost")}
KNOWN = {
    "chrome": "Google Chrome", "msedge": "Microsoft Edge", "firefox": "Firefox", "Code": "VS Code",
    "vmmemWSL": "Linux (WSL / Docker)", "vmmem": "Virtual machine", "Memory Compression": "Windows compressed memory",
    "MsMpEng": "Windows antivirus (Defender)", "svchost": "Windows services", "dwm": "Windows desktop drawing",
    "explorer": "Windows Explorer", "System": "Windows system", "msedgewebview2": "Web views inside other apps",
    "SearchIndexer": "Windows search indexing", "TiWorker": "Windows Update (installing)",
    "python": "Python", "pythonw": "Python (background)"}


class App:
    """All the processes that share a program name, added together."""

    def __init__(self, key):
        self.key, self.pids, self.cpu, self.memory, self.disk = key, [], 0.0, 0, 0.0
        self.windows = key.lower() in CORE


_names = {}


def name_of(a):
    if a.key in KNOWN:
        return KNOWN[a.key]
    if a.key not in _names:
        path = win.image_path(a.pids[0])
        _names[a.key] = (path and win.description(path)) or a.key
    return _names[a.key]


def size(b):
    mb = b / 1048576
    return "%.1f GB" % (mb / 1024) if mb >= 1024 else "%.0f MB" % mb


def rate(b):
    mb = b / 1048576
    return "%.1f MB/s" % mb if mb >= 0.1 else "%.0f KB/s" % (b / 1024)


class Sampler:
    def __init__(self):
        self.prev, self.times, self.when = {}, None, None
        self.disk_idle = win.Counter(r"\PhysicalDisk(_Total)\% Idle Time")
        self.speed = win.Counter(r"\Processor Information(_Total)\% Processor Performance")
        self.gpu = win.Gpu()
        self.cores = os.cpu_count() or 1

    def take(self, read_gpu):
        s = type("Sample", (), {})()
        now = time.monotonic()
        elapsed = now - self.when if self.when else 0
        self.when = now
        idle, total = win.system_times()
        s.cpu = 0.0
        if self.times and total > self.times[1]:
            s.cpu = max(0.0, min(100.0, 100 * (1 - (idle - self.times[0]) / (total - self.times[1]))))
        self.times = idle, total
        total_mem, used, s.mem = win.memory()
        s.mem_total, s.mem_used = total_mem / 2**30, used / 2**30
        idle_pct = self.disk_idle.read()
        s.disk = None if idle_pct is None else max(0.0, min(100.0, 100 - idle_pct))
        s.speed = self.speed.read()
        drive = shutil.disk_usage(os.environ.get("SystemDrive", "C:") + "\\")
        s.free_pct, s.free_gb = 100 * drive.free / drive.total, drive.free / 2**30
        s.battery = win.on_battery()
        # Asking the NVIDIA card anything can wake it, so only when visible and plugged in.
        s.gpu = s.gpu_temp = None
        if read_gpu and not s.battery:
            s.gpu, s.gpu_temp = self.gpu.read()
        else:
            self.gpu.release()

        apps, seen = {}, {}
        for pid, name, created, ticks, io, memory, session in win.processes():
            a = apps.get(name.lower())
            if a is None:
                a = apps[name.lower()] = App(name)
            a.pids.append(pid)
            a.memory += memory
            a.windows = a.windows or session == 0
            seen[pid] = created, ticks, io
            old = self.prev.get(pid)
            if elapsed > 0 and old and old[0] == created:
                a.cpu += max(0, ticks - old[1]) / (elapsed * 1e7 * self.cores) * 100
                a.disk += max(0, io - old[2]) / elapsed
        self.prev = seen
        s.apps = list(apps.values())
        s.at = time.time()
        return s


def top(s, attr, n=1):
    return sorted(s.apps, key=lambda a: getattr(a, attr), reverse=True)[:n]


def diagnose(s):
    """Returns (level, code, title, plain-words detail). Level 0 fine, 1 warning, 2 problem."""
    cpu, mem, io = top(s, "cpu")[0], top(s, "memory")[0], top(s, "disk")[0]
    cpu_text = "%s is using the most (%.0f%%). " % (name_of(cpu), cpu.cpu)
    mem_text = "%s is the biggest (%s). " % (name_of(mem), size(mem.memory))
    if s.mem >= 90:
        return 2, "memory", "Memory is almost full", mem_text + "Windows is shuffling data to disk, which causes stutter. Close something big."
    if s.cpu >= 85:
        return 2, "cpu", "Processor is maxed out", cpu_text + "Pick it below and press Calm down."
    if s.speed is not None and s.speed < 75 and s.cpu >= 50:
        return 2, "throttle", "Processor is being held back", (
            "It is busy but running at %.0f%% of normal speed. Usually heat or power saving: check vents and your G-Helper / Armoury Crate mode." % s.speed)
    if s.gpu_temp is not None and s.gpu_temp >= 86:
        return 2, "heat", "Graphics card is very hot", "%d °C. Lift the back of the laptop, clear the vents, or use a stronger fan mode." % s.gpu_temp
    if s.disk is not None and s.disk >= 90:
        return 1, "disk", "Disk is flat out", "%s is moving the most data (%s). Apps will open slowly until it finishes." % (name_of(io), rate(io.disk))
    if s.mem >= 80:
        return 1, "tight", "Memory is getting tight", mem_text + "Closing it or some browser tabs gives you headroom."
    if s.free_pct < 10:
        return 1, "space", "Drive is nearly full", "Only %.0f GB free. Windows slows down with little free space." % s.free_gb
    if s.battery:
        return 1, "battery", "Running on battery", "The laptop lowers its speed to save power. Plug in if it feels sluggish."
    return 0, "ok", "Looks fine right now", "If it lags, press Ctrl+Alt+L and I'll save what was happening."


class Journal:
    """A small text file of past slowdowns."""

    def __init__(self):
        self.last, self.streak, self.saved = "", 0, {}

    def watch(self, s, level, code, title):
        # Only problems lasting two readings, at most once every 5 minutes per kind.
        real = level == 2 or code == "disk"
        self.streak = self.streak + 1 if real and code == self.last else 1
        self.last = code
        if real and self.streak == 2 and s.at - self.saved.get(code, 0) >= 300:
            self.saved[code] = s.at
            self.save(s, title)

    def save(self, s, title):
        extra = "".join(("   Disk %.0f%%" % s.disk if s.disk is not None else "",
                         "   Speed %.0f%%" % s.speed if s.speed is not None else "",
                         "   On battery" if s.battery else ""))
        block = "\n".join((
            time.strftime("%a %d %b, %I:%M:%S %p", time.localtime(s.at)) + "  -  " + title,
            "   Processor %.0f%%   Memory %.0f%%%s" % (s.cpu, s.mem, extra),
            "   Busiest:  " + ", ".join("%s %.0f%%" % (name_of(a), a.cpu) for a in top(s, "cpu", 3)),
            "   Biggest:  " + ", ".join("%s %s" % (name_of(a), size(a.memory)) for a in top(s, "memory", 3)))) + "\n\n"
        try:
            old = self.read()
            if len(old) > 200_000:
                old = old[len(old) // 2:]
            with open(JOURNAL, "w", encoding="utf-8") as f:
                f.write(old + block)
        except OSError:
            pass

    def read(self):
        try:
            with open(JOURNAL, encoding="utf-8") as f:
                return f.read()
        except OSError:
            return ""


def dark_title(window):
    window.update_idletasks()
    hwnd = C.windll.user32.GetParent(window.winfo_id())
    on = C.c_int(1)
    C.windll.dwmapi.DwmSetWindowAttribute(C.c_void_p(hwnd), 20, C.byref(on), 4)
    return hwnd


class Window:
    def __init__(self, tray):
        self.tray, self.sampler, self.journal = tray, Sampler(), Journal()
        self.root = root = tk.Tk()
        root.withdraw()
        self.k = root.winfo_fpixels("1i") / 96
        root.title("Hardware Manager")
        root.configure(bg=BACK)
        root.resizable(False, False)
        root.protocol("WM_DELETE_WINDOW", self.hide)
        self.visible, self.last, self.timer = False, None, None
        self.sort, self.selected, self.scroll, self.calmed, self.old_priority = "memory", None, 0, set(), {}
        self.rows = []
        self.history = {k: [] for k in ("cpu", "mem", "disk", "gpu")}
        self.W, self.H = self.s(460), self.s(664)

        self.canvas = c = tk.Canvas(root, width=self.W, height=self.H, bg=BACK, highlightthickness=0)
        c.pack()
        c.bind("<Button-1>", self.click_row)
        c.bind("<MouseWheel>", self.wheel)

        self.sorts = {}
        for i, (key, label) in enumerate((("memory", "Memory"), ("cpu", "Processor"), ("disk", "Disk"))):
            self.sorts[key] = self.button(label, 190 + i * 87, 288, 84, 30, lambda key=key: self.set_sort(key))
        self.calm_btn = self.button("Calm down", 12, 536, 106, 34, self.toggle_calm)
        self.close_btn = self.button("Close", 122, 536, 106, 34, self.close_app)
        self.kill_btn = self.button("Force quit", 232, 536, 106, 34, self.kill_app)
        self.find_btn = self.button("Find file", 342, 536, 106, 34, self.find_file)
        self.button("Past slowdowns", 12, 594, 143, 32, self.show_history)
        self.button("Startup apps", 159, 594, 142, 32, lambda: os.startfile("ms-settings:startupapps"))
        self.button("Free up space", 305, 594, 143, 32, lambda: os.startfile("ms-settings:storagesense"))
        self.button("Quit", 368, 628, 80, 28, self.quit)

        self.auto = tk.BooleanVar(value=self.starts_with_windows())
        tk.Checkbutton(root, text="Start with Windows", variable=self.auto, command=self.set_startup, font=FONT,
                       bg=BACK, fg=DIM, activebackground=BACK, activeforeground=TEXT, selectcolor=CARD,
                       bd=0, highlightthickness=0).place(x=self.s(12), y=self.s(630))
        self.set_sort("memory")
        self.hwnd = dark_title(root)

    def s(self, v):
        return int(round(v * self.k))

    def button(self, text, x, y, w, h, command):
        frame = tk.Frame(self.root, bg=CARD)
        frame.place(x=self.s(x), y=self.s(y), width=self.s(w), height=self.s(h))
        label = tk.Label(frame, text=text, font=FONT, bg=CARD, fg=TEXT, cursor="hand2")
        label.place(x=self.s(2), y=self.s(2), relwidth=1, relheight=1, width=-self.s(4), height=-self.s(4))
        label.frame, label.enabled = frame, True
        label.bind("<Enter>", lambda e: label.enabled and label.config(bg=HOVER))
        label.bind("<Leave>", lambda e: label.config(bg=CARD))
        label.bind("<Button-1>", lambda e: label.enabled and command())
        return label

    # -------------------------------------------------- drawing
    def text(self, x, y, value, font=FONT, fill=TEXT, anchor="nw", width=None, tag="live"):
        item = self.canvas.create_text(self.s(x), self.s(y), text=value, font=font, fill=fill, anchor=anchor, tags=tag)
        if width:  # trim with an ellipsis so long names don't run into the numbers
            limit = self.s(width)
            while len(value) > 4 and self.canvas.bbox(item)[2] - self.canvas.bbox(item)[0] > limit:
                value = value[:-2]
                self.canvas.itemconfig(item, text=value.rstrip() + "…")
        return item

    def box(self, x, y, w, h, fill=CARD, tag="live"):
        self.canvas.create_rectangle(self.s(x), self.s(y), self.s(x + w), self.s(y + h), fill=fill, width=0, tags=tag)

    def meter(self, x, y, title, key, percent, value, sub):
        h = self.history[key]
        h.append(max(0, percent or 0))
        del h[:-45]
        color = RED if (percent or 0) >= 90 else ORANGE if (percent or 0) >= 75 else BLUE
        self.box(x, y, 214, 76)
        if len(h) > 1:
            step = 214 / 44
            points = [(self.s(x + 214 - (len(h) - 1 - i) * step), self.s(y + 74 - p / 100 * 30)) for i, p in enumerate(h)]
            self.canvas.create_line(*[n for pt in points for n in pt], fill=color, width=max(1, self.s(2)), tags="live")
        self.text(x + 10, y + 7, title, fill=DIM)
        self.text(x + 204, y + 4, value, BIG, TEXT if color == BLUE else color, "ne")
        self.text(x + 10, y + 27, sub, SMALL, DIM)

    def draw(self, s, verdict):
        level, _, title, detail = verdict
        color = (GREEN, ORANGE, RED)[level]
        self.canvas.delete("live", "list")
        self.box(12, 12, 436, 100)
        self.box(12, 12, 5, 100, color)
        self.text(28, 20, title, BIG, color)
        self.canvas.create_text(self.s(28), self.s(52), text=detail, font=FONT, fill=TEXT, anchor="nw",
                                width=self.s(408), tags="live")
        self.meter(12, 120, "Processor", "cpu", s.cpu, "%.0f%%" % s.cpu,
                   "" if s.speed is None else "speed %.0f%%" % s.speed)
        self.meter(234, 120, "Memory", "mem", s.mem, "%.0f%%" % s.mem, "%.1f of %.0f GB" % (s.mem_used, s.mem_total))
        self.meter(12, 204, "Disk busy", "disk", s.disk, "-" if s.disk is None else "%.0f%%" % s.disk,
                   "%.0f GB free" % s.free_gb)
        self.meter(234, 204, "Graphics", "gpu", s.gpu, "-" if s.gpu is None else "%d%%" % s.gpu,
                   "resting (on battery)" if s.battery else "NVIDIA" if s.gpu_temp is None else "%d °C" % s.gpu_temp)
        self.text(12, 292, "Apps (biggest first)", BOLD)
        for right, label in ((296, "Processor"), (368, "Memory"), (440, "Disk/net")):
            self.text(right, 322, label, SMALL, DIM, "ne")
        self.draw_list()

    def draw_list(self):
        self.canvas.delete("list")
        self.box(12, 340, 436, 189, tag="list")
        self.scroll = max(0, min(self.scroll, len(self.rows) - 7))
        for i, a in enumerate(self.rows[self.scroll:self.scroll + 7]):
            y = 340 + i * 27
            if a.key == self.selected:
                self.box(12, y, 436, 27, HOVER, "list")
                self.box(12, y, 3, 27, BLUE, "list")
            name = name_of(a) + ("  (%d)" % len(a.pids) if len(a.pids) > 1 else "") + ("  - calmed" if a.key in self.calmed else "")
            self.text(22, y + 13, name, fill=DIM if a.windows else TEXT, anchor="w", width=196, tag="list")
            for right, key, value in ((296, "cpu", "%.1f%%" % a.cpu), (368, "memory", size(a.memory)), (440, "disk", rate(a.disk))):
                self.text(right, y + 13, value, fill=BLUE if self.sort == key else DIM, anchor="e", tag="list")
        self.update_buttons()

    # -------------------------------------------------- list and actions
    def set_sort(self, key):
        self.sort, self.scroll = key, 0
        for k, b in self.sorts.items():
            b.frame.config(bg=BLUE if k == key else CARD)
        if self.last:
            self.fill_rows()
            self.draw_list()

    def fill_rows(self):
        self.rows = sorted(self.last.apps, key=lambda a: (getattr(a, self.sort), a.memory), reverse=True)[:40]

    def current(self):
        return next((a for a in self.rows if a.key == self.selected), None)

    def click_row(self, e):
        y = e.y / self.k
        if 340 <= y < 529:
            i = self.scroll + int((y - 340) // 27)
            self.selected = self.rows[i].key if i < len(self.rows) else None
            self.draw_list()

    def wheel(self, e):
        if self.s(340) <= e.y < self.s(529):
            self.scroll -= 3 if e.delta > 0 else -3
            self.draw_list()

    def update_buttons(self):
        a = self.current()
        ok = bool(a) and not a.windows and os.getpid() not in a.pids
        for b, on in ((self.calm_btn, ok), (self.close_btn, ok), (self.kill_btn, ok), (self.find_btn, bool(a))):
            b.enabled = on
            b.config(fg=TEXT if on else "#666666")
        self.calm_btn.config(text="Speed back up" if a and a.key in self.calmed else "Calm down")
        self.note("Click an app to act on it. Grey ones belong to Windows." if not a
                  else "%s is part of Windows, so it's left alone." % name_of(a) if not ok
                  else "Calm down = lower priority. Close = ask nicely. Force quit = unsaved work is lost.")

    def note(self, message):
        self.canvas.delete("note")
        self.text(12, 576, message, SMALL, DIM, width=436, tag="note")

    def live_pids(self, a):
        """Windows reuses process numbers, so re-check names right before acting."""
        now = {p[0]: p[1].lower() for p in win.processes()}
        return [pid for pid in a.pids if now.get(pid) == a.key.lower()]

    def toggle_calm(self):
        a = self.current()
        calm = a.key not in self.calmed
        done = sum(win.set_calm(pid, calm, self.old_priority) for pid in self.live_pids(a))
        if done:
            (self.calmed.add if calm else self.calmed.discard)(a.key)
        self.draw_list()
        if not done:
            self.note("Windows wouldn't allow that for this app.")

    def close_app(self):
        a = self.current()
        asked = win.ask_to_close(self.live_pids(a))
        self.note("Asked %s to close." % name_of(a) if asked else "It has no window to close. Use Force quit if you need to.")

    def kill_app(self):
        a = self.current()
        if not messagebox.askyesno("Hardware Manager", "Force quit %s?\n\nAnything unsaved in it will be lost." % name_of(a),
                                   icon="warning", default="no", parent=self.root):
            return
        failed = sum(not win.kill(pid) for pid in self.live_pids(a))
        self.calmed.discard(a.key)
        self.note("%d part(s) wouldn't close." % failed if failed else "%s was closed." % name_of(a))

    def find_file(self):
        for pid in self.live_pids(self.current()):
            path = win.image_path(pid)
            if path:
                subprocess.Popen('explorer /select,"%s"' % path)
                return
        self.note("Windows doesn't let this one show its file.")

    def show_history(self):
        blocks = [b for b in self.journal.read().split("\n\n") if b.strip()]
        body = "\n\n".join(reversed(blocks)) or (
            "Nothing caught yet.\n\nLeave Hardware Manager running in the tray. It saves a note when something maxes out, "
            "or when you press Ctrl+Alt+L.")
        w = tk.Toplevel(self.root, bg=BACK)
        w.title("Past slowdowns")
        w.geometry("%dx%d" % (self.s(560), self.s(420)))
        box = tk.Text(w, bg=BACK, fg=TEXT, font=FONT, bd=0, wrap="word", padx=self.s(12), pady=self.s(10))
        box.insert("1.0", body)
        box.config(state="disabled")
        box.pack(fill="both", expand=True)
        dark_title(w)

    # -------------------------------------------------- startup, showing, timing
    def startup_command(self):
        pyw = os.path.join(os.path.dirname(sys.executable), "pythonw.exe")
        return '"%s" "%s" --tray' % (pyw, os.path.abspath(__file__))

    def starts_with_windows(self):
        try:
            with winreg.OpenKey(winreg.HKEY_CURRENT_USER, RUN_KEY) as k:
                winreg.QueryValueEx(k, "HardwareManager")
            return True
        except OSError:
            return False

    def set_startup(self):
        with winreg.CreateKey(winreg.HKEY_CURRENT_USER, RUN_KEY) as k:
            if self.auto.get():
                winreg.SetValueEx(k, "HardwareManager", 0, winreg.REG_SZ, self.startup_command())
            elif self.starts_with_windows():
                winreg.DeleteValue(k, "HardwareManager")

    def show(self):
        x = self.root.winfo_screenwidth() - self.W - self.s(16)
        y = max(0, self.root.winfo_screenheight() - self.H - self.s(96))  # above the taskbar
        self.root.geometry("+%d+%d" % (x, y))
        self.root.deiconify()
        self.root.lift()
        self.root.focus_force()
        self.visible = True
        self.tick()

    def hide(self):
        self.visible = False
        self.root.withdraw()
        self.sampler.gpu.release()

    def tick(self):
        if self.timer:
            self.root.after_cancel(self.timer)
        first = self.last is None
        s = self.last = self.sampler.take(self.visible)
        verdict = diagnose(s)
        level, code, title, _ = verdict
        if not first:
            self.journal.watch(s, level, code, title)
        self.tray.update(level, "Hardware Manager: %s\nCPU %.0f%%  Memory %.0f%%" % (title, s.cpu, s.mem))
        if self.visible:
            self.fill_rows()
            self.draw(s, verdict)
        self.timer = self.root.after(2000 if self.visible else 5000, self.tick)  # look less often while hidden

    def mark(self):
        self.sampler.take(False)

        def later():  # a reading needs a moment between two looks to mean anything
            s = self.sampler.take(False)
            level, _, title, _ = diagnose(s)
            self.journal.save(s, "You marked a lag (%s)" % (title if level else "nothing obviously maxed out"))
            self.tray.notify("Saved. See Past slowdowns.")

        self.root.after(1000, later)

    def poll(self):
        while not self.tray.events.empty():
            event = self.tray.events.get()
            if event == "quit":
                return self.quit()
            if event == "mark":
                self.mark()
            elif event == "toggle" and self.visible:
                self.hide()
            else:
                self.show()
        self.root.after(200, self.poll)

    def quit(self):
        self.sampler.gpu.release()
        self.tray.remove()
        self.root.destroy()


def main():
    C.windll.user32.SetProcessDPIAware()
    snapshot = sys.argv[2] if len(sys.argv) > 2 and sys.argv[1] == "--snapshot" else None
    if not snapshot and win.Tray.show_existing():
        return  # already running: just bring it up
    tray = win.Tray()
    tray.start()
    tray.ready.wait(5)
    app = Window(tray)
    if "--tray" in sys.argv:
        app.tick()
    else:
        app.show()
    if snapshot:
        def shoot():
            app.selected = app.rows[0].key
            app.draw_list()
            app.root.update()
            win.capture(app.hwnd, snapshot)
            app.quit()
        app.root.after(9000, shoot)
    app.poll()
    app.root.mainloop()


if __name__ == "__main__":
    main()
