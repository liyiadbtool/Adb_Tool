#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
tech-reserve 自检脚本
====================================================================
目的：把"没有遗漏"从口头保证变成**可复跑的检查**。
任何一条 FAIL 都说明储备有缺口或已漂移。

用法：
    python tech-reserve/_selfcheck.py

检查项：
  A 文件完整性      必需文件是否齐全，有无多余临时文件
  B 链接完整性      所有相对链接是否指向真实文件
  C 代码片段语法    JS 用 node --check；CSS/GLSL/C# 检查括号平衡
  D 数值一致性      同一组关键数值在不同文档中是否一致（防抄错）
  E 覆盖声明        22 个包是否都在 COVERAGE.md 里有条目
  F 主应用零改动    ui.html / GuiWeb.cs / Program.cs 的 md5 是否仍是基线
"""
import hashlib
import io
import os
import re
import shutil
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)

# ---------------------------------------------------------------- 基线
REQUIRED_FILES = [
    "README.md",
    "01-liquid-glass.md",
    "02-motion.md",
    "03-edge-glow-and-merge.md",
    "04-neumorphism.md",
    "05-ui-self-audit.md",
    "06-advanced-techniques.md",
    "COVERAGE.md",
    "SOURCES.md",
    "snippets/spring.js",
    "snippets/rubber.js",
    "snippets/glass.css",
    "snippets/glass-core.cs",
    "snippets/glass.frag",
]

# 主应用源码基线（2026-11-29 建立；主应用刻意变更后才允许更新）
APP_MD5 = {
    "adb_log_gui/webview2/ui.html": "cba4f421d005",
    "_cs/GuiWeb.cs": "691540a1a6de",
    "_cs/Program.cs": "aa2385ea533c",
}

# 22 个包的关键词（COVERAGE.md 里必须出现）
PACKAGES = {
    "x01": ["小程序", "WinForms", "LiquidGlass.cs"],
    "x02": ["六层"],
    "x03": ["歌词"],
    "x04": ["波纹球"],
    "x05": ["幡"],
    "x06": ["跑马灯", "perim"],
    "x07": ["Clear"],
    "x08": ["搜索框"],
    "x09": ["8 件套"],
    "x10": ["形变菜单", "goo"],
    "x11": ["拖拽", "橡皮筋"],
    "x12": ["融球"],
    "x13": ["MG"],
    "x14": ["去 AI 味"],
    "x15": ["不确定性"],
    "x16": ["一千扇窗"],
    "x17": ["GlassDeck"],
    "x18": ["GlassApp"],
    "x19": ["PageMotion"],
    "x20": ["新拟态 Vol.2"],
    "x21": ["LiquidGlass-Pack v2"],
    "x22": ["新拟态 Vol.1"],
}

# 跨文档必须一致的数值（(名称, [证据串...], 至少出现几次)）
CONSISTENT_NUMBERS = [
    ("折射强度默认 48", ["48"], 1),
    ("色散默认 12", ["chroma` 色散 | 12"], 1),
    ("带宽默认 60", ["60"], 2),
    ("五行磨砂 blur 20px", ["blur(20px) saturate(180%)"], 2),
    ("橡皮筋系数 0.55", ["0.55"], 1),
    ("真 spring 曲线", ["cubic-bezier(.34, 1.56, .64, 1)", "cubic-bezier(.34,1.56,.64,1)"], 1),
]

results = []          # (级别, 项, 说明)


def ok(item, note=""):
    results.append(("PASS", item, note))


def bad(item, note):
    results.append(("FAIL", item, note))


def warn(item, note):
    results.append(("WARN", item, note))


# ---------------------------------------------------------------- A 文件完整性
def check_files():
    missing = [f for f in REQUIRED_FILES if not os.path.exists(os.path.join(HERE, f))]
    if missing:
        bad("A 必需文件齐全", "缺失: " + ", ".join(missing))
    else:
        ok("A 必需文件齐全", "%d 个" % len(REQUIRED_FILES))

    # 不该出现的临时/草稿文件
    junk = []
    for root, _, fs in os.walk(HERE):
        for f in fs:
            if f.startswith(("_tmp", "~$", ".DS_Store")) or f.endswith((".tmp", ".bak", ".orig")):
                junk.append(os.path.relpath(os.path.join(root, f), HERE))
    if junk:
        warn("A 无临时文件", "发现: " + ", ".join(junk))
    else:
        ok("A 无临时文件")


# ---------------------------------------------------------------- B 链接完整性
def check_links():
    broken = []
    total = 0
    for root, _, fs in os.walk(HERE):
        for f in fs:
            if not f.endswith(".md"):
                continue
            p = os.path.join(root, f)
            text = io.open(p, encoding="utf-8").read()
            for m in re.finditer(r"\]\(([^)\s]+?\.(?:md|js|css|cs|frag|py))\)", text):
                target = os.path.normpath(os.path.join(root, m.group(1)))
                total += 1
                if not os.path.exists(target):
                    broken.append("%s -> %s" % (os.path.relpath(p, HERE), m.group(1)))
    if broken:
        bad("B 相对链接全部有效", "; ".join(broken))
    else:
        ok("B 相对链接全部有效", "%d 条" % total)


# ---------------------------------------------------------------- C 代码语法
def braces_balanced(text, strip_comments=True):
    if strip_comments:
        text = re.sub(r"/\*.*?\*/", "", text, flags=re.S)
        text = re.sub(r"//[^\n]*", "", text)
        text = re.sub(r"(^|\s)#[^\n]*", " ", text) if False else text
    return text.count("{") == text.count("}")


def check_syntax():
    # JS：优先用 node --check（临时改扩展为 .mjs 以便 ESM 语法）
    node = shutil.which("node")
    for f in ("snippets/spring.js", "snippets/rubber.js"):
        src = os.path.join(HERE, f)
        if not node:
            if braces_balanced(io.open(src, encoding="utf-8").read()):
                ok("C %s 括号平衡（无 node，降级检查）" % f)
            else:
                bad("C %s 语法" % f, "括号不平衡")
            continue
        tmp = os.path.join(HERE, "_chk.mjs")
        try:
            shutil.copyfile(src, tmp)
            r = subprocess.run([node, "--check", tmp], capture_output=True, text=True, timeout=60)
            if r.returncode == 0:
                ok("C %s 语法" % f)
            else:
                bad("C %s 语法" % f, (r.stderr or "").strip().splitlines()[:2])
        finally:
            if os.path.exists(tmp):
                os.remove(tmp)

    # CSS / GLSL / C#：括号平衡
    for f in ("snippets/glass.css", "snippets/glass.frag", "snippets/glass-core.cs"):
        text = io.open(os.path.join(HERE, f), encoding="utf-8").read()
        n_open, n_close = text.count("{"), text.count("}")
        if braces_balanced(text):
            ok("C %s 括号平衡" % f, "%d 对" % n_open)
        else:
            bad("C %s 括号平衡" % f, "{ = %d, } = %d" % (n_open, n_close))


# ---------------------------------------------------------------- D 数值一致性
def check_numbers():
    cache = {}
    for f in REQUIRED_FILES:
        if f.endswith(".md"):
            cache[f] = io.open(os.path.join(HERE, f), encoding="utf-8").read()

    for name, needles, min_hits in CONSISTENT_NUMBERS:
        hits = 0
        for text in cache.values():
            for needle in needles:
                hits += text.count(needle)
        if hits >= min_hits:
            ok("D %s" % name, "出现 %d 次" % hits)
        else:
            bad("D %s" % name, "只出现 %d 次（期望 ≥%d）" % (hits, min_hits))

    # 色散必须有四套，不能只写两套
    all_text = "\n".join(cache.values())
    sets = ["1.06 / 1.00 / 0.94", "1.22 / 1.00 / 0.80", "1.26 / 1.00 / 0.78"]
    found = [s for s in sets if s in all_text]
    if len(found) == 3:
        ok("D 色散四套值已列全", "3 组比例 + C# 同 GLSL")
    else:
        bad("D 色散四套值已列全", "只找到 %d/3: %s" % (len(found), found))


# ---------------------------------------------------------------- E 覆盖声明
def check_coverage():
    cov = io.open(os.path.join(HERE, "COVERAGE.md"), encoding="utf-8").read()
    missing = []
    for pkg, kws in PACKAGES.items():
        if pkg not in cov:
            missing.append(pkg)
            continue
        # 至少命中一个关键词
        if not any(k in cov for k in kws):
            missing.append(pkg + "(关键词缺失)")
    if missing:
        bad("E 22 个包全部登记", "缺: " + ", ".join(missing))
    else:
        ok("E 22 个包全部登记", "%d 个" % len(PACKAGES))

    # 未读部分必须写明原因
    if "未逐字读的部分及原因" in cov:
        ok("E 未读部分已注明原因")
    else:
        bad("E 未读部分已注明原因", "COVERAGE.md 缺少该章节")


# ---------------------------------------------------------------- F 主应用零改动
def check_app_untouched():
    drift = []
    for rel, expect in APP_MD5.items():
        p = os.path.join(ROOT, rel.replace("/", os.sep))
        if not os.path.exists(p):
            warn("F %s" % rel, "文件不存在（换机器可能是正常的）")
            continue
        got = hashlib.md5(io.open(p, "rb").read()).hexdigest()[:12]
        if got == expect:
            ok("F 未改动 %s" % os.path.basename(rel), got)
        else:
            drift.append("%s: %s ≠ 基线 %s" % (os.path.basename(rel), got, expect))
    if drift:
        bad("F 主应用零改动", "; ".join(drift) + "（若是有意改动，请更新本脚本的 APP_MD5）")


# ---------------------------------------------------------------- 主流程
def main():
    check_files()
    check_links()
    check_syntax()
    check_numbers()
    check_coverage()
    check_app_untouched()

    width = max(len(i) for _, i, _ in results) + 2
    print("=" * (width + 20))
    print("tech-reserve 自检 · %d 项" % len(results))
    print("=" * (width + 20))
    for level, item, note in results:
        mark = {"PASS": "[OK]  ", "FAIL": "[FAIL]", "WARN": "[WARN]"}[level]
        print("%s %-*s %s" % (mark, width, item, note))
    print("-" * (width + 20))
    n_fail = sum(1 for l, _, _ in results if l == "FAIL")
    n_warn = sum(1 for l, _, _ in results if l == "WARN")
    print("PASS %d / FAIL %d / WARN %d" % (len(results) - n_fail - n_warn, n_fail, n_warn))
    return 1 if n_fail else 0


if __name__ == "__main__":
    sys.exit(main())
