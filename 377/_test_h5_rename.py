# -*- coding: utf-8 -*-
"""H5 分组重命名 —— 真实 WebView2 回归（2026-12-01）。

为什么再写一份（`_test_ui_behavior.py` 里已有 H26 那套）：
  那套跑的是 chrome-headless + 磁盘上的 ui.html；这一套跑的是**打好的
  adb_Tool.exe 里嵌进资源的 ui.html + 真 WebView2**。
  两者验证的东西不一样 —— 后者能抓住"改了源文件但包里还是旧资源"、
  "WebView2 里某个 API 不存在"这类只在真壳子里出现的问题。

断言链路（用户验收标准：「分组不能重命名，要增加下重命名功能」）：
  点分组头的「改名」→ 弹窗标题变「重命名分组」+ 预填旧名
  → 改成新名提交 → 数据改了 / 界面重渲染了 / 弹窗关了 / 组 id 和条目没动
  → 重名被拦 / 空名被拦
  → 原来的「+ 添加分组」没被改名模式污染（同一弹窗两用）

用法：python _test_h5_rename.py
退出码：0 通过，1 失败
"""
import json
import os
import re
import subprocess
import sys
import tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
UI = os.path.join(ROOT, "adb_log_gui", "webview2", "ui.html")
EXE = os.path.join(ROOT, "adb_log_gui", "dist", "adb_Tool.exe")

PROBE = """
<pre id="RESULT">pending</pre>
<script>
var R = { steps: [] };
function put(k, v){ R[k] = v; }
setTimeout(function(){
  try{
    switchTab('file');
    if (typeof fileNavSwitch === 'function') fileNavSwitch('h5');
    /* 切过去时 h5EnsureInit() 会从 localStorage 灌数据，塞假数据必须在它之后 */
    _h5.groups = [
      { id:'g1', name:'监控', items:[{id:'i1', name:'看板', url:'http://a'}] },
      { id:'g2', name:'文档', items:[] }
    ];
    h5Render();
  }catch(e){ R.boot = String(e); }
}, 900);

setTimeout(function(){
  try{
    var gm = document.getElementById('h5g-mask');
    var gt = document.getElementById('h5g-title');
    var gn = document.getElementById('h5g-name');
    var ge = document.getElementById('h5g-err');

    /* 1) 分组头里找「改名」按钮并点它 */
    var head = document.querySelector('.h5-group .h5-ghead');
    var rb = null;
    if (head){
      var bs = head.querySelectorAll('.h5-gact');
      for (var i = 0; i < bs.length; i++)
        if ((bs[i].textContent || '').trim() === '改名') rb = bs[i];
    }
    put('btn', !!rb);
    if (rb) rb.click();
    put('maskOpen', gm.style.display === 'flex');
    put('titleRename', (gt.textContent || '') === '重命名分组');
    put('prefill', gn.value === '监控');

    /* 2) 正常改名 */
    gn.value = '监控中心';
    h5AddGroupCommit();
    put('dataName', _h5.groups[0].name);
    put('sameId', _h5.groups[0].id === 'g1');
    put('items', (_h5.groups[0].items || []).length);
    put('count', _h5.groups.length);
    put('maskClosed', gm.style.display === 'none');
    put('domName', (document.querySelector('.h5-gname') || {}).textContent);
    put('editCleared', _h5.editGid === '');

    /* 3) 重名 / 空名必须拦住 */
    h5RenameGroup('g1');
    gn.value = '文档';
    h5AddGroupCommit();
    put('dupBlocked', _h5.groups[0].name === '监控中心' && (ge.textContent || '') === '已有同名分组');
    gn.value = '  ';
    h5AddGroupCommit();
    put('emptyBlocked', _h5.groups[0].name === '监控中心' && (ge.textContent || '') === '分组名不能为空');
    h5AddGroupClose();

    /* 4) 同一弹窗的新建分支没坏 */
    h5AddGroup();
    put('addTitle', (gt.textContent || '') === '添加分组');
    put('addEmpty', gn.value === '');
    gn.value = '新分组';
    h5AddGroupCommit();
    put('addWorks', _h5.groups.length === 3 && _h5.groups[2].name === '新分组');

    /* 收尾：别把测试数据留下 */
    try { localStorage.removeItem(H5_KEY); } catch(e0){}
    _h5.groups = []; h5Render();
  }catch(e){ R.error = String(e); }
  document.getElementById('RESULT').textContent = JSON.stringify(R);
}, 2400);
</script>
"""

EXPECT = [
    ("btn", True, "分组头有「改名」按钮"),
    ("maskOpen", True, "点改名后弹窗打开"),
    ("titleRename", True, "弹窗标题变成「重命名分组」"),
    ("prefill", True, "输入框预填旧名"),
    ("dataName", "监控中心", "改名写回数据"),
    ("sameId", True, "改名不改组 id"),
    ("items", 1, "改名不动组内条目"),
    ("count", 2, "改名不新增分组"),
    ("maskClosed", True, "提交后弹窗关闭"),
    ("domName", "监控中心", "界面重渲染出新名"),
    ("editCleared", True, "提交后退出改名模式"),
    ("dupBlocked", True, "改成其它分组的名被拦住"),
    ("emptyBlocked", True, "空名被拦住"),
    ("addTitle", True, "点添加分组时标题回到「添加分组」"),
    ("addEmpty", True, "添加分组时输入框是空的"),
    ("addWorks", True, "添加分组仍正常工作"),
]


def main():
    if not os.path.isfile(EXE):
        print("找不到 exe：%s" % EXE)
        return 1
    html = open(UI, encoding="utf-8").read()
    tmp = os.path.join(tempfile.gettempdir(), "_probe_h5_rename.html")
    open(tmp, "w", encoding="utf-8", newline="\n").write(html.replace("</body>", PROBE + "</body>"))

    try:
        out = subprocess.run([EXE, "--uitest", tmp, "4600"],
                             capture_output=True, timeout=120)
        text = (out.stdout or b"").decode("utf-8", "replace").strip().splitlines()
        line = text[-1].strip() if text else ""
    finally:
        try:
            subprocess.run(["taskkill", "/F", "/IM", "adb_Tool.exe"],
                           capture_output=True, timeout=15)
        except Exception:
            pass
        try:
            os.remove(tmp)
        except Exception:
            pass

    if not line.startswith("{"):
        print("FAIL 没有拿到探针结果：%r" % line[:160])
        return 1

    m = re.search(r"\{.*\}", line)          # 输出后面可能带 BOM/其他字符
    raw = m.group(0) if m else line
    try:
        r = json.loads(raw)
    except Exception as e:
        print("FAIL 结果不是 JSON：%s" % e)
        return 1

    if r.get("error") or r.get("boot"):
        print("FAIL 探针抛异常：%s" % (r.get("error") or r.get("boot")))
        return 1

    bad = []
    for key, want, label in EXPECT:
        if r.get(key) != want:
            bad.append("%s（期望 %r，实际 %r）" % (label, want, r.get(key)))
    if bad:
        print("FAIL %d 项：" % len(bad))
        for b in bad:
            print("  - " + b)
        print("原始：%s" % r)
        return 1
    print("PASS H5 分组重命名在真实 WebView2 下 %d 项全部符合预期" % len(EXPECT))
    return 0


if __name__ == "__main__":
    sys.exit(main())
