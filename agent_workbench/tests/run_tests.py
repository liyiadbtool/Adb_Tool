# -*- coding: utf-8 -*-
"""阶段二一键验收：协议内核 + 浏览器四段协议 + UI 冒烟 + 样式漂移。

    python agent_workbench/tests/run_tests.py

退出码 0 表示全部通过；任一项失败则非 0。
"""
import os
import re
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
WB = ROOT / "agent_workbench"
TESTS = WB / "tests"


def browser():
    for p in (
        r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
        r"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
        r"C:\Program Files\Google\Chrome\Application\chrome.exe",
        r"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
    ):
        if os.path.exists(p):
            return p
    return shutil.which("msedge") or shutil.which("chrome")


def run(cmd, **kw):
    return subprocess.run(cmd, capture_output=True, text=True,
                          encoding="utf-8", errors="ignore", **kw)


def check(label, ok, detail=""):
    print("[%s] %s%s" % ("PASS" if ok else "FAIL", label,
                         ("  · " + detail) if detail else ""))
    return bool(ok)


def dump_dom(page, budget_ms):
    exe = browser()
    if not exe:
        return None, "找不到 Edge/Chrome"
    tmp = tempfile.mkdtemp(prefix="aw-test-")
    try:
        cp = run([
            exe, "--headless=new", "--disable-gpu", "--no-sandbox",
            "--allow-file-access-from-files", "--force-prefers-reduced-motion",
            "--window-size=1400,1000", "--virtual-time-budget=%d" % budget_ms,
            "--user-data-dir=" + tmp, "--dump-dom", page.as_uri(),
        ], timeout=90)
        return cp.stdout, (cp.stderr or "")[:200]
    finally:
        try:
            shutil.rmtree(tmp, ignore_errors=True)
        except Exception:
            pass


def verdict(html):
    if not html:
        return None
    m = re.search(r'id="verdict"[^>]*data-verdict="([A-Z]+)"[^>]*'
                  r'data-pass="(\d+)"[^>]*data-total="(\d+)"', html)
    if not m:
        return None
    return m.group(1), int(m.group(2)), int(m.group(3))


def bare_colors():
    pat = re.compile(r"#[0-9a-fA-F]{3,8}\b|rgba?\(")
    bad = []
    for name in ("agent.css", "agent.js", "agent-bridge.js", "agent.html"):
        text = (WB / name).read_text(encoding="utf-8")
        n = len(pat.findall(text))
        if n:
            bad.append("%s:%d" % (name, n))
    return bad


def main():
    ok = []
    print("=== 阶段二验收 ===\n")

    # 1. 协议内核
    cp = run(["node", str(TESTS / "bridge.test.js")], cwd=str(ROOT))
    print(cp.stdout.strip())
    ok.append(check("Node 协议内核", cp.returncode == 0,
                    cp.stderr.strip()[:160]))

    # 2. iframe 四段协议（超时/乱序/并发/异常/白名单/重复包）
    dom, err = dump_dom(TESTS / "bridge-browser.html", 15000)
    v = verdict(dom)
    ok.append(check("浏览器四段协议 E2E",
                    v is not None and v[0] == "PASS" and v[1] == v[2],
                    ("%d/%d" % (v[1], v[2])) if v else err))

    # 3. 真实 UI 冒烟
    dom, err = dump_dom(TESTS / "agent-ui-smoke.html", 12000)
    v = verdict(dom)
    ok.append(check("Agent UI 冒烟",
                    v is not None and v[0] == "PASS" and v[1] == v[2],
                    ("%d/%d" % (v[1], v[2])) if v else err))

    # 4. 样式漂移（用户要求的改完必做）
    cp = run([sys.executable, str(ROOT / "tools" / "extract_tokens.py"), "--check"],
             cwd=str(ROOT))
    ok.append(check("tokens/components 未漂移", cp.returncode == 0,
                    (cp.stdout + cp.stderr).strip().splitlines()[-1] if (cp.stdout or cp.stderr) else ""))

    # 5. 硬编码色值
    bad = bare_colors()
    ok.append(check("agent 侧无裸色值", not bad, ", ".join(bad)))

    print("\n总计 %d/%d 通过" % (sum(ok), len(ok)))
    return 0 if all(ok) else 1


if __name__ == "__main__":
    sys.exit(main())
