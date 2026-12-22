"""Restrict the temporary local listener to the child window of the test runner."""
import ctypes as c
from ctypes import wintypes as w
import os
import socket
import struct

ROOT = int(os.environ["COROXY_RUNNER"])
LOOPBACK = int.from_bytes(socket.inet_aton("127.0.0.1"), "little")
TABLE = c.WinDLL("iphlpapi").GetExtendedTcpTable
TABLE.argtypes = [c.c_void_p, c.POINTER(w.DWORD), w.BOOL, w.ULONG, c.c_int, w.ULONG]
TABLE.restype = w.DWORD
K = c.WinDLL("kernel32", use_last_error=True)


class Process(c.Structure):
    _fields_ = [("size", w.DWORD), ("usage", w.DWORD), ("pid", w.DWORD),
                ("heap", c.c_size_t), ("module", w.DWORD), ("threads", w.DWORD),
                ("parent", w.DWORD), ("priority", w.LONG), ("flags", w.DWORD),
                ("exe", w.WCHAR * 260)]


K.CreateToolhelp32Snapshot.argtypes = [w.DWORD, w.DWORD]
K.CreateToolhelp32Snapshot.restype = w.HANDLE
K.CloseHandle.argtypes = [w.HANDLE]
for fn in (K.Process32FirstW, K.Process32NextW):
    fn.argtypes = [w.HANDLE, c.POINTER(Process)]
    fn.restype = w.BOOL


def owner(remote_port, listener):
    # MIB_TCPROW_OWNER_PID has six DWORD fields. Match the full loopback pair.
    size = w.DWORD(0)
    buf = None
    for _ in range(4):
        rc = TABLE(buf, c.byref(size), False, socket.AF_INET, 5, 0)
        if rc == 0 and buf is not None:
            break
        if rc != 122 or not 4 <= size.value <= 32 * 1024 * 1024:
            return None
        buf = c.create_string_buffer(size.value)
    else:
        return None
    local, remote = socket.htons(remote_port), socket.htons(listener)
    n = struct.unpack_from("<I", buf)[0]
    for i in range(n):
        state, src, sp, dst, dp, pid = struct.unpack_from("<6I", buf, 4 + i * 24)
        if state == 5 and src == dst == LOOPBACK and sp == local and dp == remote:
            return pid
    return None


def role(client, fixture):
    if client.peername[0] != "127.0.0.1" or client.sockname[0] != "127.0.0.1":
        return None
    pid = owner(client.peername[1], client.sockname[1])
    if not pid:
        return None
    if fixture:
        return "fixture" if pid == ROOT else None
    snapshot = K.CreateToolhelp32Snapshot(2, 0)
    if snapshot in (None, c.c_void_p(-1).value):
        return None
    try:
        tree = {}
        entry = Process(size=c.sizeof(Process))
        present = K.Process32FirstW(snapshot, c.byref(entry))
        while present:
            if entry.exe.lower() in ("chatgpt.exe", "codex.exe"):
                tree[entry.pid] = (entry.parent, entry.exe.lower())
            present = K.Process32NextW(snapshot, c.byref(entry))
        name = tree.get(pid, (0, ""))[1]
        for _ in range(12):
            if pid not in tree:
                return None
            pid, exe = tree[pid]
            if pid == ROOT and exe == "chatgpt.exe":
                return "native" if name == "codex.exe" else "desktop"
        return None
    finally:
        K.CloseHandle(snapshot)
