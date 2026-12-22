"""Identify only the peer of an inbound loopback connection under our user ID."""
import ctypes
import json
import os
import subprocess
import sys

ROOT = int(os.environ["COROXY_RUNNER"])
UID = os.getuid()
CLIENTS = json.loads(os.environ["COROXY_CLIENTS"])
FIXTURE = bool(os.environ.get("COROXY_FIXTURE"))


def runner_alive():
    try:
        os.kill(ROOT, 0)
        return True
    except OSError:
        return False


def role(pid, exe):
    if pid == ROOT:
        return "self"
    if FIXTURE or not exe:
        return None
    path = os.path.realpath(exe)
    if path in CLIENTS["cli"]:
        return "codex"
    if path in CLIENTS["app"]:
        return "app"
    for base in CLIENTS["bundles"]:
        if path.startswith(base + os.sep):
            name = os.path.basename(path).lower()
            if name == "codex" and "/Resources/" in path:
                return "codex"
            if name in ("chatgpt", "codex") or name.startswith(("chatgpt helper", "codex helper")):
                return "app"
    return None


def linux_peer(src, dst):
    inode = None
    for table, addr in (("tcp", "0100007F"), ("tcp6", "0000000000000000FFFF00000100007F")):
        try:
            with open("/proc/net/" + table, encoding="ascii") as rows:
                for row in rows:
                    cols = row.split()
                    if (len(cols) >= 10 and cols[1] == "%s:%04X" % (addr, src)
                            and cols[2] == "%s:%04X" % (addr, dst) and cols[3] == "01"
                            and cols[7] == str(UID)):
                        inode = "socket:[" + cols[9] + "]"
                        break
        except OSError:
            continue
        if inode:
            break
    if not inode:
        return None
    for pid in [ROOT] + [int(n) for n in os.listdir("/proc") if n.isdecimal() and int(n) != ROOT]:
        p = "/proc/" + str(pid)
        try:
            if os.stat(p).st_uid != UID:
                continue
            label = role(pid, os.readlink(p + "/exe"))
            if not label:
                continue
            for fd in os.scandir(p + "/fd"):
                try:
                    if os.readlink(fd.path) == inode:
                        return label
                except OSError:
                    continue
        except OSError:
            continue
    return None


def darwin_peer(src, dst):
    # Limit lsof to one local TCP peer and the current uid. Do not inspect argv.
    peer = "n127.0.0.1:%d->127.0.0.1:%d" % (src, dst)
    query = ["/usr/sbin/lsof", "-nP", "-a", "-u", str(UID), "-iTCP:" + str(src), "-Fpn"]
    result = subprocess.run(query, capture_output=True, text=True, timeout=2,
                            env={"PATH": "/usr/bin:/bin:/usr/sbin:/sbin", "LC_ALL": "C"})
    pid = None
    for line in result.stdout.splitlines():
        if line.startswith("p") and line[1:].isdecimal():
            pid = int(line[1:])
        if line == peer and pid:
            lib = ctypes.CDLL("/usr/lib/libproc.dylib")
            buf = ctypes.create_string_buffer(4096)
            if lib.proc_pidpath(pid, buf, len(buf)) > 0:
                return role(pid, os.fsdecode(buf.value))
    return None


def identify(client):
    if client.peername[0] != "127.0.0.1" or client.sockname[0] != "127.0.0.1":
        return None
    src, dst = client.peername[1], client.sockname[1]
    return darwin_peer(src, dst) if sys.platform == "darwin" else linux_peer(src, dst)
