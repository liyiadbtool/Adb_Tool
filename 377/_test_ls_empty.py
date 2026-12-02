# -*- coding: utf-8 -*-
"""终端「空结果」不能报故障 —— 回归守卫（2026-12-02 用户反馈后加的）

背景：用户截图里设备明明在线，执行 `ls /data/anr` 却报
「× 查询失败：设备连接中断」，并质疑"这不是解决过的问题吗"。
根因是 LsRender 先判 IsNullOrEmpty(outStr) 就定罪，空目录（rc==0，
完全正常）被当成断连。

本脚本守 4 条：
    ① ls 空目录     → 不许出现"设备连接中断"，且 rc=0
    ② ls 不存在的路径 → 必须是"路径不存在"，不许甩锅断连
    ③ cd 不存在的路径 → 必须是"目录不存在"，不许甩锅断连
    ④ ls 符号链接目录（/sdcard）→ 有内容就必须列出来，不许显示（空）

用法：python _test_ls_empty.py
退出码：0 通过，1 失败，2 无设备（跳过）
"""
import os
import re
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "adb_log_gui", "dist", "adb_Tool.exe")
ADB = os.path.join(ROOT, "platform-tools", "adb.exe")

ENV = dict(os.environ)
# git-bash/MSYS 会把 /data/anr 改写成 D:/data/anr，必须关掉路径转换
ENV["MSYS_NO_PATHCONV"] = "1"
ENV["MSYS2_ARG_CONV_EXCL"] = "*"

BAD = "设备连接中断"


def shot(cmd):
    """跑一条终端命令，返回（输出正文, rc）"""
    p = subprocess.run([EXE, "--exec", cmd], capture_output=True,
                       timeout=180, env=ENV)
    text = (p.stdout or b"").decode("utf-8", "replace")
    m = re.search(r"^### rc=(-?\d+)\s*$", text, re.M)
    rc = int(m.group(1)) if m else None
    body = text.split("### " + cmd, 1)[-1]
    body = re.sub(r"^### rc=-?\d+\s*$", "", body, flags=re.M)
    return body, rc


def has_device():
    try:
        p = subprocess.run([ADB, "devices"], capture_output=True,
                           timeout=20, env=ENV)
        out = (p.stdout or b"").decode("utf-8", "replace")
    except Exception:
        return False
    return bool(re.search(r"^\S+\s+device\s*$", out, re.M))


def main():
    if not os.path.isfile(EXE):
        print("找不到 exe：%s（先跑 build_gui.bat）" % EXE)
        return 1
    if not has_device():
        print("SKIP 没有在线设备")
        return 2

    fails = []

    # ① 空目录：/data/anr 在车机上通常是空的且可读
    body, rc = shot("ls /data/anr")
    if BAD in body:
        fails.append("ls /data/anr 又报断连：%s" % body.strip()[:120])
    elif rc != 0:
        fails.append("ls /data/anr rc=%s（空目录应为 0）" % rc)
    elif "空" not in body:
        fails.append("ls /data/anr 没有给出（空）说明：%s" % body.strip()[:120])

    # ② 路径不存在 → 必须归到"路径不存在"
    body, rc = shot("ls /data/__no_such_dir_377__")
    if BAD in body:
        fails.append("不存在的路径被甩锅成断连：%s" % body.strip()[:120])
    elif "不存在" not in body:
        fails.append("不存在的路径文案不对：%s" % body.strip()[:120])

    # ③ cd 不存在 → "目录不存在"
    body, rc = shot("cd /data/__no_such_dir_377__")
    if BAD in body:
        fails.append("cd 不存在的路径被甩锅成断连：%s" % body.strip()[:120])
    elif "不存在" not in body:
        fails.append("cd 不存在的路径文案不对：%s" % body.strip()[:120])

    # ④ 符号链接目录（不带尾斜杠也要能列）
    body, rc = shot("ls /sdcard")
    if BAD in body:
        fails.append("ls /sdcard 报断连：%s" % body.strip()[:120])
    else:
        raw = subprocess.run([ADB, "shell", "ls -1 /sdcard/ 2>/dev/null | wc -l"],
                             capture_output=True, timeout=60, env=ENV)
        try:
            n = int((raw.stdout or b"").decode("utf-8", "replace").strip() or 0)
        except ValueError:
            n = 0
        if n > 0 and re.search(r"（空）", body):
            fails.append("ls /sdcard 设备上有 %d 项，界面却显示（空）" % n)

    if fails:
        for f in fails:
            print("FAIL " + f)
        return 1
    print("PASS 空目录/不存在路径/符号链接 三类结果都归位（无断连误报）")
    return 0


if __name__ == "__main__":
    sys.exit(main())
