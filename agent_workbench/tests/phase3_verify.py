# -*- coding: utf-8 -*-
"""阶段三验收：打包清单 + 主界面嵌入态（页签 / iframe / 请求往返 / 主题联动）。

    python agent_workbench/tests/phase3_verify.py

做法：把当前 webview2/ui.html 与 agent_workbench 的文件组装到临时目录
（等价于 build_gui.bat 的落点），用无头浏览器打开并驱动真实 iframe，
结果写到 data-phase3 属性供 --dump-dom 抓取。不修改任何正式文件。
"""
import html
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
WB = ROOT / "agent_workbench"
UI = ROOT / "adb_log_gui" / "webview2" / "ui.html"
BAT = ROOT / "adb_log_gui" / "build_gui.bat"


def browser():
    for p in (
        r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
        r"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
        r"C:\Program Files\Google\Chrome\Application\chrome.exe",
    ):
        if os.path.exists(p):
            return p
    return shutil.which("msedge") or shutil.which("chrome")


def check(label, ok, detail=""):
    print("[%s] %s%s" % ("PASS" if ok else "FAIL", label,
                         ("  · " + detail) if detail else ""))
    return bool(ok)


INJECT = r"""<script>
(function(){
  function wait(ms){ return new Promise(function(r){ setTimeout(r, ms); }); }
  async function run(){
    await wait(700);
    var fr = document.getElementById('frame'), sp = document.getElementById('splash');
    if (fr){ fr.classList.add('show'); fr.classList.remove('v16-in'); }
    if (sp) sp.style.display = 'none';
    try { window.switchTab('agent'); } catch(e){}
    await wait(700);

    var out = {};
    out.tabActive = !!document.querySelector('.tab[data-tab="agent"].active');
    out.pageActive = !!(document.getElementById('page-agent') || {classList:{contains:function(){return false;}}}).classList.contains('active');
    var f = document.getElementById('agent-frame');
    out.iframe = !!f;
    out.hasBridge = !!(f && f.contentWindow && f.contentWindow.AgentBridge);
    if (f && f.contentDocument){
      var d = f.contentDocument;
      await wait(400);
      var inp = d.getElementById('aw-input');
      if (inp){
        inp.value = 'getprop ro.product.model';
        d.getElementById('aw-send').click();
        await wait(700);
        var steps = d.querySelectorAll('#aw-timeline .aw-step');
        var s = steps[steps.length - 1];
        out.stepCount = steps.length;
        out.stepState = s ? s.getAttribute('data-st') : 'none';
        out.stepOut = s ? s.querySelector('.aw-out').textContent.slice(0, 60) : '';
      }
      var r = document.documentElement;
      r.setAttribute('data-theme', 'light');
      r.setAttribute('data-accent', 'red');
      r.setAttribute('data-fsize', 'l');
      try { window.pushThemeToAgent(); } catch(e){ out.themeErr = String(e.message); }
      await wait(500);
      out.agentTheme = f.contentDocument.documentElement.getAttribute('data-theme');
      out.agentAccent = getComputedStyle(f.contentDocument.documentElement)
                          .getPropertyValue('--accent').trim();
      out.parentAccent = getComputedStyle(r).getPropertyValue('--accent').trim();
      out.agentBridgeStats = f.contentWindow.AgentBridge
                              ? f.contentWindow.AgentBridge.stats() : null;
    }
    out.hostStats = window.__agentHostStats ? window.__agentHostStats() : null;
    document.body.setAttribute('data-phase3', JSON.stringify(out));
  }
  run().catch(function(e){
    document.body.setAttribute('data-phase3', JSON.stringify({error: String(e && e.message)}));
  });
})();
</script>
"""


def main():
    ok = []
    print("=== 阶段三验收 ===\n")

    # 1) 打包清单：build_gui.bat 必须从 agent_workbench 复制完整文件集
    bat = BAT.read_text(encoding="utf-8", errors="ignore")
    required = [
        r"..\agent_workbench\agent.html",
        r"..\agent_workbench\agent.css",
        r"..\agent_workbench\agent.js",
        r"..\agent_workbench\agent-bridge.js",
        r"..\agent_workbench\agent_host.js",
        r"..\agent_workbench\gen\tokens.css",
        r"..\agent_workbench\gen\components.css",
        r"internal\gen",
    ]
    missing = [x for x in required if x not in bat]
    ok.append(check("build_gui.bat 打包清单齐全", not missing,
                    "缺 " + ", ".join(missing) if missing else "7 个文件 + gen 目录"))

    # 2) ui.html 只换脚本引用，不引入 webview2 里的实验文件
    ui = UI.read_text(encoding="utf-8")
    ok.append(check("ui.html 引用 agent_host.js",
                    '<script src="agent_host.js"></script>' in ui and
                    '<script src="agent.js"></script>' not in ui))

    # 3) 组装临时预览目录
    exe = browser()
    if not exe:
        print("[FAIL] 找不到 Edge/Chrome")
        return 1
    tmp = Path(tempfile.mkdtemp(prefix="aw-phase3-"))
    try:
        (tmp / "gen").mkdir(exist_ok=True)
        shutil.copyfile(str(UI), str(tmp / "ui.html"))
        for name in ("agent.html", "agent.css", "agent.js",
                     "agent-bridge.js", "agent_host.js"):
            shutil.copyfile(str(WB / name), str(tmp / name))
        for name in ("tokens.css", "components.css"):
            shutil.copyfile(str(WB / "gen" / name), str(tmp / "gen" / name))

        src = (tmp / "ui.html").read_text(encoding="utf-8")
        pos = src.rfind("</body>")
        assert pos > 0
        (tmp / "ui.html").write_text(src[:pos] + INJECT + src[pos:], encoding="utf-8")

        cp = subprocess.run([
            exe, "--headless=new", "--disable-gpu", "--no-sandbox",
            "--allow-file-access-from-files", "--force-prefers-reduced-motion",
            "--hide-scrollbars", "--window-size=1440,900",
            "--virtual-time-budget=15000", "--user-data-dir=" + str(tmp / "profile"),
            "--dump-dom", (tmp / "ui.html").as_uri(),
        ], capture_output=True, text=True, encoding="utf-8", errors="ignore", timeout=120)
        m = re.search(r'data-phase3="([^"]*)"', cp.stdout)
        if not m:
            ok.append(check("浏览器嵌入态自检", False, "未拿到 data-phase3"))
        else:
            data = json.loads(html.unescape(m.group(1)))
            print("  采集数据:", json.dumps(data, ensure_ascii=False)[:400])
            ok.append(check("页签 + iframe 就位",
                            data.get("tabActive") and data.get("pageActive") and
                            data.get("iframe") and data.get("hasBridge"),
                            "tab=%s page=%s bridge=%s" % (
                                data.get("tabActive"), data.get("pageActive"),
                                data.get("hasBridge"))))
            ok.append(check("请求经父页往返成功",
                            data.get("stepState") == "done" and
                            "getprop" in (data.get("stepOut") or ""),
                            "st=%s out=%s" % (data.get("stepState"),
                                              data.get("stepOut"))))
            ok.append(check("主题联动到 iframe",
                            data.get("agentTheme") == "light" and
                            data.get("agentAccent") == data.get("parentAccent"),
                            "theme=%s agent=%s parent=%s" % (
                                data.get("agentTheme"), data.get("agentAccent"),
                                data.get("parentAccent"))))
            hs = data.get("hostStats") or {}
            ok.append(check("宿主桥统计有转发记录",
                            hs.get("req", 0) >= 1 and hs.get("res", 0) >= 1,
                            "req=%s res=%s stub=%s csharp=%s" % (
                                hs.get("req"), hs.get("res"),
                                hs.get("stub"), hs.get("csharp"))))
    finally:
        try:
            shutil.rmtree(tmp, ignore_errors=True)
        except Exception:
            pass

    print("\n总计 %d/%d 通过" % (sum(ok), len(ok)))
    return 0 if all(ok) else 1


if __name__ == "__main__":
    sys.exit(main())
