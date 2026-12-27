"""Everything that talks to Windows. Standard library only, so nothing to install."""
import ctypes as C
import os
import queue
import struct
import threading
import time
from ctypes import wintypes as W

k32 = C.WinDLL("kernel32", use_last_error=True)
u32 = C.WinDLL("user32", use_last_error=True)
shell32 = C.WinDLL("shell32")
gdi32 = C.WinDLL("gdi32")
ntdll = C.WinDLL("ntdll")
version = C.WinDLL("version")
pdh = C.WinDLL("pdh")


def _sig(fn, res, *args):
    fn.restype, fn.argtypes = res, list(args)
    return fn


OpenProcess = _sig(k32.OpenProcess, W.HANDLE, W.DWORD, W.BOOL, W.DWORD)
CloseHandle = _sig(k32.CloseHandle, W.BOOL, W.HANDLE)
TerminateProcess = _sig(k32.TerminateProcess, W.BOOL, W.HANDLE, W.UINT)
GetPriorityClass = _sig(k32.GetPriorityClass, W.DWORD, W.HANDLE)
SetPriorityClass = _sig(k32.SetPriorityClass, W.BOOL, W.HANDLE, W.DWORD)
SetProcessInformation = _sig(k32.SetProcessInformation, W.BOOL, W.HANDLE, C.c_int, C.c_void_p, W.DWORD)
QueryImage = _sig(k32.QueryFullProcessImageNameW, W.BOOL, W.HANDLE, W.DWORD, W.LPWSTR, C.POINTER(W.DWORD))


# ---------------------------------------------------------------- processes
_buf = C.create_string_buffer(1024 * 1024)


def processes():
    """One kernel call returns every process: (pid, name, created, cpu_ticks, io_bytes, memory, session)."""
    global _buf
    need = W.ULONG()
    while True:
        status = ntdll.NtQuerySystemInformation(5, _buf, len(_buf), C.byref(need)) & 0xFFFFFFFF
        if status != 0xC0000004:
            break
        _buf = C.create_string_buffer(need.value + 65536)
    if status:
        return []
    out, off, base = [], 0, C.addressof(_buf)
    while True:
        nxt = struct.unpack_from("<I", _buf, off)[0]
        private_ws = struct.unpack_from("<q", _buf, off + 8)[0]
        created, user, kernel = struct.unpack_from("<qqq", _buf, off + 32)
        name_len = struct.unpack_from("<H", _buf, off + 56)[0]
        name_ptr = struct.unpack_from("<Q", _buf, off + 64)[0]
        pid = struct.unpack_from("<Q", _buf, off + 80)[0]
        session = struct.unpack_from("<I", _buf, off + 100)[0]
        reads, writes = struct.unpack_from("<qq", _buf, off + 232)
        if pid:
            if name_ptr and base <= name_ptr < base + len(_buf):
                name = C.wstring_at(name_ptr, name_len // 2)
            else:
                name = "System"
            if name.lower().endswith(".exe"):
                name = name[:-4]
            out.append((pid, name, created, user + kernel, reads + writes, private_ws, session))
        if not nxt:
            return out
        off += nxt


def image_path(pid):
    h = OpenProcess(0x1000, False, pid)  # query limited information
    if not h:
        return None
    try:
        size = W.DWORD(1024)
        buf = C.create_unicode_buffer(size.value)
        return buf.value if QueryImage(h, 0, buf, C.byref(size)) else None
    finally:
        CloseHandle(h)


def description(path):
    """The friendly name stored inside a program file."""
    size = version.GetFileVersionInfoSizeW(path, None)
    if not size:
        return None
    data = C.create_string_buffer(size)
    if not version.GetFileVersionInfoW(path, 0, size, data):
        return None
    ptr, n = C.c_void_p(), W.UINT()
    if not version.VerQueryValueW(data, "\\VarFileInfo\\Translation", C.byref(ptr), C.byref(n)) or n.value < 4:
        return None
    lang, page = struct.unpack("<HH", C.string_at(ptr, 4))
    key = "\\StringFileInfo\\%04x%04x\\FileDescription" % (lang, page)
    if not version.VerQueryValueW(data, key, C.byref(ptr), C.byref(n)) or not n.value:
        return None
    return C.wstring_at(ptr).strip()


def set_calm(pid, calm, old):
    """Lower priority plus Windows 'efficiency mode', or put it back."""
    h = OpenProcess(0x0200 | 0x1000, False, pid)
    if not h:
        return False
    try:
        if calm:
            old[pid] = GetPriorityClass(h) or 0x20
            ok = SetPriorityClass(h, 0x40)
        else:
            ok = SetPriorityClass(h, old.pop(pid, 0x20))
        state = (W.DWORD * 3)(1, 1 if calm else 0, 1 if calm else 0)
        SetProcessInformation(h, 4, state, C.sizeof(state))
        return bool(ok)
    finally:
        CloseHandle(h)


def kill(pid):
    h = OpenProcess(0x0001, False, pid)
    if not h:
        return False
    try:
        return bool(TerminateProcess(h, 1))
    finally:
        CloseHandle(h)


ENUMPROC = C.WINFUNCTYPE(W.BOOL, W.HWND, W.LPARAM)
u32.EnumWindows.argtypes = [ENUMPROC, W.LPARAM]
u32.GetWindowThreadProcessId.argtypes = [W.HWND, C.POINTER(W.DWORD)]
u32.IsWindowVisible.argtypes = [W.HWND]
u32.GetWindow.argtypes, u32.GetWindow.restype = [W.HWND, W.UINT], W.HWND
u32.PostMessageW.argtypes = [W.HWND, W.UINT, W.WPARAM, W.LPARAM]


def ask_to_close(pids):
    """Same as clicking X, so apps can still ask you to save."""
    wanted, asked = set(pids), []

    def each(hwnd, _):
        pid = W.DWORD()
        u32.GetWindowThreadProcessId(hwnd, C.byref(pid))
        if pid.value in wanted and u32.IsWindowVisible(hwnd) and not u32.GetWindow(hwnd, 4):
            u32.PostMessageW(hwnd, 0x0010, 0, 0)
            asked.append(hwnd)
        return True

    u32.EnumWindows(ENUMPROC(each), 0)
    return len(asked)


# ---------------------------------------------------------------- system numbers
class MEMSTAT(C.Structure):
    _fields_ = [("length", W.DWORD), ("load", W.DWORD)] + [(n, C.c_uint64) for n in
                ("total", "avail", "tpage", "apage", "tvirt", "avirt", "ext")]


class POWER(C.Structure):
    _fields_ = [("ac", C.c_ubyte), ("flag", C.c_ubyte), ("percent", C.c_ubyte), ("saver", C.c_ubyte),
                ("life", W.DWORD), ("full", W.DWORD)]


def memory():
    m = MEMSTAT()
    m.length = C.sizeof(m)
    k32.GlobalMemoryStatusEx(C.byref(m))
    return m.total, m.total - m.avail, m.load


def on_battery():
    p = POWER()
    k32.GetSystemPowerStatus(C.byref(p))
    return p.ac == 0


def system_times():
    i, k, u = C.c_uint64(), C.c_uint64(), C.c_uint64()
    k32.GetSystemTimes(C.byref(i), C.byref(k), C.byref(u))
    return i.value, k.value + u.value  # kernel time already includes idle


class _PdhValue(C.Structure):
    _fields_ = [("status", W.DWORD), ("value", C.c_double)]


class Counter:
    """A Windows performance counter. Returns None if this PC doesn't have it."""

    def __init__(self, path):
        self.query, self.counter = C.c_void_p(), C.c_void_p()
        self.ok = (pdh.PdhOpenQueryW(None, None, C.byref(self.query)) == 0 and
                   pdh.PdhAddEnglishCounterW(self.query, path, None, C.byref(self.counter)) == 0)
        if self.ok:
            pdh.PdhCollectQueryData(self.query)

    def read(self):
        if not self.ok or pdh.PdhCollectQueryData(self.query) != 0:
            return None
        v = _PdhValue()
        # 0x200 = as a decimal, 0x8000 = don't cap at 100 (turbo speeds are above it)
        if pdh.PdhGetFormattedCounterValue(self.counter, 0x8200, None, C.byref(v)) != 0:
            return None
        return v.value


class Gpu:
    """NVIDIA's own library. Only opened while the window is visible, so the card can sleep."""

    def __init__(self):
        self.lib, self.dev, self.open, self.missing = None, C.c_void_p(), False, False

    def read(self):
        if self.missing:
            return None, None
        try:
            if not self.open:
                self.lib = self.lib or C.CDLL(os.path.join(os.environ["WINDIR"], "System32", "nvml.dll"))
                if self.lib.nvmlInit_v2() != 0:
                    return None, None
                self.open = True
                self.lib.nvmlDeviceGetHandleByIndex_v2(0, C.byref(self.dev))
            util, temp = (C.c_uint * 2)(), C.c_uint()
            load = util[0] if self.lib.nvmlDeviceGetUtilizationRates(self.dev, util) == 0 else None
            if load is not None:
                load = util[0]
            heat = temp.value if self.lib.nvmlDeviceGetTemperature(self.dev, 0, C.byref(temp)) == 0 else None
            return load, temp.value if heat is not None else None
        except (OSError, AttributeError):
            self.missing = True
            return None, None

    def release(self):
        if self.open:
            self.open = False
            self.lib.nvmlShutdown()


# ---------------------------------------------------------------- tray icon and hotkey
LRESULT = C.c_ssize_t
WNDPROC = C.WINFUNCTYPE(LRESULT, W.HWND, W.UINT, W.WPARAM, W.LPARAM)


class WNDCLASS(C.Structure):
    _fields_ = [("style", W.UINT), ("proc", WNDPROC), ("clsExtra", C.c_int), ("wndExtra", C.c_int),
                ("instance", W.HINSTANCE), ("icon", W.HICON), ("cursor", W.HANDLE), ("brush", W.HBRUSH),
                ("menu", W.LPCWSTR), ("name", W.LPCWSTR)]


class NOTIFY(C.Structure):
    _fields_ = [("size", W.DWORD), ("hwnd", W.HWND), ("id", W.UINT), ("flags", W.UINT), ("message", W.UINT),
                ("icon", W.HICON), ("tip", W.WCHAR * 128), ("state", W.DWORD), ("stateMask", W.DWORD),
                ("info", W.WCHAR * 256), ("version", W.UINT), ("infoTitle", W.WCHAR * 64),
                ("infoFlags", W.DWORD), ("guid", C.c_byte * 16), ("balloonIcon", W.HICON)]


_sig(u32.DefWindowProcW, LRESULT, W.HWND, W.UINT, W.WPARAM, W.LPARAM)
_sig(u32.CreateWindowExW, W.HWND, W.DWORD, W.LPCWSTR, W.LPCWSTR, W.DWORD, C.c_int, C.c_int, C.c_int, C.c_int,
     W.HWND, W.HMENU, W.HINSTANCE, C.c_void_p)
_sig(u32.LoadIconW, W.HICON, W.HINSTANCE, C.c_void_p)
_sig(u32.CreatePopupMenu, W.HMENU)
_sig(u32.AppendMenuW, W.BOOL, W.HMENU, W.UINT, C.c_size_t, W.LPCWSTR)
_sig(u32.TrackPopupMenu, C.c_int, W.HMENU, W.UINT, C.c_int, C.c_int, C.c_int, W.HWND, C.c_void_p)
_sig(u32.DestroyMenu, W.BOOL, W.HMENU)
_sig(u32.SetForegroundWindow, W.BOOL, W.HWND)
_sig(u32.FindWindowW, W.HWND, W.LPCWSTR, W.LPCWSTR)
_sig(k32.GetModuleHandleW, W.HMODULE, W.LPCWSTR)

TRAY_CLASS = "HardwareManagerTray"


class Tray(threading.Thread):
    """Runs a hidden window for the tray icon; reports clicks through self.events."""

    def __init__(self):
        super().__init__(daemon=True)
        self.events, self.ready, self.data = queue.Queue(), threading.Event(), None
        self.state = None

    @staticmethod
    def show_existing():
        h = u32.FindWindowW(TRAY_CLASS, None)
        if h:
            u32.PostMessageW(h, 0x8002, 0, 0)
        return bool(h)

    def run(self):
        self.proc = WNDPROC(self._message)
        wc = WNDCLASS(proc=self.proc, instance=k32.GetModuleHandleW(None), name=TRAY_CLASS)
        u32.RegisterClassW(C.byref(wc))
        self.hwnd = u32.CreateWindowExW(0, TRAY_CLASS, "Hardware Manager", 0, 0, 0, 0, 0, None, None, wc.instance, None)
        self.data = NOTIFY(size=C.sizeof(NOTIFY), hwnd=self.hwnd, id=1, flags=7, message=0x8001,
                           icon=u32.LoadIconW(None, 32512), tip="Hardware Manager")
        shell32.Shell_NotifyIconW(0, C.byref(self.data))
        u32.RegisterHotKey(W.HWND(self.hwnd), 1, 0x1 | 0x2 | 0x4000, ord("L"))  # Ctrl+Alt+L
        self.ready.set()
        msg = W.MSG()
        while u32.GetMessageW(C.byref(msg), None, 0, 0) > 0:
            u32.TranslateMessage(C.byref(msg))
            u32.DispatchMessageW(C.byref(msg))

    def _message(self, hwnd, msg, wp, lp):
        if msg == 0x0312:
            self.events.put("mark")
        elif msg == 0x8002:
            self.events.put("show")
        elif msg == 0x8001 and lp == 0x0202:  # left click
            self.events.put("toggle")
        elif msg == 0x8001 and lp == 0x0205:  # right click
            menu = u32.CreatePopupMenu()
            for i, text in enumerate(("Open", "It's lagging now - save it", "Quit"), 1):
                u32.AppendMenuW(menu, 0, i, text)
            pt = W.POINT()
            u32.GetCursorPos(C.byref(pt))
            u32.SetForegroundWindow(hwnd)
            choice = u32.TrackPopupMenu(menu, 0x0100 | 0x0002, pt.x, pt.y, 0, hwnd, None)
            u32.DestroyMenu(menu)
            if choice:
                self.events.put(("show", "mark", "quit")[choice - 1])
        return u32.DefWindowProcW(hwnd, msg, wp, lp)

    def update(self, level, tip):
        """level 0 fine, 1 warning, 2 problem."""
        if not self.data or (level, tip) == self.state:
            return
        self.state = (level, tip)
        self.data.icon = u32.LoadIconW(None, (32512, 32515, 32513)[level])  # app, warning, error
        self.data.tip, self.data.flags = tip[:127], 6
        shell32.Shell_NotifyIconW(1, C.byref(self.data))

    def notify(self, text):
        self.data.flags, self.data.info, self.data.infoTitle = 0x10, text, "Hardware Manager"
        shell32.Shell_NotifyIconW(1, C.byref(self.data))

    def remove(self):
        if self.data:
            shell32.Shell_NotifyIconW(2, C.byref(self.data))


# ---------------------------------------------------------------- picture of our own window (for testing)
def capture(hwnd, path):
    import zlib
    rect = W.RECT()
    u32.GetWindowRect.argtypes = [W.HWND, C.POINTER(W.RECT)]
    u32.GetWindowRect(hwnd, C.byref(rect))
    w, h = rect.right - rect.left, rect.bottom - rect.top
    _sig(u32.GetDC, W.HDC, W.HWND)
    _sig(gdi32.CreateCompatibleDC, W.HDC, W.HDC)
    _sig(gdi32.CreateCompatibleBitmap, W.HBITMAP, W.HDC, C.c_int, C.c_int)
    _sig(gdi32.SelectObject, W.HANDLE, W.HDC, W.HANDLE)
    _sig(u32.PrintWindow, W.BOOL, W.HWND, W.HDC, W.UINT)
    _sig(gdi32.GetDIBits, C.c_int, W.HDC, W.HBITMAP, W.UINT, W.UINT, C.c_void_p, C.c_void_p, W.UINT)
    screen = u32.GetDC(None)
    dc = gdi32.CreateCompatibleDC(screen)
    bmp = gdi32.CreateCompatibleBitmap(screen, w, h)
    gdi32.SelectObject(dc, bmp)
    u32.PrintWindow(hwnd, dc, 2)
    header = C.create_string_buffer(struct.pack("<IiiHHIIiiII", 40, w, -h, 1, 32, 0, 0, 0, 0, 0, 0), 56)
    pixels = C.create_string_buffer(w * h * 4)
    gdi32.GetDIBits(dc, bmp, 0, h, pixels, header, 0)
    raw, data = pixels.raw, bytearray()
    for y in range(h):
        row = raw[y * w * 4:(y + 1) * w * 4]
        rgb = bytearray(w * 3)
        rgb[0::3], rgb[1::3], rgb[2::3] = row[2::4], row[1::4], row[0::4]
        data += b"\0" + rgb

    def chunk(kind, body):
        return struct.pack(">I", len(body)) + kind + body + struct.pack(">I", zlib.crc32(kind + body))

    with open(path, "wb") as f:
        f.write(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0))
                + chunk(b"IDAT", zlib.compress(bytes(data))) + chunk(b"IEND", b""))
