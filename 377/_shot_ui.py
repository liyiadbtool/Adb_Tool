"""UI 局部截图（设置面板 / 信息弹窗 / 诊断页）—— 第 23 批验证

用法：python 377/_shot_ui.py
输出：377/_out/ui_<case>.png
"""
import json
import os
import re
import subprocess
import tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
UI = os.path.join(ROOT, "adb_log_gui", "webview2", "ui.html")
OUTDIR = os.path.join(ROOT, "377", "_out")
EDGE = r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
if not os.path.exists(EDGE):
    EDGE = r"C:\Program Files\Microsoft\Edge\Application\msedge.exe"

HEAD = r"""
<script>
window.chrome = window.chrome || {};
window.chrome.webview = { postMessage: function(){} };
setTimeout(function(){
  try{
    var fr = document.querySelector('.frame'); if (fr) fr.classList.add('show');
    var sp = document.querySelector('.splash'); if (sp) sp.classList.add('gone');
    CASE();
  }catch(e){
    var d = document.createElement('div'); d.id='ERR';
    d.style.cssText='position:fixed;left:0;top:0;z-index:9999;background:#f00;color:#fff;font:12px monospace;padding:4px';
    d.textContent = 'JS ERROR: ' + e; document.body.appendChild(d);
  }
}, 1200);
function closeMask(id){ var m=document.getElementById(id); if(m) m.style.display='none'; }
"""

CASES = {
    "settings": r"""
      switchTab('cmd'); toggleSettings();
      renderPathInfo();
      var b = document.querySelector('.set-body'); if (b) b.scrollTop = 99999;
    """,
    "infocard": r"""
      switchTab('cmd');
      openInfoCard({name:'应用商店环境切换手顺',
        steps:['打开应用商店，直接在搜索框里搜索',
               '进入测试环境：输入 xztest2023',
               '退出测试环境：输入 endtest'],
        note:'搜索测试环境后，应用商店会自动关闭；手动重新打开一次，就是测试环境了。'});
    """,
    "diag": r"""
      switchTab('diag');
      diagOnLocal({ok:true, rows:[
        {k:'CPU',v:'Intel(R) Xeon(R) CPU E5-2666 v3 @ 2.98GHz'},
        {k:'内存',v:'16 GB'},{k:'系统',v:'Windows 7 旗舰版'},{k:'设备名',v:'User'},
        {k:'分辨率',v:'1920 x 1080（缩放 100%）'},{k:'系统类型',v:'64 位'},
        {k:'存储',v:'C: 200 GB / 可用 87 GB'}], adb:'1.0.41', adbsrc:'PATH'});
      diagOnCar({online:true, got:true, root:false, rootprobed:true, serial:'X',
        rows:[{k:'芯片',v:'RK3588'},{k:'内存',v:'5.8 GB'},
              {k:'存储',v:'23.1 GB / 可用 22.9 GB'},{k:'屏幕分辨率',v:'1920x720'}], res:'1920x720'});
    """,
}


def run(case, size="1200,820"):
    probe = HEAD.replace("CASE();", CASES[case]) + "</script>"
    src = open(UI, encoding="utf-8").read()
    tmp = os.path.join(ROOT, "377", "_shot_tmp.html")
    open(tmp, "w", encoding="utf-8", newline="").write(
        src.replace("</body>", probe + "</body>"))
    png = os.path.join(OUTDIR, "ui_%s.png" % case)
    p = subprocess.run(
        [EDGE, "--headless=new", "--disable-gpu", "--no-sandbox",
         "--no-first-run", "--no-default-browser-check",
         "--disable-background-networking", "--disable-sync",
         "--disable-extensions", "--disable-component-update",
         "--force-device-scale-factor=1",
         "--user-data-dir=" + os.path.join(tempfile.gettempdir(), "edgeprof_shotui"),
         "--window-size=" + size, "--virtual-time-budget=8000",
         "--screenshot=" + png, "file:///" + tmp.replace("\\", "/")],
        capture_output=True, timeout=240)
    os.remove(tmp)
    print(case, "->", png, os.path.getsize(png) if os.path.exists(png) else "MISSING")


if __name__ == "__main__":
    os.makedirs(OUTDIR, exist_ok=True)
    for c in ("settings", "infocard", "diag"):
        run(c, "1200,860" if c == "settings" else "1200,820")
