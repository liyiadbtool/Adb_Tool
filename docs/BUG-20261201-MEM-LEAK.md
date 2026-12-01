# BUG-20261201 · 内存被吃满（输出累积无上限）

- 报告人：同事现场反馈「用我们的工具内存被打满了」
- 复现日期：2026-12-01
- 结论：**不是句柄泄漏、不是线程泄漏、不是 WebView2 泄漏，是 C# 侧把 adb 输出全量
  攒在 StringBuilder 里、没有任何上限**。日志类命令跑多久就攒多久，线性吃内存。

---

## 一、现场现象与第一手数据

同事反馈的是「内存被打满」，不是「有点慢」，所以先确认是哪一类泄漏。
当时机器上正好有一个已经跑了很久的 GUI 实例（PID 131240），**空闲** 3 分钟采样：

| 指标 | 3 分钟前 | 3 分钟后 | 判断 |
|---|---|---|---|
| Working Set | 98.06 MB | 102.28 MB | 涨 |
| Private Bytes | 74.68 MB | 78.71 MB | 涨 |
| Handle Count | 614 | 601 | 平（**不是句柄泄漏**） |
| Thread Count | 20 | 19 | 平（**不是线程泄漏**） |
| msedgewebview2 | 106.6 MB | 107.0 MB | 平（**不是渲染进程泄漏**） |

→ 增长在 C# 侧私有内存，往下就只查这一层。

（补充：空闲态的 +4 MB 后来判断为 GC 堆启动期的正常膨胀，不是稳定泄漏速率；
真正的"打满"只发生在**跑过日志类命令**之后。这一条是这轮排查最重要的教训：
**空闲不涨 ≠ 没有泄漏**，必须按命令路径压。）

## 二、根因

`_cs/Adb.cs` 两个出口都把每一行输出无条件 `AppendLine` 进 `StringBuilder`：

```csharp
// RunRaw（AdbCall 的底层）
p.OutputDataReceived += ... { lock (lk2) { so.AppendLine(ev.Data); } };
...
stdout = so.ToString();                       // 再复制一整份

// AdbCallStream（DoPass / shell 流式）
lock (lk) { so.AppendLine(ev.Data); lines++; }
...
combined = so.ToString() + "\n" + se.ToString();   // 复制两份再拼一份
```

而这两个出口恰好是日志类命令的必经之路：

- `logcat -v time`（实时日志）→ `DoLogcat` → `DoPass` → `ShellCallStream` → **`AdbCallStream`**
  —— 这一层是 `p.WaitForExit()`，**连超时都没有**；
- `logcat -f` / `monkey` / `app_process`（fastbot）→ `RunRaw`，`logcat` 在
  `TIMEOUT_TABLE` 里是 600000 ms（10 分钟），也就是**攒满 10 分钟的原始日志**。

同一行文本在内存里同时存在四份：事件给的 `ev.Data`、StringBuilder（UTF-16，字符占 2 字节）、
`ToString()` 的整串副本、`combined` 再拼一份。折算约 **1.2 KB / 行**。

真机车机 logcat 一秒两三千行是常态 —— 这就是"打满"的来源。

## 三、复现与量化（不接设备也能做）

真机当天掉线（`adb devices` 只剩表头，`adb reconnect` / `kill-server` 都救不回来），
所以用 `-adb` 覆盖 adb 可执行文件的办法造了一个假 adb：

```bash
cd _test_mem
# 用 python.exe 冒充 adb：`adb -s run_big shell "logcat -v time"` 会被当成
# 「用 python 跑脚本 run_big」，于是输出完全可控，且不需要任何设备。
FAKE_LINES=400000 bash -c 'printf "logcat -v time\n" | python memprobe.py <目标exe> -adb "…\python.exe"'
```

`memprobe.py` 用 `psapi!GetProcessMemoryInfo` 直读 `WorkingSetSize` 并自记峰值
（`typeperf` 按间隔采平均，短促峰值会漏）。

### 修复前

| 输出行数 | 峰值 WorkingSet | 峰值 PrivateBytes |
|---|---|---|
| 5 万行 | 88.9 MB | 78.8 MB |
| 40 万行 | **496.6 MB** | 486.5 MB |

严格线性，**没有天花板**。

### 修复后

| 输出行数 | 峰值 WorkingSet | 峰值 PrivateBytes |
|---|---|---|
| 5 万行 | 97.3 MB | 86.6 MB |
| 40 万行 | 108.9 MB | 98.1 MB |
| 100 万行 | **97.8 MB** | 86.8 MB |

**完全平坦**。按修复前的斜率，100 万行会是 1.2 GB 量级。

## 四、修复

### 1. `_cs/Adb.cs`：新增 `OutCap`（有界累积），RunRaw / AdbCallStream 都改用它

- 头部最多留 4 MB、尾部稳定留 1 MB，中间只累计行数与字节数；
- 超限时在拼接处插入一行说明：`... 输出过大，中间省略约 N KB（共 N 行，已保留开头与结尾）...`；
- 上限为什么是 4 MB/1 MB：真正需要**整段解析**的输出都很小 —— `getprop`(20 KB)、
  `pm list packages`(50 KB)、`dumpsys meminfo`(50 KB)、`dumpsys activity`(500 KB)、
  大目录 `ls`(200 KB)。4 MB 头部留了将近 10 倍余量；再大就一定是日志流；
- 报错原因都在末尾，所以尾部必须留 —— `ExplainError` / `BuildTip` 全靠它。

### 2. `ui.html`：4 个 DOM 容器补上限（`MAX_PANEL_LINES = 3000`）

`mk-out`（monkey）、`fastbot-out`（fastbot，一次跑几小时）、指令输出右栏、`apk-out`
原来**完全没有上限**，每来一行 append 一个 div。终端页早就有 `trimLog`(5000)，
这四处是漏的。新增 `trimBox()`（只删不加，避免破坏各区域自己的空态/分组样式）。

### 3. `ui.html`：6 处「分批累积数组」补兜底上限（`MAX_ACC_LINES = 20000`）

`_mk._crashBuf` / `_fb._dumpBuf` / `_fb._snapBuf` / `_fb._wdBuf` / `_fb._abiBuf` /
`_diag._linkBuf` / `_nsBuf` 本来靠 `end` 分支清空；但命令被杀、设备掉线时 `end`
可能永远不来，那样就只增不减。新增 `accLine()`。

### 4. `_cs/Reconnect.cs`：`Process.GetProcessById` 补 `using`

`ProcName` / `ProcPath` 每轮诊断刷新都漏一批进程句柄等 GC。实测句柄数没失控，
但该当场还的就当场还。

## 五、回归

| 项 | 结果 |
|---|---|
| CLI 编译（`_cs/build.bat`） | 通过 |
| GUI 编译（`adb_log_gui/build_gui.bat`） | 通过 |
| `adb_log_export.exe -selftest` | 自检全部通过 |
| `_gate_invariants.py` | 44 / 44 |
| `377/_test_ui_behavior.py` | 280 / 280 |
| `377/_test_cmd_send.py` | PASS |
| `adb_Tool.exe --selfcheck` | 退出码 0 |
| ui.html 内联脚本语法（node --check） | 通过 |
| 100 万行输出峰值内存 | 97.8 MB（修复前外推 1.2 GB） |

## 六、边界与遗留

- **真机压力复测未做**：当天设备掉线，`logcat -v time` 的真机长跑要等 USB 恢复后补一次。
  假 adb 的路径与真机完全同一条代码（`DoPass → ShellCallStream → AdbCallStream`），
  输出的"量"可以用参数精确控制，所以结论不受影响；但真机的行速率采样还欠一次。
- 截断意味着 `AdbCallStream` 返回的 `combined` 在超过约 5 MB 后不再是全文。
  它只用于报错提炼（`ExplainError` / `BuildTip`），不参与解析，安全。
- 若将来有命令**真的**需要解析 5 MB 以上的输出，得给它单独开一条"直接落文件"的通道，
  不能靠放开 `OutCap` 上限来解决。
- 顺带发现（与本 bug 无关）：`build_gui.bat` 报 `dist size looks wrong: 30 MB (expected ~12 MB)`，
  提示 ffmpeg / 运行时缓存漏进了 dist。属既有告警，本轮未处理。
