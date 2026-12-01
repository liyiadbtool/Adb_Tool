# -*- coding: utf-8 -*-
"""
memprobe.py —— 采样某个进程的峰值内存（Windows，ctypes 直调 psapi）

为什么不用 typeperf：typeperf 是按固定间隔采平均/瞬时值，短促的峰值会被漏掉；
GetProcessMemoryInfo 能直接给出 PeakWorkingSetSize，进程退出后取不到，
所以一边跑一边轮询、自己记最大值。

用法：python memprobe.py <命令行...>
"""
import ctypes
import ctypes.wintypes as wt
import subprocess
import sys
import time

PROCESS_QUERY_LIMITED_INFORMATION = 0x1000


class PROCESS_MEMORY_COUNTERS_EX(ctypes.Structure):
    _fields_ = [
        ("cb", wt.DWORD),
        ("PageFaultCount", wt.DWORD),
        ("PeakWorkingSetSize", ctypes.c_size_t),
        ("WorkingSetSize", ctypes.c_size_t),
        ("QuotaPeakPagedPoolUsage", ctypes.c_size_t),
        ("QuotaPagedPoolUsage", ctypes.c_size_t),
        ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t),
        ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
        ("PagefileUsage", ctypes.c_size_t),
        ("PeakPagefileUsage", ctypes.c_size_t),
        ("PrivateUsage", ctypes.c_size_t),
    ]


def sample(pid):
    h = ctypes.windll.kernel32.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, False, pid)
    if not h:
        return None
    try:
        c = PROCESS_MEMORY_COUNTERS_EX()
        c.cb = ctypes.sizeof(c)
        if not ctypes.windll.psapi.GetProcessMemoryInfo(h, ctypes.byref(c), c.cb):
            return None
        return c.WorkingSetSize, c.PrivateUsage, c.PeakWorkingSetSize
    finally:
        ctypes.windll.kernel32.CloseHandle(h)


def main():
    argv = sys.argv[1:]
    kill_after = 0.0
    if "--kill-after" in argv:
        i = argv.index("--kill-after")
        kill_after = float(argv[i + 1])
        del argv[i:i + 2]

    cmd = argv
    if not cmd:
        print("usage: memprobe.py [--kill-after 秒] <cmd...>")
        return 2

    t0 = time.time()
    p = subprocess.Popen(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    peak_ws = peak_pv = 0
    last_ws = last_pv = 0
    samples = 0
    killed = False
    try:
        while p.poll() is None:
            r = sample(p.pid)
            if r:
                ws, pv, _ = r
                last_ws, last_pv = ws, pv
                if ws > peak_ws:
                    peak_ws = ws
                if pv > peak_pv:
                    peak_pv = pv
                samples += 1
            # 长驻命令（logcat / monkey）不会自己退出，到点强制收尾
            if kill_after > 0 and (time.time() - t0) >= kill_after:
                killed = True
                p.kill()
                break
            time.sleep(0.01)
    finally:
        if p.poll() is None:
            p.kill()
        p.wait()

    dt = time.time() - t0
    print("exit=%s  elapsed=%.2fs  samples=%d%s" % (p.returncode, dt, samples,
          "  (到点强制结束)" if killed else ""))
    print("peak WorkingSet  = %8.2f MB" % (peak_ws / 1048576.0))
    print("peak PrivateBytes= %8.2f MB" % (peak_pv / 1048576.0))
    print("last WorkingSet  = %8.2f MB" % (last_ws / 1048576.0))
    return 0


if __name__ == "__main__":
    sys.exit(main())
