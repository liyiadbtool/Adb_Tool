"""真实 WebView2 截图（诊断页 / 设置面板 / 信息弹窗）—— R11 要求的执行证据

思路：`adb_Tool.exe --uitest <页面> <ms>` 会把页面加载进**真实 WebView2** 并离屏跑。
设置环境变量 ADB_TOOL_UITEST_SHOW=1 后窗口留在屏幕内（GuiEntry.cs:166），
于是可以在它跑的同时用 PrintWindow 抓一张真图（PW_RENDERFULLCONTENT，
不然 DirectComposition 内容会抓成黑块）。

用法：python 377/_shot_real_diag.py [diag|settings|info] [等待秒]
输出：377/_out/real_<case>.png
"""
import ctypes
import ctypes.wintypes as wt
import os
import subprocess
import sys
import tempfile
import time

from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "adb_log_gui", "adb_Tool.exe")
UI = os.path.join(ROOT, "adb_log_gui", "webview2", "ui.html")
OUTDIR = os.path.join(ROOT, "377", "_out")

CASES = {
    "diag": r"""
      switchTab('diag');
      diagOnLocal({ok:true, rows:[
        {k:'CPU',v:'Intel(R) Xeon(R) CPU E5-2666 v3 @ 2.98GHz'},{k:'内存',v:'16 GB'},
        {k:'系统',v:'Windows 7 旗舰版'},{k:'设备名',v:'User'},
        {k:'分辨率',v:'1920 x 1080（缩放 100%）'},{k:'系统类型',v:'64 位'},
        {k:'存储',v:'C: 200 GB / 可用 87 GB'}], adb:'1.0.41', adbsrc:'PATH'});
      diagOnCar({online:true, got:true, root:false, rootprobed:true, serial:'X',
        rows:[{k:'芯片',v:'RK3588'},{k:'内存',v:'5.8 GB'},
              {k:'存储',v:'23.1 GB / 可用 22.9 GB'},{k:'屏幕分辨率',v:'1920x720'}], res:'1920x720'});
    """,
    "settings": r"""
      switchTab('cmd'); toggleSettings();
      renderPathInfo();
      var b = document.querySelector('.set-body'); if (b) b.scrollTop = 99999;
    """,
    "info": r"""
      switchTab('cmd');
      openInfoCard({name:'应用商店环境切换手顺',
        steps:['打开应用商店，直接在搜索框里搜索','进入测试环境：输入 xztest2023',
               '退出测试环境：输入 endtest'],
        note:'搜索测试环境后，应用商店会自动关闭；手动重新打开一次，就是测试环境了。'});
    """,
}

BOOT = r"""
<script>
setTimeout(function(){
  try{
    /* 用页面自己的 hideSplash()（它会 show 框架 + 淡出 splash）；
       再兜底强隐藏一次，避免过渡被节流时截图还是启动页。 */
    if (typeof hideSplash === 'function') hideSplash();
    var f = document.getElementById('frame'); if (f) f.classList.add('show');
    var s = document.getElementById('splash'); if (s) s.style.display = 'none';
    CASE
  }catch(e){}
}, 1200);
setTimeout(function(){
  var p = document.createElement('pre'); p.id='RESULT';
  p.style.display='none'; p.textContent='OK'; document.body.appendChild(p);
}, 2200);
</script>
"""

u = ctypes.windll.user32
gdi = ctypes.windll.gdi32
PW_RENDERFULLCONTENT = 0x00000002


def grab(hwnd, out):
    r = wt.RECT()
    u.GetWindowRect(hwnd, ctypes.byref(r))
    w, h = r.right - r.left, r.bottom - r.top
    hdc = u.GetWindowDC(hwnd)
    mem = gdi.CreateCompatibleDC(hdc)
    bmp = gdi.CreateCompatibleBitmap(hdc, w, h)
    gdi.SelectObject(mem, bmp)
    u.PrintWindow(hwnd, mem, PW_RENDERFULLCONTENT)

    class BIH(ctypes.Structure):
        _fields_ = [("biSize", wt.DWORD), ("biWidth", wt.LONG), ("biHeight", wt.LONG),
                    ("biPlanes", wt.WORD), ("biBitCount", wt.WORD),
                    ("biCompression", wt.DWORD), ("biSizeImage", wt.DWORD),
                    ("biXPelsPerMeter", wt.LONG), ("biYPelsPerMeter", wt.LONG),
                    ("biClrUsed", wt.DWORD), ("biClrImportant", wt.DWORD)]

    bi = BIH()
    bi.biSize = ctypes.sizeof(BIH)
    bi.biWidth, bi.biHeight = w, -h
    bi.biPlanes, bi.biBitCount, bi.biCompression = 1, 32, 0
    buf = ctypes.create_string_buffer(w * h * 4)
    gdi.GetDIBits(mem, bmp, 0, h, buf, ctypes.byref(bi), 0)
    im = Image.frombuffer("RGBA", (w, h), buf, "raw", "BGRA", 0, 1).convert("RGB")
    im.save(out)
    gdi.DeleteObject(bmp)
    gdi.DeleteDC(mem)
    u.ReleaseDC(hwnd, hdc)
    return im.size


def main():
    case = sys.argv[1] if len(sys.argv) > 1 else "diag"
    wait = int(sys.argv[2]) if len(sys.argv) > 2 else 20

    src = open(UI, encoding="utf-8").read()
    tmp = os.path.join(tempfile.gettempdir(), "_real_%s.html" % case)
    open(tmp, "w", encoding="utf-8", newline="").write(
        src.replace("</body>", BOOT.replace("CASE", CASES[case]) + "</body>"))

    env = dict(os.environ)
    env["ADB_TOOL_UITEST_SHOW"] = "1"
    p = subprocess.Popen([EXE, "--uitest", tmp, str(wait * 1000)],
                         cwd=os.path.dirname(EXE), env=env,
                         stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

    hwnd = 0
    for _ in range(40):
        time.sleep(0.4)
        if p.poll() is not None:
            print("进程提前退出 rc=", p.returncode)
            break
        hits = []

        def cb(hw, lp):
            if not u.IsWindowVisible(hw):
                return True
            pid = wt.DWORD()
            u.GetWindowThreadProcessId(hw, ctypes.byref(pid))
            if pid.value == p.pid and u.GetWindowTextLengthW(hw):
                hits.append(hw)
            return True

        u.EnumWindows(ctypes.WINFUNCTYPE(ctypes.c_bool, wt.HWND, wt.LPARAM)(cb), 0)
        if hits:
            hwnd = hits[0]
            break

    if not hwnd:
        print("没找到窗口")
        p.terminate()
        return 1

    time.sleep(3.2)          # WebView2 初始化 + 页面脚本跑完
    os.makedirs(OUTDIR, exist_ok=True)
    out = os.path.join(OUTDIR, "real_%s.png" % case)
    size = grab(hwnd, out)
    print("saved", out, size)

    p.terminate()
    try:
        p.wait(timeout=5)
    except Exception:
        p.kill()
    try:
        os.remove(tmp)
    except Exception:
        pass
    return 0


if __name__ == "__main__":
    sys.exit(main())
