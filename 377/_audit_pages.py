# -*- coding: utf-8 -*-
"""
逐页截图 + 量测（UI 审计用，只读不改）
====================================================================
对 ui.html 的每个一级页面：切过去 → 截图 → 量关键尺寸。

输出：
  377/_audit/<page>.png      整页截图（1400x900 视口）
  377/_audit/_metrics.json   每页的量测结果

为什么用注入而不是真窗口：
  PrintWindow 要连设备、要等 splash，抓到常是遮罩；
  而我们查的是"纯前端布局"，直接渲染+切页最干净。
"""
import io
import json
import os
import re
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
UI = os.path.join(ROOT, "adb_log_gui", "webview2", "ui.html")
OUT_DIR = os.path.join(HERE, "_audit")

EDGE_CANDIDATES = [
    r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
    r"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
]

PAGES = ["quick", "cmd", "file", "monkey", "diag"]

# 注入脚本：隐藏 splash、显示 frame、切页、量测
INJECT_TMPL = r"""
<script>
(function(){
  var PAGE = "__PAGE__";
  function boot(){
    try{
      var sp = document.getElementById('splash'); if (sp) sp.style.display = 'none';
      var fr = document.getElementById('frame') || document.querySelector('.frame');
      if (fr){ fr.classList.add('show'); fr.style.opacity='1'; fr.style.visibility='visible'; }
    }catch(e){}
    try{ switchTab(PAGE); }catch(e){ window.__tabErr = String(e); }

    setTimeout(function(){
      var r = { page: PAGE, err: window.__tabErr || null };

      // 当前可见的 .page
      var vis = null, pgs = document.querySelectorAll('.page');
      for (var i=0;i<pgs.length;i++){
        var cs = getComputedStyle(pgs[i]);
        if (cs.display !== 'none') { vis = pgs[i]; r.pageId = pgs[i].id; break; }
      }
      r.pageCount = pgs.length;
      if (vis){
        var b = vis.getBoundingClientRect();
        r.w = Math.round(b.width); r.h = Math.round(b.height);

        // 滚动容器是否横向溢出
        var sc = vis.querySelector('.quick-scroll, .diag-scroll, .logbox, .fs-list, .mk-list, .filenav-body') || vis;
        r.scrollW = sc.scrollWidth; r.clientW = sc.clientWidth;
        r.hOverflow = sc.scrollWidth > sc.clientWidth + 1;

        // 有多少元素被裁（宽度不足 / 文字截断）
        var clipped = 0, hidden = 0, tiny = 0;
        var all = vis.querySelectorAll('*');
        for (var j=0;j<all.length;j++){
          var e = all[j], cs2 = getComputedStyle(e);
          if (cs2.display === 'none' || cs2.visibility === 'hidden') { hidden++; continue; }
          var eb = e.getBoundingClientRect();
          if (eb.width === 0 || eb.height === 0) continue;
          if (eb.right > b.right + 2 || eb.left < b.left - 2) clipped++;
          if (parseFloat(cs2.fontSize) < 10 && (e.textContent||'').trim().length > 1) tiny++;
        }
        r.clipped = clipped; r.hidden = hidden; r.tinyFont = tiny;

        // 可见文字节点数（密度粗量）
        var txt = (vis.innerText || '');
        r.textLen = txt.length;
        r.lines = txt.split('\n').filter(function(x){return x.trim();}).length;

        // 字号分布
        var fs = {};
        for (var k=0;k<all.length;k++){
          var e2 = all[k];
          if (!(e2.textContent||'').trim()) continue;
          var st = getComputedStyle(e2);
          if (st.display === 'none') continue;
          var key = st.fontSize;
          fs[key] = (fs[key]||0)+1;
        }
        r.fontSizes = fs;

        // 卡片/块数量（判断密度）
        r.cards = vis.querySelectorAll('.qcard, .diag-card, .mk-panel, .fs-pane, .tt-box, .cast-panel, .vr-panel').length;
      }
      var pre=document.createElement('pre'); pre.id='AUDIT'; pre.style.display='none';
      pre.textContent = JSON.stringify(r); document.body.appendChild(pre);
    }, 900);
  }
  if (document.readyState === 'complete') boot();
  else addEventListener('load', boot);
})();
</script>
"""


def find_edge():
    for p in EDGE_CANDIDATES:
        if os.path.exists(p):
            return p
    sys.exit("找不到 Edge")


def main():
    if not os.path.isdir(OUT_DIR):
        os.makedirs(OUT_DIR)

    src = io.open(UI, encoding="utf-8").read()
    edge = find_edge()
    metrics = []

    for page in PAGES:
        inject = INJECT_TMPL.replace("__PAGE__", page)
        probe = os.path.join(os.path.dirname(UI), "_audit_%s.html" % page)
        io.open(probe, "w", encoding="utf-8", newline="").write(
            src.replace("</body>", inject + "</body>"))

        png = os.path.join(OUT_DIR, "%s.png" % page)
        dom_out = os.path.join(OUT_DIR, "_dom_%s.html" % page)
        try:
            cmd = [
                edge, "--headless=new", "--disable-gpu", "--no-sandbox",
                "--allow-file-access-from-files",
                "--user-data-dir=" + os.path.join(os.environ.get("TEMP", "."), "edgeprof_audit"),
                "--window-size=1400,900",
                "--virtual-time-budget=9000",
                "--screenshot=" + png,
                "--dump-dom",
                "file:///" + probe.replace("\\", "/"),
            ]
            r = subprocess.run(cmd, capture_output=True, timeout=180)
            dom = r.stdout.decode("utf-8", "replace")
            io.open(dom_out, "w", encoding="utf-8", newline="").write(dom)
            m = re.search(r'<pre id="AUDIT"[^>]*>(.*?)</pre>', dom, re.S)
            if m:
                d = json.loads(m.group(1))
                metrics.append(d)
                print("[%s] %s  %sx%s  裁切=%s 横溢=%s 字号款=%s"
                      % (page, d.get("pageId"), d.get("w"), d.get("h"),
                         d.get("clipped"), d.get("hOverflow"),
                         len(d.get("fontSizes") or {})))
            else:
                print("[%s] 量测未返回（截图已出）" % page)
        finally:
            if os.path.exists(probe):
                os.remove(probe)

    io.open(os.path.join(OUT_DIR, "_metrics.json"), "w", encoding="utf-8", newline="").write(
        json.dumps(metrics, ensure_ascii=False, indent=1))
    print("\n输出目录:", OUT_DIR)


if __name__ == "__main__":
    main()
