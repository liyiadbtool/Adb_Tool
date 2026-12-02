# 05 · 换大模型交接（2026-12-02）

> **这份是给"另一个大模型"看的唯一入口。** 同一台机器、同一个仓库、同一台车机、同一个 `dist`。
> **不要换设备，不要重装环境，不要另起一套 UI，不要重写已有实现。**
>
> `HANDOFF.md`、`AI_HANDOFF/00~04` 是 11 月中旬的版本，里面的门禁项数（16/26/28）和功能进度**都已过时**，
> 以本文件与 `python verify_all.py` 的实际输出为准。

---

## 0. 读的顺序（15 分钟够）

| 顺序 | 读什么 | 读多少 | 为什么 |
|---|---|---|---|
| 1 | **本文件** | 全读 | 环境、状态、坑、待办都在这 |
| 2 | `AGENTS.md` §0 / §1 / §2 / §3 / §7 | 只读这几节 | 硬约束，违反即返工（每条都对应真实事故） |
| 3 | `docs/代码导读.md` | 按需查 | 模块职责与影响面，改代码时查，不要通读 |
| 4 | `STATE.md` | 只看 `## 下一步` 和 `## 已知限制` | 正文已滞后，别当事实 |

**不要读**：`HANDOFF.md`（早期笔记）、`AI_HANDOFF/00_START_HERE.md`（那是"换机器"教程，不是换模型）。

> 记忆在仓库外（`<workspace>/.workbuddy/memory/`），换模型后不一定还在，也**不可复制**。
> 因此本文件把"必须知道的结论"全部写死在仓库里 —— 任何模型只靠仓库就能接手。

---

## 1. 三十秒认知

| 项 | 值 |
|---|---|
| 是什么 | Windows 单 exe 的**车机（Android IVI）调试工具**，CLI + 自绘 WebView2 GUI 双形态 |
| 谁在用 | 孙小伟，QA 测试工程师；测「场景大师」语音与功能，缺陷走禅道（`http://zentao.gxatek.com:20080`） |
| 被测车型 | Max-8838-T75 / A8R_8295 / T09M_8295 / AHT / V20（中控、副驾、后排、HUD） |
| 两个产物 | `adb_log_export.exe`（CLI，仓库根）· `adb_log_gui/dist/adb_Tool.exe`（GUI） |
| 源码 | `_cs/*.cs`（43 个）· `adb_log_gui/webview2/ui.html`（25627 行 / 1.4 MB，唯一页面） |
| 门禁 | `python verify_all.py`（`--fast` 5 项 / 默认档含浏览器行为 / `--full` 含 UX 与落点机检） |
| 提交风格 | 中文 `fix(scope): 一句话`，正文写「根因 → 改法 → 真机证据」 |

**用户的验收口味（比技术约束更重要）**

1. **不接受"编译通过 / 门禁绿"当"功能可用"**（R11）。涉及界面或 adb 的改动，必须给真实执行证据：`--exec` 输出、截图、生成的文件。
2. **对"回退"极度敏感**。看到曾修过的问题再现，他的第一反应是"怎么又退回去了"。所以：改完先自查历史同类问题（`docs/UI-DEFECTS-*.md`、`docs/BUG-*.md`、`git log`），并在提交里说明是"新引入"还是"遗留项落地"。
3. **文案要区分事实**。不许把"空结果"说成"故障"、把"目录不存在"说成"设备断线"（见 §5.6）。
4. **他要速度时会明说**（如"速度快点，不打包不过门禁了"）。这时字面执行：不打包、不跑全量门禁，**但真机证据不能省**。

---

## 2. 不换设备：环境是固定输入

> 这是本次交接的硬要求。**你接手时用的是同一台电脑、同一根 USB、同一台车机。**

### 2.1 固定项（不要动）

| 项 | 值 | 说明 |
|---|---|---|
| 仓库 | `C:\Users\SunWwei\Desktop\Adb_Tool` | 已是 git 仓库，`main` 分支，直接在这改 |
| 车机 | 序列号 **`311b4567`**（A8R） | 不要改成别的设备号，不要用手机代测 |
| 车机指纹 | `HYPTEC_A8R_IDC_S3_261129_1207F_D` / MCU `A8R_IC04045_01_42.577_261127_R` / **Android 12** / **SA8295P** / arm64-v8a / 2880×1620 | 真机采集，写死在断言与文档里的口径按它来 |
| root | 可用（`ls /data/anr` 可读） | 但**不提供** `adb root`（会重启 adbd，断日志与投屏） |
| 编译器 | `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe` | 系统自带，**不要装 SDK**，不要升级语言版本 |
| GUI 产物 | `adb_log_gui/dist/adb_Tool.exe` | 测什么就跑这个，别跑 `release/` 里的旧包 |

### 2.2 为什么强调"不换设备"

车机与手机差异会直接改变结论：

- 车机应用**全是系统应用**（`/system/priv-app/`），`pm list packages -3` 返回 **0 个** —— 用手机验"能扫到应用"永远验不出来（Fastbot 那次就是这么翻车的）。
- 车机内核**没有 sch_netem**，`tc qdisc add ... netem` 报 `RTNETLINK answers` —— 弱网只能走 PC 端代理，不能照搬手机方案。
- Android 12 的 `framework.jar` 与系统 Monkey 类不匹配，Fastbot 收尾必打 `*** ERROR *** findMethod() ... setActivityController`，**非致命**。
- 屏幕 2880×1620，投屏/坐标类断言按这个分辨率算。

### 2.3 设备当前不在线时怎么办

```bash
export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL='*'      # ← git-bash 里跑 adb 前必须先关路径转换
./platform-tools/adb.exe devices
```

- 空列表 = 线被拔了/车机休眠。**等用户插上**，不要换别的设备凑数，也不要因此改断言。
- 只有在**用户明确同意**的前提下，才能用"无设备路径"（静态断言、`--fast`、headless 套件）推进。

---

## 3. 开工 / 改 / 收工（唯一正确顺序）

```bash
cd C:/Users/SunWwei/Desktop/Adb_Tool

# ── 开工 ─────────────────────────────────────────
git status -s                 # 有未提交改动 → 停下来问，禁止 reset --hard
python verify_all.py --fast   # ~6 秒；必须「失败 0 项」

# ── 改动 ─────────────────────────────────────────
# 后端/CLI：改 _cs/*.cs（新增 .cs 必须同时加进两个 bat，见 §5.4）
cmd //c "_cs\\build.bat" < /dev/null                                  # CLI
NO_PAUSE=1 cmd //c "adb_log_gui\\build_gui.bat"                       # GUI（少了 NO_PAUSE 会挂死在 pause）
cp cmds.ini adb_log_gui/cmds.ini                                      # 只有改了 cmds.ini 才需要

# ── 验证（三层，按改动面选）─────────────────────
python verify_all.py --fast                       # 任何改动
python 377/_test_ui_behavior.py                   # 动了 ui.html 必跑（R4）
./adb_log_gui/dist/adb_Tool.exe --exec "<命令>"    # 真机取证（R11，最关键）

# ── 收工 ─────────────────────────────────────────
git status -s                 # 确认没有 dist/、没有运行态 ini（见 AGENTS.md 清理表）
git add <明确的文件>           # 不要 git add -A
git commit                    # 模板见 §5.7
```

**三条最常见的翻车点**

1. `build_gui.bat` 末尾有 `pause`，自动化调用**必须** `NO_PAUSE=1`（历史上挂过 55 分钟）。
2. git-bash 会把 `/data/anr` 改写成 `D:/data/anr`，必须 `export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL='*'`，否则**所有排查结论都是假的**。
3. `adb_log_gui/adb_log_export.ini` 是运行态文件，程序会改写它（主题/强调色/偏好）—— 提交前 `git checkout --` 丢弃。

---

## 4. 代码地图

### 4.1 后端分层（`_cs/`，43 个 .cs 全在两个 bat 的编译列表里）

| 层 | 文件 | 职责 |
|---|---|---|
| 入口 | `Program.cs`（CLI）· `GuiEntry.cs`（GUI） | 双形态从这里分叉，`GuiMain` 已孤儿化 |
| 外壳 | `GuiWeb.cs`（≈4000+ 行）· `GuiMain.cs` · `GuiSink.cs` · `GuiHeadless.cs` | WebView2 宿主、消息泵、`--exec` / `--uitest` 无头通道、`GetField` JSON 扫描 |
| adb 通道 | `Adb.cs` · `AdbCmd.cs` · `Reconnect.cs` · `Root.cs` · `DeviceWatcher.cs` | **所有 adb 调用的唯一出口**：`ShellCall` / `ShellCallStream` / `ShellCallQuiet`、ls 渲染、cd、设备轮询 |
| 面向对象命令 | `CarInfo.cs` · `PkgVer.cs` · `ApkList/ApkCmds/ApkPush.cs` · `FileBrowser.cs` · `Tbox.cs` · `Voice.cs` · `Send.cs` | `:car` `:pkg` `apk` 文件管理、TBOX、语音注入、中文意图发送 |
| 场景功能 | `Cluster.cs` · `MapCmds.cs` · `HeapDump.cs` · `Hdc.cs` · `Scrcpy.cs` · `Embed.cs` · `Ffmpeg.cs` | 仪表投屏、地图、堆栈、hdc、scrcpy 内嵌、录屏 |
| 网络与任务 | `NetSim.cs`（PC 端 TCP 代理弱网）· `TaskCmds.cs` · `AutoTask.cs` · `Profile.cs` · `CustomStore.cs` · `CmdRegistry.cs` | 弱网、定时任务、配置档案、自定义命令 |
| UI 支撑 | `Diag.cs` · `GuiSelfCheck.cs` · `Render.cs` · `Prefix.cs` · `LineEdit.cs` · `Common.cs` · `Env.cs` · `Probe.cs` · `Top5.cs` | 诊断页、自检、渲染、`:` 内置命令、行编辑、公共工具 |

### 4.2 前端（`adb_log_gui/webview2/ui.html` 唯一页面）

```
:root 令牌（--accent 16 色 × dark/light/eye 三主题、--r-1..6 圆角刻度、--font-*）
 ├─ .titlebar / .tabs（6 个页签：日志 / 指令 / 文件 / 投屏 / APK / 设置）
 ├─ .main
 │   ├─ #page-cmd    快捷指令卡片（cmds.ini 一一对应）
 │   ├─ #page-fs     文件管理（本地 + 设备双栏）
 │   ├─ #page-cast   投屏
 │   ├─ #page-apk    APK 管理
 │   └─ #page-set    设置（主题/强调色/字体/导出根…）
 └─ 日志区 / 输入条 / toast / 浮层（Overlay：pop 1400 < modal 9000 < toast 9990）
```

**分层注入**（`ui.html` 里有 4 段被标记包裹，由源文件生成）：

```
/* === V14 LAYER START/END === */  ← _v14.js / _v14.css
/* === V15 ... === */  ← _v15.js/css      /* === V16 ... === */  ← _v16.js/css
/* === V17 ... === */  ← _v17.js/css
```

改这 4 段**必须**改源文件再按序重注（幂等）：

```bash
python _inject_v14.py && python _inject_v15.py && python _inject_v16.py && python _inject_v17.py
```

### 4.3 关键文件速查

| 路径 | 作用 |
|---|---|
| `cmds.ini` | 命令注册表，快捷卡片的 `cmd:` 全部指向这里；改了要 `cp` 到 `adb_log_gui/` |
| `_gate_invariants.py` | 功能不变量（44 项）；新增 DOM id / onclick / 消息 kind **必须**登记 `A1x_ADDS` |
| `_check_features.json` | 功能清单锚点（39 项机检）；锚点是需求证据，不许改锚点绕过 |
| `_check_build_list.js` | 两个 bat 是否覆盖所有 .cs；`GUI_ONLY` 是显式白名单 |
| `377/_test_*.py` | 44 个行为测试（headless Edge / WebView2 跑 ui.html） |
| `377/_test_ls_empty.py` | 本轮新增：空目录/不存在路径/符号链接三类结果不许误报 |
| `release.py` / `package.py` | 出三个包（用户说"不打包"时**别跑**） |
| `docs/UI-DEFECTS-20261127.md` | D1~D20 缺陷档案，含根因与"为什么这么改" |
| `docs/BUG-2026*.md` | 单点大 bug 的完整复盘（内存泄漏、弱网链路等） |

---

## 5. 六个必须知道的机制（每个都踩过）

### 5.1 C# 语言版本 5（写错就是编译不过）

**禁止**：`$"{x}"` 插值、`?.` / `?.Invoke()`、`out var`、`nameof()`、表达式体成员 `=> x;`、元组、`using static`。
**替代**：`"a" + x`、`if (x != null)`、显式声明变量、字符串字面量。

**另一个坑**：CLI 不引用 `System.Drawing`。任何被两边共用的文件（如 `Prefix.cs`）里出现 `Color` 立刻 `CS0234` —— 共用代码只返回 `int`（0xRRGGBB）。

### 5.2 分层注入必须改源文件

直接改 `ui.html` 里的 V14~V17 标记段，下次重注就被覆盖。
注入脚本必须保持**幂等**（A17 踩过：正则要求 `START === */` 而实际是 `START ===` 换行，每跑一次多一份）。

### 5.3 UI 只有一套基线，不许换皮

唯一页面就是 `ui.html`；16 色强调色白名单在 `_cs/Prefix.cs` 的 `ACCENTS` + `ui.html` 的 `ACCENT_ORDER`（**不在表里的色名会被静默回退成 blue**）。
改全局配色/圆角/字体令牌必须用户单独授权。

**布局规范 R12（用户第三次追问后立的硬约束）**：卡片间距全站同一 gap（12px）；等高用 `align-items:stretch`，不等高**必须**拆成独立纵列；滚动容器禁止 `column-count`；纯文字弹窗按内容自适应；解释性灰字一律删。

### 5.4 新增 .cs 要改两个 bat

`_cs/build.bat`（CLI）和 `adb_log_gui/build_gui.bat`（GUI）都是显式文件列表。
漏一个 → 编出"缺类"的 exe 或 GUI 报找不到类型。`node _check_build_list.js` 会抓。

> 本轮顺手修了一条**过期声明**：`NetSim.cs` 早在弱网改成 PC 端代理后就不再依赖 WinForms，但 `_check_build_list.js` 的 `GUI_ONLY` 里还留着它，于是 `--fast` 假红（"是 GUI 专用，不该出现在 CLI 列表"）。已移出白名单，实测 CLI 编译通过。

### 5.5 两条无头通道（取证主力）

```bash
# ① 真实 GUI 链路：GuiBoot → GuiSink → App.Dispatch，走真渲染与真消息泵
adb_log_gui/dist/adb_Tool.exe --exec "ls /data/anr"

# ② 页面探针：WebView2 加载注入探针，读 #RESULT
adb_log_gui/dist/adb_Tool.exe --uitest <probe.html> <ms>
```

- **CLI 版 `adb_log_export.exe --exec` 只吃第一个参数**，多参数会退化成交互模式 → 一定要用 `dist/adb_Tool.exe`，且整条命令作为**一个**参数传入。
- `--uitest` 要**轮询**取结果（每 400ms，最多 30 次）；只等固定时间会取到空结果。
- exe 的 stdout 可能带 BOM（`\ufeff`），解析前先剥掉。
- 残留 `msedgewebview2.exe` 会让 `--uitest` 偶发 SIGTERM/无输出：`taskkill /F /IM msedgewebview2.exe` 后重跑。

### 5.6 判成败的口径：先取证，再定罪

**这是本轮最贵的一课**（D20）。`ls /data/anr` 在设备在线、目录可读时返回空输出 + `rc=0`，旧代码第一句就判空：

```csharp
if (string.IsNullOrEmpty(outStr)) { Fail("查询失败：设备连接中断"); return; }   // ← 空目录被当断连
```

正确做法（已落地）：**证据优先分级** —— `permission denied` → 路径不存在 → 不是目录 → `LooksOffline()` 只认 adb 原话（`error: device` / `device offline` / `error: closed` / `no devices`）→ 命令缺失 → `rc != 0` 兜底 → 最后才是「（空）」正常收尾。
`LsCall()` 必须把 stderr 也带出来（`error: device offline` 只出现在 stderr）。空目录要 `CMD_OK = true`。

**同类语义**：长驻命令（`monkey` / `logcat -f`）**正常收尾也可能非 0**（Fastbot 实测 rc=119），已用 `IsLongRunLine()` 白名单按完成处理 —— 不要再用 `rc != 0` 一刀切判失败。

### 5.7 提交模板

```
fix(scope): 一句话说清改了什么

根因：<不是"改了哪里"，而是"为什么会这样">
改法：<关键决策 + 为什么不选另一条路>
复用检查：<复用了哪个已有实现 / 为什么不能复用>（R1）
验证：<真实执行证据：--exec 输出 / 截图 / 文件 / 断言数>
影响面：<哪些命令/页面/断言受影响>
```

---

## 6. 当前真实状态（2026-12-02 12:00 左右）

### 6.1 最近三条提交（接手前的最后状态）

| commit | 内容 |
|---|---|
| `c59ce40` | docs+test：记录 D20（空目录误报断连）并加回归守卫 `377/_test_ls_empty.py` |
| `a855722` | fix(fastbot)：车机扫不到应用 / 零回包假绿"已部署" / 长驻命令非 0 退出误判失败 |
| `3bf843c` | fix(term)：空目录/空结果不再误报「设备连接中断」；顺带修 `ls /sdcard`（符号链接）显示（空） |

### 6.2 基线数字（必须能复现）

| 检查 | 命令 | 结果 |
|---|---|---|
| 快速门禁 | `python verify_all.py --fast` | **5 项 / 失败 0**（2026-12-02 实测） |
| 编译列表 | `node _check_build_list.js` | 43 源文件，CLI 43 / GUI 43 全覆盖 |
| 功能不变量 | `python _gate_invariants.py` | 44 项 / 0 失败 |
| 功能清单 | `node _check_features.js` | 39 项通过 |
| ui.html 静态自检 | `python _check_ui.js` | 通过 |
| CLI 自检 | `adb_log_export.exe -selftest` | 499 条断言 / 0 失败 |
| 常规档 | `python verify_all.py` | 见 §6.3（含浏览器套件，约 2~5 分钟，视机器而定） |

### 6.3 已知告警与未修项（不要当新 bug 报）

| 项 | 现状 | 处置 |
|---|---|---|
| `build_gui.bat` 尾部 `dist size 30 MB (expected ~12 MB)` | 打包目录里带了 `fastbot/` 与 `platform-tools/`，体积判定阈值旧了 | 不影响运行；要出包时改阈值或接受告警 |
| `docs/` 与 `STATE.md` 滞后 | `STATE.md` 最后更新停在 11-17（A28），实际已到 12-02 | 以 git log + 本文件为准；有空再补 |
| 历史 `--selfcheck` 水印红项 | `PushOnUi` 就绪前排队，偶发读不到 `#build-stamp` | 已知；重跑通常恢复 |
| 设备离线时浏览器套件会长时间等待 | 本轮交接时车机被拔，常规档跑到 4 分钟仍在等 | 插上设备或等超时；不要误判"代码挂了" |
| 内置投屏 1~5fps | 天花板在"每帧搬整图" | 已知限制，按用户要求不做页内 30fps |

### 6.4 待办（按优先级）

| 优先级 | 任务 | 说明 |
|---|---|---|
| **P1** | 投屏转外部指令（原任务 #5，P1–P3） | P1 删投屏 tab/page/Ctrl+4/帮助章节；P2 加 `:cast` 端口自动分配 + 「Scrcpy投屏」分组 6 张卡 + `:castrec`；P3 删 `Cast.cs` 与 `GuiWeb` 相关方法、登记门禁 kind、移出投屏测试 |
| P2 | `STATE.md` / `04_STATUS.md` 数字对齐 | 上一轮交接遗留的文档债 |
| P2 | `dist` 体积告警 | 见 §6.3 |
| P3 | 真机补测用例 | `docs/测试用例.md` 的 D1/D3/D7 仍有未执行项（受设备可用时间限制） |

---

## 7. 假象清单（排查前先扫一眼，能省两小时）

| 你看到的现象 | 真相 | 正确做法 |
|---|---|---|
| 设备上文件"没推上去"/路径全错 | git-bash 把 `/sdcard` 改写成 `D:/sdcard` | `export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL='*'` |
| `pm list packages -3` 返回 0 个 | 车机应用全在 `/system/priv-app/` | 用 `-s`（含系统应用），或 `pm path <包名>` |
| Fastbot "执行失败" | rc=119 + 自己那行 `*** ERROR *** setActivityController` | 长驻命令按完成处理（`IsLongRunLine`） |
| 「✓ 已部署 / 设备就绪（?）」但根本没部署 | 零回包时 `ok` / `miss` 都为空，被 `if(!miss.length)` 判成已部署 | 零回包一律判"检测失败" |
| `--uitest` 偶发无输出/SIGTERM | 残留 `msedgewebview2.exe` 抢锁 | `taskkill /F /IM msedgewebview2.exe` 后重跑 |
| 单跑 20 秒，进全量变 240 秒超时 | WebView2 子进程继承 stdout 句柄，管道 EOF 被拖住 | 结果写临时文件再读（`377/_wv2.py` 已这么做） |
| 门禁偶发 `PermissionError [WinError 5]` | 安全软件扫描窗口抢文件 | `verify_all.run()` 已加一次重试 |
| 界面上改的样式没生效 | 改的是 `ui.html` 的 V14~V17 注入段 | 改 `_vNN.js/.css` 源文件后重注 |
| 新加的强调色变蓝 | 不在 `ACCENT_ORDER` 白名单里，静默回退 blue | 三处同时加：生成器 `ORDER`、`var ACCENT_ORDER`、`Prefix.cs ACCENTS` |
| 一次失败的构建挂了 55 分钟 | `build_gui.bat` 末尾 `pause` | `NO_PAUSE=1` |
| 一键截图/录屏写不出文件 | 导出目录与占位符 `$(out:xxx)` 不一致 | 看 `docs/用户使用手册.md` 的导出规则，别自己拼路径 |

---

## 8. 十分钟验收（接手后照这个点一遍）

| # | 动作 | 通过标准 |
|---|---|---|
| 1 | `git log --oneline -3` | 顶部是 §6.1 那三条 |
| 2 | `python verify_all.py --fast` | `合计 5 项，失败 0 项` |
| 3 | `cmd //c "_cs\\build.bat" < /dev/null` | `Compile success` |
| 4 | `NO_PAUSE=1 cmd //c "adb_log_gui\\build_gui.bat"` | `Compile success` + `Package ready` |
| 5 | `adb devices` | 有 `311b4567  device`（没插就等用户） |
| 6 | `dist/adb_Tool.exe --exec ":car"` | 输出九项车机信息 |
| 7 | `dist/adb_Tool.exe --exec "ls /data/anr"` | `（空）该目录可读`，**不许**出现"设备连接中断" |
| 8 | `dist/adb_Tool.exe --exec "ls /sdcard"` | 列出真实条目 + `共 N 项` |
| 9 | `python 377/_test_ls_empty.py` | `PASS`（无设备时 `SKIP`） |
| 10 | 双击 `dist/adb_Tool.exe` | 界面正常，关于里有实时版本水印（程序时间 / 界面时间 / 目录） |

第 7、8 两条是本轮修的，**再回退就说明有人动了 `LsRender` 的空输出分支或 `LsCall` 的 stderr**。

---

## 9. 给新模型的启动提示词（可直接粘贴，模型无关）

```text
你接手一个已投产的 Windows 工具项目：车机 adb 调试工具。
仓库：C:\Users\SunWwei\Desktop\Adb_Tool（git，main 分支）

先读这三份，读完再动手，不要凭印象写代码：
1. AI_HANDOFF/05_TAKEOVER.md   ← 唯一入口：环境、状态、坑、待办
2. AGENTS.md 的 §0/§1/§2/§3/§7  ← 硬约束（违反即返工）
3. docs/代码导读.md            ← 改代码时按需查，不要通读

环境是固定的，不要换：
· 同一台 Windows 机器、同一根 USB、同一台车机（序列号 311b4567，A8R / SA8295P / Android 12）
· 不要换设备代测，不要装 SDK，不要升级 C# 语言版本，不要引入 NuGet/npm
· git-bash 里跑 adb 前必须 export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL='*'

四条底线：
· C# 5：不许 $"..."、?.、out var、nameof、表达式体成员
· .bat 只写 ASCII；build_gui.bat 自动化调用必须 NO_PAUSE=1
· 前端只有 adb_log_gui/webview2/ui.html 一个页面；V14~V17 段要改源文件 _vNN.js/.css 再重注
· 新增 .cs 必须同时加进 _cs/build.bat 和 adb_log_gui/build_gui.bat

验收口径：不许用"编译通过/门禁绿"代替"功能可用"（R11）。
涉及界面或 adb 的改动，必须给出真实执行证据：--exec 输出 / 截图 / 生成的文件。

开工第一条命令：python verify_all.py --fast（必须 0 失败）。
改完按 §3 的「改动 → 验证 → 收工」走，提交按 §5.7 模板写根因与证据。
```

---

## 10. 接手方（新模型）自己的运行环境限制 —— 先看这条，能省半小时

> 2026-12-02 实测：把本文件交给 **DeepSeek Harness（DSH，Electron 桌面应用）** 时遇到的情况，其它带沙箱的模型同理。

| 事实 | 说明 |
|---|---|
| 能读仓库 | 绝对路径可读（`C:\Users\SunWwei\Desktop\Adb_Tool\...` 实测成功） |
| **沙箱里没有 git** | `git` 不在 PATH，也没有便携版；**不要去找、不要装**。找 git 会连烧十几轮对话 |
| **没有 csc / Windows 工具链** | 编译、门禁、真机取证在沙箱里跑不了 |
| `<repo>\.git` 是**目录** | 当文件读会卡住整个生成（实测卡死一次，只能中断） |
| 工作区是独立的 | DSH 默认工作区：`C:\Users\SunWwei\Documents\deepseek-harness\default-workspace`（权限 workspace-write） |

**分工（写进给新模型的第一条消息里）**

```text
你：读代码/文档 → 改代码 → 给出改完要跑的验证命令清单
本机（Windows，用户这台）：执行编译、门禁、真机取证，把结果贴回给你
```

**交接时已做的事**：本文件与 `AGENTS.md` 的副本放在 DSH 工作区的 `_handoff\` 下，作为"仓库路径读不到"时的兜底。
<br>交接会话标题：`DSH 插件导入开发`（侧栏可见；名字来自误带进第一条消息的占位提示，与会话内容无关）。

**交接结果（2026-12-02 14:2x 已验证）**

| 项 | 结果 |
|---|---|
| 读到文档 | ✅ `AI_HANDOFF/05_TAKEOVER.md` + `AGENTS.md` 两次「读取」成功 |
| 复述项目 | ✅ 单 exe 车机调试工具 / CLI+GUI 共用 `_cs\` 43 个 .cs / `ui.html` 25627 行 |
| 复述约束 | ✅ 车机 311b4567 不换设备、C# 5 冻结、不引包、MSYS 路径转换 |
| 接受分工 | ✅ 它改代码 + 列验证命令；本机跑编译/门禁/真机取证并回贴 |
| 待命 | ✅ "等你给指令"，未动代码 |

**踩过的两个坑（下次直接避开）**

1. **别在会话生成中发第二条**：会把消息挂进"队列"状态，之后点击发送/回车都不响应，只能新开会话。
2. **粘贴前先看一眼输入框有没有预填的建议文本**：DSH 新会话的占位提示在 Ctrl+V 后可能被当成内容的一部分带进消息，模型会把它当指令执行（这次它去聊了"DSH 插件"）。发现后补一条澄清即可。

---

## 11. 交接清单（谁接手都照这个核）

- [x] 仓库干净、`main` 可编译、`--fast` 5/5 绿
- [x] 车机指纹、root 状态、分辨率已写进文档（§2.1）
- [x] 43 个 .cs 的作用已分组（§4.1）
- [x] 6 个易踩机制已写清（§5）
- [x] 11 条假象清单（§7）
- [x] 10 条接手验收（§8）
- [x] 可直接粘贴的启动提示词（§9）
- [x] 换模型交接已在 DeepSeek Harness 会话中验证（读到文档、复述正确、接受分工、待命）
- [ ] 真机复测：本轮交接时车机已拔出，§8 的第 6~9 条待插上后执行
- [ ] 投屏转外部指令（P1–P3）仍待开发（§6.4）

---

*本文替代 `HANDOFF.md` 与 `AI_HANDOFF/00~04` 作为"换模型"的主入口；换**机器**时仍走 `00_START_HERE.md`。*
