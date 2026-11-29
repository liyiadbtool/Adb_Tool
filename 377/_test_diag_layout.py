"""诊断页布局门禁（第 23 批）—— 守住"卡片消失 / 平铺 / 大留白"三个回归

背景（真实故障，2026-11-30）：
  .diag-scroll 上残留了一条 @media(max-width:1180px){column-count:1}。
  多列容器一旦有**确定高度**，内容装不下时浏览器会向右生成溢出列：
    实测 1076 宽 → .diag-cols 被切成 3 列、宽 3121px，外层 overflow-x:hidden 裁掉，
    表现就是"窄窗口只剩第一行两卡、放大窗口卡又回来了"。
  另外单一两列栅格会让"折叠的短卡"在行内留一大片空白。

本门禁在 3 档窗口宽度断言：
  1. 无横向溢出（scrollWidth <= clientWidth + 1）—— 抓 multicol 复辟
  2. 6 个块全部落在 scrollHeight 内、且宽度没退化成 fit-content
  3. 第一行（结论条 / 连接状态）等高
  4. 同一列内相邻两卡的间距 == gap（12px），没有"行高差"造成的空洞

运行：python 377/_test_diag_layout.py        返回码 0 = 通过
"""
import json
import os
import re
import subprocess
import sys
import tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
UI = os.path.join(ROOT, "adb_log_gui", "webview2", "ui.html")
SHIM = os.path.join(ROOT, "tools", "browser-shim", "msedge.exe")


def _edge():
    if os.path.exists(SHIM):
        return SHIM
    for c in (r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
              r"C:\Program Files\Microsoft\Edge\Application\msedge.exe"):
        if os.path.exists(c):
            return c
    return "msedge.exe"


EDGE = _edge()

PROBE = r"""
<script>
window.chrome = window.chrome || {};
window.chrome.webview = { postMessage: function(){} };
var OUT = {};
function R(el){ var b = el.getBoundingClientRect(); return {x:b.x,y:b.y,w:b.width,h:b.height}; }
setTimeout(function(){
  try{
    var fr = document.querySelector('.frame'); if (fr) fr.classList.add('show');
    switchTab('diag');
    // 数据量取用户截图那档（本机 7 行 / 车机 4 行）
    diagOnLocal({ok:true, rows:[
      {k:'CPU',v:'Intel(R) Xeon(R) CPU E5-2666 v3 @ 2.98GHz'},{k:'内存',v:'16 GB'},
      {k:'系统',v:'Windows 7 旗舰版'},{k:'设备名',v:'User'},
      {k:'分辨率',v:'1920 x 1080（缩放 100%）'},{k:'系统类型',v:'64 位'},
      {k:'存储',v:'C: 200 GB / 可用 87 GB'}], adb:'1.0.41', adbsrc:'PATH'});
    diagOnCar({online:true, got:true, root:false, rootprobed:true, serial:'X',
      rows:[{k:'芯片',v:'RK3588'},{k:'内存',v:'5.8 GB'},
            {k:'存储',v:'23.1 GB / 可用 22.9 GB'},{k:'屏幕分辨率',v:'1920x720'}], res:'1920x720'});

    var sc = document.getElementById('diag-scroll');
    var cols = document.querySelector('.diag-cols');
    OUT.win = {w: innerWidth, h: innerHeight};
    OUT.scroll = {cw: sc.clientWidth, sw: sc.scrollWidth, ch: sc.clientHeight,
                  sh: sc.scrollHeight, padTop: parseFloat(getComputedStyle(sc).paddingTop)};
    var cb = R(cols);
    OUT.cols = {w: cb.w, sw: cols.scrollWidth, cw: cols.clientWidth,
                display: getComputedStyle(cols).display,
                x: cb.x, y: cb.y, h: cb.h};
    OUT.cards = {};
    ['verdict','adb','pc','hist','car','res'].forEach(function(k){
      var el = k === 'verdict' ? document.getElementById('diag-verdict')
                               : document.getElementById('diag-card-' + k);
      if (!el) return;
      OUT.cards[k] = R(el);
    });
    var st = document.querySelectorAll('.diag-stack');
    OUT.stacks = [];
    for (var i = 0; i < st.length; i++){
      var kids = st[i].children, arr = [];
      for (var j = 0; j < kids.length; j++) arr.push(R(kids[j]));
      OUT.stacks.push(arr);
    }
    OUT.gap = parseFloat(getComputedStyle(document.querySelector('.diag-stack')).rowGap) || 0;
    OUT.ok = 1;
  }catch(e){ OUT.err = String(e); }
  var pre = document.createElement('pre'); pre.id='R';
  pre.textContent = JSON.stringify(OUT); document.body.appendChild(pre);
}, 1600);
</script>
"""

SIZES = ["1080,760", "1200,820", "1440,900"]
fails = []
checks = 0


def ok(cond, msg, detail=""):
    global checks
    checks += 1
    if not cond:
        fails.append("%s  %s" % (msg, detail))
        print("  FAIL | %s  %s" % (msg, detail))
    else:
        print("  PASS | %s" % msg)


def run(size):
    src = open(UI, encoding="utf-8").read()
    tmp = os.path.join(ROOT, "377", "_dl_tmp.html")
    open(tmp, "w", encoding="utf-8", newline="").write(
        src.replace("</body>", PROBE + "</body>"))
    p = subprocess.run(
        [EDGE, "--headless=new", "--disable-gpu", "--no-sandbox", "--no-first-run",
         "--no-default-browser-check", "--disable-background-networking",
         "--disable-sync", "--disable-extensions", "--disable-component-update",
         "--force-device-scale-factor=1",
         "--user-data-dir=" + os.path.join(tempfile.gettempdir(), "edgeprof_dl"),
         "--window-size=" + size, "--virtual-time-budget=9000", "--dump-dom",
         "file:///" + tmp.replace("\\", "/")],
        capture_output=True, timeout=240)
    os.remove(tmp)
    dom = p.stdout.decode("utf-8", "replace")
    m = re.search(r'<pre id="R">(.*?)</pre>', dom, re.S)
    if not m:
        return {"err": "没有取到探针结果（脚本异常或页面没起来）"}
    return json.loads(m.group(1))


def main():
    print("== 诊断页布局门禁（3 档宽度）==")
    for size in SIZES:
        d = run(size)
        print("\n-- 窗口 %s  (inner %s)" % (size, d.get("win")))
        if d.get("err") or d.get("error"):
            ok(False, "[%s] 探针执行" % size, d.get("err") or d.get("error"))
            continue
        sc, cols, cards = d["scroll"], d["cols"], d["cards"]
        # 1) 无横向溢出
        ok(sc["sw"] <= sc["cw"] + 1, "[%s] 诊断页无横向溢出（防 multicol 复辟）" % size,
           "scrollW=%s clientW=%s" % (sc["sw"], sc["cw"]))
        # 2) 六个块都在、宽度撑满半列
        half = (cols["cw"] - d["gap"]) / 2.0
        for k in ("verdict", "adb", "pc", "hist", "car", "res"):
            c = cards.get(k)
            ok(bool(c), "[%s] 块 %s 存在" % (size, k))
            if not c:
                continue
            ok(abs(c["w"] - half) <= 2, "[%s] 块 %s 宽度撑满半列" % (size, k),
               "w=%.1f 期望 %.1f" % (c["w"], half))
            inside = (c["x"] >= cols["x"] - 1
                      and c["x"] + c["w"] <= cols["x"] + cols["w"] + 1
                      and c["y"] >= cols["y"] - 1
                      and c["y"] + c["h"] <= cols["y"] + cols["h"] + 1)
            ok(inside, "[%s] 块 %s 完整落在 .diag-cols 内（没被裁/没跑到屏幕外）" % (size, k),
               "card x=%.1f..%.1f y=%.1f..%.1f / cols x=%.1f..%.1f y=%.1f..%.1f"
               % (c["x"], c["x"] + c["w"], c["y"], c["y"] + c["h"],
                  cols["x"], cols["x"] + cols["w"], cols["y"], cols["y"] + cols["h"]))
        # 3) 第一行等高
        ok(abs(cards["verdict"]["h"] - cards["adb"]["h"]) <= 1,
           "[%s] 结论条与连接状态等高" % size,
           "%.1f vs %.1f" % (cards["verdict"]["h"], cards["adb"]["h"]))
        # 4) 同列相邻卡间距 == gap
        for i, stack in enumerate(d["stacks"]):
            for j in range(len(stack) - 1):
                gapv = stack[j + 1]["y"] - (stack[j]["y"] + stack[j]["h"])
                ok(abs(gapv - d["gap"]) <= 1,
                   "[%s] 第%d列 卡%d→卡%d 间距=%.0f" % (size, i + 1, j + 1, j + 2, d["gap"]),
                   "实测 %.1f" % gapv)
    print("\n  诊断页布局：通过 %d / %d" % (checks - len(fails), checks))
    return 0 if not fails else 1


if __name__ == "__main__":
    sys.exit(main())
