"""Accept only the signed app installation selected by this Windows user."""
import ctypes as c
from ctypes import wintypes as w
import os
from forward_owner import owner

K = c.WinDLL("kernel32", use_last_error=True)
A = c.WinDLL("advapi32", use_last_error=True)
K.OpenProcess.argtypes = [w.DWORD, w.BOOL, w.DWORD]
K.OpenProcess.restype = w.HANDLE
K.QueryFullProcessImageNameW.argtypes = [w.HANDLE, w.DWORD, w.LPWSTR, c.POINTER(w.DWORD)]
K.CloseHandle.argtypes = [w.HANDLE]
K.LocalFree.argtypes = [w.HANDLE]
K.LocalFree.restype = w.HANDLE
A.GetSecurityInfo.argtypes = [w.HANDLE, c.c_int, w.DWORD] + [c.c_void_p] * 5
A.ConvertSidToStringSidW.argtypes = [c.c_void_p, c.POINTER(w.LPWSTR)]
ROOT = int(os.environ["COROXY_RUNNER"])
EXES = {os.path.normcase(os.environ["COROXY_EXE"]): "app",
        os.path.normcase(os.environ["COROXY_CLI"]): "codex"}


def identify(client):
    if client.peername[0] != "127.0.0.1" or client.sockname[0] != "127.0.0.1":
        return None
    pid = owner(client.peername[1], client.sockname[1])
    if pid == ROOT:
        return "self"
    if not pid or os.environ.get("COROXY_FIXTURE"):
        return None
    # Process path and security descriptor owner only. Never read process memory.
    handle = K.OpenProcess(0x1000 | 0x20000, False, pid)
    if not handle:
        return None
    descriptor = c.c_void_p()
    account = c.c_void_p()
    sid = w.LPWSTR()
    try:
        size = w.DWORD(32768)
        buf = c.create_unicode_buffer(size.value)
        if not K.QueryFullProcessImageNameW(handle, 0, buf, c.byref(size)):
            return None
        role = EXES.get(os.path.normcase(buf.value))
        if role and not A.GetSecurityInfo(handle, 1, 1, c.byref(account), None, None, None, c.byref(descriptor)):
            if A.ConvertSidToStringSidW(account, c.byref(sid)) and sid.value == os.environ["COROXY_SID"]:
                return role
        return None
    finally:
        if descriptor:
            K.LocalFree(descriptor)
        if sid:
            K.LocalFree(c.cast(sid, w.HANDLE))
        K.CloseHandle(handle)
