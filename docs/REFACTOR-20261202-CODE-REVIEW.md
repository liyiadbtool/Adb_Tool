# 2026-12-02 代码规范修复轮（R2 / R8 / R9 / §3 / §7）

> 起因：全仓库代码规范审查（43 个 .cs + `adb_log_gui/webview2/ui.html`），按 `AGENTS.md`
> 的 R1~R12 与 Fowler 坏味道基线逐条比对，结论是「C#5 语法干净，但单一出口、注入面、
> 分层单源、红线四类失守」。用户授权「全面修复」，本文件记录这一轮实际动了什么、
> 为什么这么动、以及哪些**有意没动**。

---

## 1. 已修（按约束分类）

### 1.1 §7 红线：telnet 口令不再落盘

| 文件 | 改动 |
|---|---|
| `_cs/Cluster.cs` | 新增会话内字段 `cluPass` / `cluSup` 与 `PurgeClusterSecrets()`；`ImportFromTool` 的 pass/su 只进内存；`DoClusterLoginCli` 默认值改读内存，并在读之前清理老版本留下的 `clu_pass` / `clu_su` 明文 |
| `_cs/GuiWeb.cs` | `clulogin` 不再 `SaveClusterIni("clu_pass"/"clu_su", ...)`，只存 chip/host/user |

**代价（用户可见）**：telnet 口令不再跨进程保存。每次开工具要重新在 `:clogin` 里带密码，
或在簇页登录框重输一次；老版本已经落盘的明文会在第一次登录时被清空并给一次提示。
要恢复「记住密码」必须走 DPAPI（`ProtectedData`），那会改动两个 bat 的引用，本轮不做。

### 1.2 §3 分层单源：V13 层不再被一次重注抹掉

| 文件 | 改动 |
|---|---|
| `_v13.css` / `_v13.js` | 按 `ui.html` 现状**回写同步**（此前源文件只有 10 KB，页面里却有 62 KB，一跑注入就删掉 60 KB 线上逻辑） |
| `_inject_v13.py` | 加两条守卫：剥旧块后不得残留 V13 标记；注入后标记必须恰好 1 个。顺带修了 css/js 拼接少/多换行的问题 |
| `AGENTS.md` §3 | 层数 4→5、注入命令加 `_inject_v13.py`、写入「V13 暂不能盲跑」的现状与原因、色板条目顺延 |

**仍未闭合**：`_inject_v13.py` 的插入锚点是 `</style>` 前 / `\n</script>` 前，而 V13 块后面
挂着两段手写内容（`2026-11-22 排版修订 17 项` 补丁段、APK 管理浮层脚本），重注会把整块 V13
挪到它们之后——体积不变但顺序变了。本机没有 node，无法验证 377 套件在重排后的表现，
所以本轮**没有**把块内 117 条 `.diag-` 并进 `_v13.css`，只消除了「一重注就丢代码」的数据风险。
要彻底修好得改注入锚点 + 人工核对 diff，属于下一轮。

### 1.3 R2 单一出口：adb / 进程 / 成败判定

| 文件 | 改动 |
|---|---|
| `_cs/Adb.cs` | 新增 `ShellFull(cur, cmd)`（cd 前缀 + 单引号转义 + `2>/dev/null;`），`ShellCall` / `ShellCallQuiet` / `ShellCallStream` 三个方法都改用它 |
| `_cs/AdbCmd.cs` | `RunShellPipe` 的 `"cd '" + CUR + "' && " + left` 改成 `ShellFull(CUR, left)`（保留了 cmd 管道，`findstr` 要用） |
| `_cs/Common.cs` | 重写 `QuoteArg` 为 CommandLineToArgvW 规则（结尾反斜杠不再吃掉收尾引号）；删除从未被调用、且有顺序读死锁隐患的 `Util.Run` |
| `_cs/MapCmds.cs` | 新增 `ShellCapture(cmd, out int rc)`；`settings put` 不再多写一层 `shell `（原来变成 `shell shell settings ...`），失败会 Warn |
| `_cs/Hdc.cs` | 改用 `Util.QuoteArg`，删本地私有实现；`RunHdcRaw` 的 Process 三条路径都 Dispose；删不可达分支与未使用变量 |
| `_cs/Program.cs` | `CUR_EXPORT_ID` 的赋值块从 `catch` 里移到 `Dispatch` 之前（原来异常时恒为空）；`GuiBoot` 现在会解析 `-adb` / `-s` |
| `_cs/GuiHeadless.cs` | `App.GuiBoot(null)` → `App.GuiBoot(args)`（配合上一条，`--exec` 才能用假 adb 做无设备压测） |
| `_cs/Prefix.cs` | `:pki` 按子命令分流到 `DoPkiCmd` / `DoPkiEnv`，删掉不可达的重复分发行 |
| `_cs/CmdRegistry.cs` | `SetExportPath` 改 tmp + Delete/Move 原子写，失败 `Warn` 并返回 false；JSON 构造收成 `ExportPathsJson(map)` 一份 |

### 1.4 R9 外部输入不可信（配置 / 文件名 / 参数拼进设备 shell）

| 文件 | 改动 |
|---|---|
| `_cs/Send.cs` | 新增 `ShSingle()`；`BuildAmCmd` 的 `AM_CMD` 只放行 `[A-Za-z0-9_-]`，组件/action/URI 全部单引号包裹 |
| `_cs/Env.cs` | 新增 `Shq()`，`setprop` 的键与值都过单引号转义（原来带一个 `'` 就能跳出引号） |
| `_cs/PkgVer.cs` | 新增 `SafePkgName()`（只允许 `[A-Za-z0-9_.]`），`pm path` 加引号、`pidof` 兜底循环跳过非法包名、`dumpsys` 循环跳过并记备注 |
| `_cs/Voice.cs` | 安全阀从「包含 `/system/` 就算安全」改成前缀白名单 `UnderSysPartition()` 并拒绝 `..`；`ls -la` / `rm -rf` 参数走 `VrQ()` |
| `_cs/Scrcpy.cs` | `-s`、`--window-title=`、`--record=` 全部改 `Util.QuoteArg`；`IsCasting` / 启动 2 秒退出分支 / `GetProcessById` 三处补 Dispose |

### 1.5 句柄与固定输出上限

| 文件 | 改动 |
|---|---|
| `_cs/Diag.cs` | `GetProcesses().Length` 改成取数组后逐个 Dispose |
| `_cs/Reconnect.cs` | `AdbProcCount` / `ZombieAdbCount` 合并为 `CountAdbProcs(bool)`（枚举结果逐项 Dispose）；`FindAllAdb`、`Diagnose` 两处 `Process[]` 循环补 finally Dispose |
| `_cs/Adb.cs` | `RunCaptureBytes` 关掉 stderr 管道（原来开了不读，64 KB 写满就卡死）、`MemoryStream` 进 using |
| `_cs/GuiWeb.cs` | `openfolder` / 导出汇总 / PortToast 三处 `Process.Start` 改为接住返回值并 Dispose |

### 1.6 前端小修与构建面

| `ui.html` | `uiShot('rear')` 不再假称「请先在投屏页开启后排屏」，改为说明投屏已改独立 scrcpy 窗口并指引 `:screencap`；`.quick-grid` 的 `gap:10px` → `12px`（R12） |
| `adb_log_gui/build_gui.bat` | 从编译列表删掉 `GuiMain.cs`（老 WinForms 窗体，对真实界面零覆盖，只被注释提到） |
| `_cs/GuiMain.cs` | 删除（1086 行死代码，构建列表同步移除） |
| `AI_HANDOFF/MANIFEST.json` | 重新生成（`make_manifest.py`） |

### 1.7 第二批（同日）：坏味道收敛与假断言

| 文件 | 改动 |
|---|---|
| `_cs/Common.cs` | 新增 `JsonStr()`，成为全仓唯一的 JSON 字符串转义实现 |
| `_cs/GuiWeb.cs` | `Json()` 收成 `Util.JsonStr` 的薄壳（90+ 调用点不动）；`pickadb` / `pickdir` 收敛到新的 `PickOnStaThread(tag, kind, show)`，两段 60 行同构代码只剩「弹什么框 + 推什么 kind」 |
| `_cs/Top5.cs` | 自己的 `Json()` 转调 `Util.JsonStr`（原来把控制字符写成空格，现在统一 `\uXXXX`） |
| `_cs/DeviceWatcher.cs` | `_lastOnline` 改成带锁属性（`_lockOnline` + `_lastOnlineRaw`），调用点写法不变，消除监听线程与重连线程的无锁读写 |
| `_cs/CarInfo.cs` | 新增 `CAR_IDX_DDR`，`DDR 类型取不到整行不出` 的分支不再靠中文字符串 `"DDR 类型"` 判定 |
| `_cs/GuiSelfCheck.cs` | `Unescape()` 改成单遍扫描（修 `\\n` 被误解成换行的顺序 bug）；页面 JS 补 `castCells`（`#cast-grid .crow` 数量），断言从恒真的 `== 0` 改成 `== 6` |
| `_cs/TaskCmds.cs` | `DoShotSilent` 自拼的 `ProcessStartInfo` 改成 `BuildPsi(argv)`，`-s` 转义与在线判定不再有第二份 |

### 1.8 第三批（同日）：文件传输与静默丢输出

| 文件 | 改动 |
|---|---|
| `_cs/FileBrowser.cs` | 上传 / 下载两段各自拼 `ProcessStartInfo` 的代码收成 `BuildFsPsi(op, devCmd, needStdin)`：设备侧路径先 `ShQuote`（shell 规则）再整条 `Util.QuoteArg`（argv 规则）。原写法 `devTarget.Replace("\"", "\\\"")` 用的是 argv 规则、管不了设备 shell，路径带空格时 `cat > /sdcard/a b` 会被切开 |
| `_cs/GuiWeb.cs` | `PushLines` 的空 `catch { }` 改成 `catch (Exception ex) { GuiEntry.Dump("PushLines", ex); }`——原来整批输出会静默丢掉，页面只表现为「日志不动了」 |
| `_cs/AdbCmd.cs` | `RunLocalShell` 的 `WaitForExit` 前补注释，说明「用户自己敲的本地命令刻意不设超时」，与 `AdbCallStream` 同一口径 |
| `_cs/Cluster.cs` | `Sh()` 原来是第三套 adb 执行器（自己起 Process、`-s` 不转义、无输出上限、超时写死 15s），改为 `ShellCallQuiet`（静默 + 不进槽位表，超时走 `AdbCall` 规则） |
| `_cs/GuiWeb.cs` | `RunAdbRawExOut` 是第四套执行器（自己拼 `cmd /s /c`、serial 不转义、超时写死 30s），改为 `App.AdbCallQuiet(App.SplitArgs(...))` |
| `_cs/Reconnect.cs` | `KillAdbProcs` 的 `taskkill /F /IM adb.exe` 硬编码进程名 → 按 `App.ADB` 的文件名派生（无扩展补 `.exe`，含空格加引号），改 ini 指别的 adb 副本时也能杀掉旧 server |
| `_cs/Adb.cs` | `ParseMarkedTextN` 增加「按标记下标落位 + 行中粘连标记切分 + 非数字标记退回顺序」三层规则（原来只按出现顺序，设备少打/多打一行即整体串位；`##N` 粘在值末尾时会被当成值吞掉） |
| `_cs/GuiWeb.cs` | `PostToast` / `PostDeployResult` 的文本字段从「手工 Replace `\` 与 `"`」改成 `Json(...)`（`Util.JsonStr`），补上 Tab 等控制字符的转义（原来会直接打断 JSON，页面静默收不到提示） |
| `_cs/Scrcpy.cs` | `_embedErr`（内嵌 scrcpy 的 stderr，按 pid）加上限 16 条、满了淘汰 pid 最小的；原来 `ForgetEmbedErr` 全仓无调用者，反复开关投屏会一直攒（每条最多 8KB） |

---

## 2. 有意不改（附理由）

| 项 | 理由 |
|---|---|
| `AdbCallStream` 不加硬超时 | `logcat` / `track-devices` 必须跑到用户停，加超时就是功能倒退；已在代码里注释说明是刻意设计 |
| 目录级 `adb push/pull`（整目录）尚未合并 | 是 adb 内置递归，合并要改取消语义，得真机回归；`DoShotSilent` / `FileBrowser` / `Cluster.Sh` / `RunAdbRawExOut` 四处已分别收敛到 `BuildPsi` / `BuildFsPsi` / `ShellCallQuiet` / `AdbCallQuiet`。`taskkill` 仍是独立 `Process`（v7.11 的死锁教训刻意保留不重定向），但进程名已按 ini 的 `ADB` 派生 |
| `RunLocalShell` 不加超时 | 用户自己敲的本地命令（`!xxx`、`ping -t`、带 `pause` 的批处理）跑多久由用户决定；已补注释说明，与 `AdbCallStream` 同一口径 |
| `CMD_OK` 158 处手工赋值、`AllCmdNames` 三份清单、`Program.Dispatch` 与 `Prefix.Classify` 双路由树 | 属于结构性重构，必须与 `_test_ui_behavior.py` 377 条断言一起改，本轮无 node 无法验证 |
| `BuildPsi` 的 `isGlobal` 内联白名单 | 改成表驱动会动到所有 adb 调用的参数拼接路径，收益小于风险 |
| `Tbox.cs` 端口注释（0x19BC / 0x21E4 疑似互换） | 帧字节来自外部 `正式环境.bat`，仓库里没有源文件可核；凭注释改数值就是猜，按 R7 不动，只在这里记一笔 |
| `TaskCmds` 等 5 处「拼 stdout+stderr → 关键词判成败」 | 改成统一判据必须先让每处都拿到退出码，否则会把「真成功」判成失败；这是行为改动，等真机回归再做 |
| 空 catch（约 526 处） | 逐处补 `App.Trace` 会改日志量与门禁输出，需要单独一轮做基线对比 |

---

## 3. 本机验证（2026-12-02，在本工作机执行）

```
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe  /langversion:5  <CLI 34 文件>
  → 0 error / 0 warning
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe  /langversion:5  <GUI 42 文件>
  → 0 error / 0 warning（GuiMain.cs 已移出；第二批改完后又全量重编一次，仍 0 error）
  → 第 3~8 批（Cluster.Sh / RunAdbRawExOut / taskkill 进程名 / ParseMarkedTextN /
    toast 转义 / _embedErr 上限 / Top5 dispose）每批改完都重编 CLI+GUI 并跑 -selftest，均 0 error、自检通过
python verify_all.py --fast
  → 编译列表 / 功能清单 / ui.html 静态自检：FAIL（本机没装 node，WinError 2）
  → 功能不变量：PASS
  → CLI 自检：499 条，失败 0
```

`verify_all.py --fast` 里那 3 项失败是**环境缺 node**，不是代码问题；在装有 node 的机器上重跑
才是有效结论。

另外用源码现编的 `adb_log_export.exe -selftest`（不是 dist 里的旧 exe）单跑一次：返回 0，
原先因「am 命令含 -a」失败的那条已随 `Render.cs` 断言同步（R6：测试预期随实现改）。

补充记录：`_cs/Render.cs` 的 `am 命令含 -a` 断言改为 `am.Contains(" -a ") && am.Contains(ACTION)`，
因为 action 现在走设备侧单引号转义；此外 `_cs/GuiSelfCheck.cs` 的 `castCells` 断言从恒真的 `== 0` 改成 `== 6`（页面 JS 现在如实上报 `#cast-grid .crow` 数量）。这两处是本轮仅有的测试断言改动。

---

## 4. 建议的回归顺序

1. `python verify_all.py --fast` —— 必须 5 项 0 失败（在有 node 的机器上）
2. `cmd //c "_cs\\build.bat" < /dev/null` —— Compile success
3. `NO_PAUSE=1 cmd //c "adb_log_gui\\build_gui.bat"` —— Compile success
4. 真机：`:pki get` 与 `:pki del` 各跑一次（本轮改了 `:pki` 路由）
5. 真机：簇页登录一次，确认「口令不再记住」符合预期，且旧 ini 明文被清空
6. 真机：`:clogin` 不带密码时应提示缺密码而不是静默用旧值
7. 界面：快捷指令卡片的间距（12px）与「后屏截图」提示文案
8. 真机：`--exec "car"` 九项车机信息逐行核对（第 5 批改了 `ParseMarkedTextN`）
9. 真机：内嵌投屏连续开关 5 次 + 断线状态下开一次（第 7 批给 `_embedErr` 加了上限）
10. 真机：Fastbot 部署页跑一次部署，看 md5 校验那行（第 4 批把 `RunAdbRawExOut` 换成 `AdbCallQuiet`）
11. 真机：设置里填非法导出路径 → 应弹「路径不合法，已拒绝」（第 6 批改了 toast 转义）
12. 界面：文件传输里挑一个**带空格**的文件名上传/下载（第 2 批修了 `cat > 路径` 被切开）

---

## 5. 收口清单（目标「全部 P0/P1 + 可安全 P2」的剩余项）

| 项 | 状态 | 为什么停在这里 |
|---|---|---|
| 5 处「拼 o+e 判成败」合并成一个函数 | 不做 | 五处判定集合不同（`pm` 的 success/failed、高德回执只认 `Success`、`error:` 与 `error` 混用是刻意的）。合并会把「只认 Success 的回执」和「包名/路径里带 error 的情况」判反，属行为回归，需要真机逐条回归才敢动 |
| 526 处空 catch 全量加日志 | 不做 | 绝大多数是该吞的（stderr 读线程收尾、驱动器/网卡枚举、弹框取消）；全加会把输出区刷满。真正「吞了用户看不到原因」的几处已修（`PushLines` / `SetExportPath` / `MapCmds` 的 rc / `FileBrowser` 上传下载） |
| `_inject_v13.py` 仍不能盲跑 | 部分 | 源文件已与页面同步（数据风险消除），但注入锚点会把 V13 块排到补丁段之后，重跑会改布局。已加两条断言并在 `AGENTS.md` §3 写明，下一步要动注入锚点 |
| `LineEdit.LAST_DRAWN` 的 14 处手工加减 | 不做 | 这是终端重画的账，改逻辑要真机逐键回归（上翻、退格、中文、粘贴）；已加契约注释 |
| `CmdRegistry.AllCmdNames()` 与三处分派清单对齐 | 不做 | 需要先把 Prefix/Program 的分派表暴露成数据，改动面比收益大；现状是手写 30 个名字，缺项只会少显示提示，不会执行错命令 |
| 目录级 `adb push/pull` 与 `taskkill` 的执行器合并 | 部分 | `taskkill` 进程名已按 ini 派生；整目录 push/pull 是 adb 内置递归，合并要改取消语义，得真机回归 |
| `GuiWeb` 剩余手拼 JSON（纯数字字段） | 故意保留 | 数字字段拼接没有转义风险；文本字段已全部走 `Json()`/`Util.JsonStr` |
| `Tbox.cs` 端口注释疑似互换 | 不做 | 帧字节来自外部 `正式环境.bat`，无源可核；按 R7「不猜状态先取证」保持原样 |
| `docs/STATE.md` 等 §4.1 文档同步 | 部分完成（第 9 批） | `04_STATUS.md` 已加 §7 补记；`代码导读.md` 已按现状校正 7 处（GuiWeb 行数/`OnWebMessage:2390`/`GetField:7458`、删 `GuiMain.cs` 与 `Cast.cs` 两行、投屏改指 `Scrcpy.cs`、V13 实际行号 `3763-5750`+`24769-25137`、§6.2 页面表重写为实际六个 `#page-*` 容器并注明投屏页已移除）；`MANIFEST.json` 已重生成（195 文件/4.78 MB），`verify_handoff.py` 的必需文件清单已去掉已删的 `_cs/Cast.cs`。剩余「测试用例/功能清单/用户手册」属文档改写，需你确认口径 |

以上「不做/部分」的项若你要求继续，我按对应的回归要求（真机取证步骤）逐条再做。

### 5.1 交接自检结果（2026-12-02 第 9 批后）

`python AI_HANDOFF/verify_handoff.py`：**通过 12 项 / 警告 4 项 / 必须修 1 项**。

- 必须修的 1 项是 `Node.js 找不到 node` —— 本机没装 Node，只影响 3 项静态检查（编译列表 / 功能清单 / ui.html 自检），与代码无关。
- 4 条警告同样来自「没 node」「没 ffmpeg」，没有代码/文件完整性问题。
- MANIFEST 哈希一致性、必需文件完整性此前报的错（缺 `Cast.cs`、17 个文件哈希不一致）已随清单更新与 `make_manifest.py` 重跑消除。
