# -*- coding: utf-8 -*-
"""给「H5 分组重命名」这批改动拍图（headless），只作人工核对用，不参与门禁。

重点核对三件事：
  1. 分组头多了「改名」按钮后，三个按钮 + 组名 + 计数在窄面板下不挤、不换行；
  2. 点「改名」弹出的还是原来那个自绘弹窗（同宽同高），标题变成「重命名分组」；
  3. 三套主题（深/浅/护眼）下弹窗配色都跟着主题走，不再是原生 prompt 的白框。

用法：python _shot_h5rename.py
产物：docs/shots/h5rename-*.png
"""
import io
import os
import subprocess
import sys
import tempfile

ROOT = os.path.dirname(os.path.abspath(__file__))
UI = os.path.join(ROOT, "adb_log_gui", "webview2", "ui.html")
OUTDIR = os.path.join(ROOT, "docs", "shots")

BR = os.path.join(ROOT, "tools", "chrome-headless-shell", "chrome-headless-shell.exe")

PRE = r"""<script>
window.chrome = { webview: { postMessage: function(){} } };
</script>"""

# (文件名, 主题, 动作)
CASES = [
    ("h5rename-light-list", "light", "list"),
    ("h5rename-light-dlg", "light", "dlg"),
    ("h5rename-dark-dlg", "dark", "dlg"),
    ("h5rename-eye-dlg", "eye", "dlg"),
]

BOOT = u"""
<script>
setTimeout(function(){
  try{
    /* 关掉过渡：否则淡入没走完就截图，整张图发灰 */
    var st=document.createElement('style');
    st.textContent='*,*::before,*::after{transition:none!important;animation:none!important;}';
    document.head.appendChild(st);
    void document.body.offsetWidth;

    applyTheme('%(theme)s');

    var fr=document.getElementById('frame'); if(fr) fr.classList.add('show');
    var sp=document.getElementById('splash'); if(sp){ sp.classList.add('hide'); sp.classList.add('gone'); }

    /* 先切到 H5 页（「文件」页的第四个子视图 fileview-h5，参数是短名 h5）。
       注意顺序：切过去时 h5EnsureInit() 会从 localStorage 重新灌一遍分组，
       所以**必须切完再塞假数据**，否则会被覆盖成空列表。 */
    if (typeof switchTab === 'function') switchTab('file');
    if (typeof fileNavSwitch === 'function') fileNavSwitch('h5');

    /* 造几组数据：一长名组专门看「组名 + 计数 + 三个按钮」会不会挤爆 */
    _h5.groups = [
      { id:'g1', name:'监控', items:[
          {id:'i1', name:'星河埋点云 · 实时看板', url:'https://trace.example.com/dashboard/overview'},
          {id:'i2', name:'Crash 聚合', url:'https://crash.example.com/list'}
      ]},
      { id:'g2', name:'研发平台 · 这个组名故意写得很长很长很长很长很长很长', items:[] },
      { id:'g3', name:'文档', items:[] }
    ];
    h5Render();

    var what = '%(what)s';
    if (what === 'dlg') h5RenameGroup('g1');

    void document.body.offsetWidth;
  }catch(e){ document.title='ERR '+e.message; }
}, 600);
</script>"""


def main():
    os.makedirs(OUTDIR, exist_ok=True)
    src = io.open(UI, encoding="utf-8").read().replace("<head>", "<head>\n" + PRE, 1)
    ok = 0
    for name, theme, what in CASES:
        boot = BOOT % {"theme": theme, "what": what}
        page = src.replace("</body>", boot + "</body>", 1)
        tmp = os.path.join(tempfile.gettempdir(), "h5rename_shot.html")
        io.open(tmp, "w", encoding="utf-8").write(page)
        png = os.path.join(OUTDIR, name + ".png")
        cmd = [BR, "--disable-gpu", "--hide-scrollbars",
               "--window-size=1280,820", "--virtual-time-budget=6000",
               "--screenshot=" + png,
               "--user-data-dir=" + os.path.join(tempfile.gettempdir(), "prof_shot_h5r"),
               "file:///" + tmp.replace("\\", "/")]
        subprocess.run(cmd, capture_output=True, timeout=180)
        exists = os.path.exists(png)
        ok += 1 if exists else 0
        print(("  OK   " if exists else "  FAIL ") + png)
    print("\n  %d / %d 张" % (ok, len(CASES)))
    return 0 if ok == len(CASES) else 1


if __name__ == "__main__":
    sys.exit(main())
