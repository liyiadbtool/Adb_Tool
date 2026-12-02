# 缺陷记录（2026-11-27）

> 仅记录，未改代码。每条含：现象 / 设备实测 / 根因判断 / 影响 / 修法建议。

---

## D5 车机「车型 / SOC 版本 / MCU 版本」三项整体错位一格

**现象**：诊断页「车机」卡片三行值对不上标签。

截图显示：

```
车型        GAC_T68_IDC_S1B4_261126_1258F_D
SOC 版本    T68_IC2015_01_21.777_261125_R
MCU 版本    12
```

**设备实测**（当前连接设备 `b09acfa2`，逐条 `getprop`）：

| 属性 | 实际值 | 应属字段 |
|---|---|---|
| `sys.product.gacvehicleplatform` | `110` | ？（见“待确认”） |
| `ro.product.version.short_name` | `GAC_T68_IDC_S1B4_261126_1258F_D` | 车型 |
| `sys.vehicle.mcu.version` | `T68_IC2015_01_21.777_261125_R` | MCU 版本 |
| `ro.build.version.release` | `12` | Android 版本 |
| `ro.product.version.tier1.hw.platform` | `GACNE_8295_DESAY` | ？（SOC 平台） |

**对照结论：三行整体上移了一格**

```
界面上「车型」显示的是 keys[1]（short_name）
界面上「SOC 版本」显示的是 keys[2]（mcu.version）
界面上「MCU 版本」显示的是 keys[3]（ro.build.version.release = 12）
```

`12` 正好是 Android 版本值 —— 这是错位一格的直接证据（不是“MCU 真的返回 12”）。

**根因判断（高置信）**

`CarInfo.LoadCarInfo()` 用 `##i` 标记切分：

```csharp
sb.Append("echo '##").Append(i).Append("'; ");
sb.Append("getprop ").Append(CAR_KEYS[i]).Append("; ");
...
string[] parts = ParseMarkedTextN(all, CAR_TOTAL + 1);
for (int i = 0; i < CAR_TOTAL; i++) CAR_VALS[i] = parts[i];
```

若 `ParseMarkedTextN` 把**第一个标记之前的空串**算作 `parts[0]`，
则 `CAR_VALS[i] = parts[i]` 整体前移一格，与现象完全吻合。
（同样的风险点：`echo` 输出的 `\r\n` 未 trim 时，值会带尾随 `\r`。）

**待确认（需要业务口径）**

1. 「车型」到底取 `short_name` 还是 `gacvehicleplatform`？
   - `short_name` = `GAC_T68_IDC_S1B4_261126_1258F_D`（看着像车型+日期版本）
   - `gacvehicleplatform` = `110`（看着像平台代号）
2. 「SOC 版本」取哪个？
   - 候选 `ro.product.version.tier1.hw.platform` = `GACNE_8295_DESAY`
   - 或 `ro.soc.model` / `ro.board.platform`
3. 若确认车型=SOC 用同一条 `short_name`，则需拆成两个字段分别取。

**影响范围**

- 诊断页「车机」卡片三行全部错误
- 顶栏车型显示（`DEV_PLAT/DEV_SOC` 按索引取 `CAR_VALS[0]/[1]`）同样错位
- 「环境诊断 → 对比」里 SOC/MCU 参与比较，结论不可信

**修法建议（待确认后再动）**

```
① 先修 ParseMarkedTextN 的下标基准（parts[0] 应为 key0 的值）
② 逐个字段 trim() 去掉 \r
③ 按确认后的口径调整 CAR_KEYS 与 CAR_LABELS 的对应关系
④ 加一条自检：解析后每个值必须“不像属性名、不含 ##”，否则判失败
```

**优先级**：高（信息全错，且会误导排查结论）

---

## D6 文件页右侧「设备」读不到目录：显示「设备 0 项 / 目录不存在: /」

**现象**：文件 → 数据互传，右侧设备栏空白，提示「目录不存在: /」；标题栏写「设备 0 项」。

**设备实测**（同一台 `b09acfa2`，刚从 PC 侧执行）：

```
adb shell "ls -la '/' 2>&1"      → 正常输出 36 项（acct/apex/avm_config/bin/…）
```

说明 **`ls` 命令本身没问题**，问题不在列目录实现。

**判断：不是“目录不存在”，是程序没识别到设备**

```
"设备 0 项"  ← App.DEVN == 0
```

程序在 `DEVN == 0` 时仍会发 `fslist`，adb 无 `-s` 目标 → 返回空/报错，
前端按 `FsDeviceList` 里的关键字判断（`no such file` → 「目录不存在」），
于是把“没连上设备”显示成了“目录不存在”。**文案误导，掩盖了真实原因。**

**可能原因（按可能性）**

1. **启动时设备未连接**：程序启动即统计一次设备数，之后只有「设置 → 设备管理 → 刷新」或重连才更新
2. **adb server 冲突**：程序自带 `platform-tools\adb.exe`，与外部 adb（版本不同）抢 server，端口占用时列表为空
3. **多设备/授权**：`adb devices` 显示 `unauthorized` 或离线时同样计入 0 项

**核实方法（不改代码）**

```
① 设置 → 设备管理：看设备数量与序列号是否为 0
② 点「刷新」：能否出现 b09acfa2
③ 若仍是 0：PC 上执行 platform-tools\adb.exe kill-server，再回程序刷新
```

**建议修法（记录，未执行）**

```
① DEVN == 0 时不要发 fslist，前端直接提示"未连接设备，点此刷新"
② 错误文案区分三态：未连接 / 无权限 / 真的不存在
③ 设备上线后自动触发右侧刷新（fsOnDeviceOnline 已有钩子，确认是否被调用）
④ 启动时若检测到 0 设备，后台每 5 秒重试一次，最多 3 次
```

**优先级**：高（功能不可用，且错误提示指向错误方向）

---

## D7 设置里「设备端日志等级」点击 V/D/I/W/E 无效（选中态不变）

**现象**：点齿轮浮层里的 D，按钮不切换，设备端也没变化；「本工具显示」同理。

**根因（代码层，已定位到行）**

`initLogPill()` 里：

```js
var pop = $('v15-logpop');
if (!pop) { pop = buildLogPop(); }      // ← 只创建，没有 append 到 document
pop.addEventListener('click', function(ev){ ... });   // ← 监听绑在这个游离节点上
```

`buildLogPop()` 返回的是**尚未挂到文档**的节点，`$()` 用的是 `getElementById`，
游离节点查不到。于是：

```
① init 时创建 popA（游离），把 click 监听绑在 popA
② 打开时 $('v15-logpop') 返回 null → buildLogPop() 再建 popB
③ attachPop(popB) 把 popB 挂到 body —— popB 没有任何 click 监听
④ 用户点按钮 → 无监听 → 什么都不发生
```

`attachPop()` 的注释也写明“弹窗已经挂到 body，不再是 pill 的后代”，
监听本应绑在“挂载之后”的节点上，实际绑在了被丢弃的那一个。

**对照**：同一段代码里 `p.onclick = function(ev){ ev.stopPropagation(); }` 是
在 `buildLogPop()` 内部设置的，所以 popB 有 stopPropagation、没有业务逻辑 ——
表现为“点了没反应，但也不会把浮层关掉”。

**影响**

- 设备端 `persist.log.tag` 设置不了（功能完全不可用）
- 本工具显示级别也切不了
- 界面上没有任何错误提示，用户只能以为“点错了”

**建议修法（记录，未执行）**

```
① buildLogPop 里直接绑定业务 click（与 p.onclick 同处），或
② attachPop 成功后统一 addEventListener，或
③ 改 document 级委托：closest('#v15-logpop') 再判断 BUTTON
④ 顺带检查 v15-devpop 是否同一写法（设备管理浮层）
```

**验证方式**：打开浮层点 D，按钮 `on` 类应切换，且发出 `logset` 请求。

**优先级**：高（功能不可用 + 静默失败）

---

## D8 APK 管理「卸载」不生效：命令用了 `adb uninstall`，但工具在设备 shell 里执行

**现象**：APK 管理 → 选应用 → 卸载APK，界面报「卸载失败」。

**根因（已定位 + 设备实测）**

工具执行 shell 命令的方式是（`Adb.cs ShellCall`）：

```csharp
full = "cd '" + cur + "' && " + cmd;
AdbCall(new List<string> { "shell", full }, ...)
```

即所有命令都在**设备的 shell** 里跑。而 `ApkCmds.UninstallPkg` 用的是：

```csharp
int rc = ShellCall(CUR, "adb uninstall " + pkg, out o, out e);
```

设备 shell 里**没有 `adb` 这个命令**。设备实测：

```
$ adb shell "adb uninstall com.example.foo"
/system/bin/sh: adb: inaccessible or not found

$ adb shell "pm uninstall com.example.foo"
Failure [DELETE_FAILED_INTERNAL_ERROR]   ← pm 命令本身存在、能执行
```

**为何 fallback 也没救回来**：代码里确实写了“adb 失败就退 pm”：

```csharp
if (rc != 0 && (o + e).Trim().Length == 0)   // ← 条件太窄
    rc = ShellCall(CUR, "pm uninstall " + pkg, out o, out e);
```

但 `adb: inaccessible or not found` 会写入 stderr → `(o+e)` **非空** →
退 pm 的分支**永远不触发** → `UninstallSucceeded("adb: inaccessible...")` = false → 卸载失败。

**结论**：不是“卸载该用什么命令”的问题，是**执行环境与命令不匹配**：
设备端卸载应直接用 `pm uninstall`，不是 `adb uninstall`。

**对照（同文件其它动作都正确）**

| 动作 | 命令 | 是否正确 |
|---|---|---|
| 清理数据 | `pm clear` | ✓ 设备端命令 |
| 关闭进程 | `am force-stop` | ✓ 设备端命令 |
| 卸载 | `adb uninstall` | ✗ 主机端命令，设备 shell 没有 adb |
| 查询路径 | `pm path` | ✓ |

**建议修法（记录，未执行）**

```
① UninstallPkg 直接用 ShellCall(CUR, "pm uninstall " + pkg, ...)
② 若担心某些机型 pm 不支持，fallback 条件改成「输出含 not found / inaccessible」
   而不是「输出为空」
③ UninstallSucceeded 的正反向判定保留（pm 输出同样是 Success / Failure）
```

**优先级**：高（功能完全不可用）

---

## D9 全仓扫描：还有 8 处「主机命令误在设备 shell 执行」

**排查方法**：`ShellCall`/`ShellCapture` 都走 `adb shell "cd ... && cmd"`（设备端执行），
`AdbCall` 才是主机端 adb。据此把所有“命令对、环境错”的地方筛出来。

**结论：共 9 处**（含 D8 的 uninstall）。设备 shell 里没有 adb/root/remount/disable-verity/pull 这些命令。

| 文件 | 行 | 实际命令 | 应为（主机端） | 影响 |
|---|---|---|---|---|
| ApkCmds.cs | 116 | `adb uninstall` | `pm uninstall`（设备端） | 卸载无效（D8） |
| AutoTask.cs | 369 | `pull` | `adb pull`（AdbCall） | 拉文件失败 |
| HeapDump.cs | 271 | `pull` | `adb pull`（AdbCall） | 堆栈拉取失败 |
| Voice.cs | 789 | `remount` | `adb remount`（AdbCall） | remount 失败 |
| Voice.cs | 802 | `disable-verity` | `adb disable-verity`（AdbCall） | 失败 |
| Voice.cs | 782 | `root` | `adb root`（AdbCall） | 提权失败 |
| Cluster.cs | 217 | `root` | `adb root`（AdbCall） | 提权失败 |
| MapCmds.cs | 234 / 358 | `root`（ShellCapture） | `adb root`（AdbCall） | 提权失败 |
| MapCmds.cs | 237 / 362 | `remount`（ShellCapture） | `adb remount`（AdbCall） | remount 失败 |

**为什么多数是“静默失败”**

- `root` / `remount` 的调用处大多只 `Hint(输出)` 或 `try{}catch{}`，输出为空就跳过；
- 设备 shell 报 `/system/bin/sh: root: not found`，但很多地方没做 rc 判定，
  于是既不报错也不生效 —— 比 uninstall 更隐蔽。

**正确映射（供修复参考）**

```
主机端命令（用 AdbCall，不套 shell）：
  adb root / remount / disable-verity / enable-verity / pull / push /
  install / uninstall / forward / reverse / tcpip / connect / reboot / devices

设备端命令（用 ShellCall，即 adb shell 里）：
  pm / am / getprop / setprop / settings / dumpsys / ls / find / rm /
  mv / mkdir / cat / stat / test / sync / whoami / id / ps / kill /
  logcat / wm / monkey / tc / ifconfig / df / awk / grep / tr
```

**建议修法**

```
① 主机命令统一改 AdbCall（注意带 -s SERIAL 定位设备）
② 补自检：扫描 ShellCall 参数是否以 主机命令词 开头，是则报警
③ root/remount 调用处补 rc 判定，失败要有明确提示（不能吞）
```

**优先级**：高（影响 VR 提权、地图、堆栈拉取、卸载等多条链路）

---

## D12 设备离线时点指令，卡片永久停在「执行中/加载中」，切页才恢复

**现象**：设备不在线（已识别为离线）时点指令卡片 → 卡片转圈 + 副标题"执行中…"，
一直不结束；切一次页面（重渲染）就恢复正常。

**根因（代码定位到行，100% 可复现）**

`runQuickAt()`（`ui.html:15466` 起）里，**先**把卡片置为 running，**后**才判断设备是否在线：

```js
if(card){
  _quickRunningCard = card;                 // 15476
  card.classList.remove('done');
  card.classList.remove('error');
  card.classList.add('running');            // ← 先标"执行中"
  setCardIcon(card, 'running');
}

// R1 兜底：设备未连接
var _c = String(it.cmd || '');
if (!_online && _c.indexOf(':url') !== 0) {
  toast('设备未连接');
  return;                                   // ← 直接 return，没有回滚上面三件事
}

_busy[0] = true;
addPendingRow(it.cmd);
post('quick', it.cmd);                      // ← 因为 return，这句根本没执行
```

于是形成死锁：

```
① 卡片被标 running（转圈 + "执行中…"）
② 走到离线判断 → toast → return
③ running 没撤、_quickRunningCard 没清、_busy 没置
④ 没发 post('quick') → 后端不会回 begin/end
⑤ endRun 永远不执行 → 卡片永久"执行中"
⑥ 切页触发 renderQuickItems 重建 DOM → 状态"看起来"恢复
```

**为什么"切页就好了"**：切页会把卡片 DOM 整体重建，class 上的 `running` 随旧节点一起丢弃，
看起来恢复；但这是**假恢复**——`_quickRunningCard` 仍指向被丢弃的旧节点。

**连带风险**

```
· _quickRunningCard 残留指向已脱离文档的节点
· 下一次真正执行时，endRun 可能对这些旧节点做 classList 操作（无效）
· 若用户连续快速点击，可能出现"上一张卡还在转"的错觉
```

**修法建议（记录，未执行）**

```
① 把「设备在线判断」提到置 running 之前（最简单、最安全）
② 或在离线分支里显式回滚：
     card.classList.remove('running'); setCardIcon(card,'idle');
     _quickRunningCard = null;
③ 统一收口：任何 early return 都要走同一个"撤销 pending 态"的函数
④ 加一条自检：离线点击后卡片不含 running 类、_quickRunningCard 为 null
```

**优先级**：高（离线是常见状态，且表现为"卡死"，用户会以为工具坏了）

---

## D13 全屏态下任务栏收起/展开后，窗口脱离工作区（界面超出屏幕）

**现象**（截图）：全屏 → 鼠标移到任务栏 → 任务栏收起 → 再展开 → 全屏界面异常：

- 内容整体贴左上，左侧导航被裁掉一截
- 底部状态栏被任务栏压住（截图底部能同时看到应用状态行和任务栏图标）
- 窗口矩形明显大于工作区

**触发路径**

```
① 最大化（全屏）
② 任务栏自动隐藏收起（WorkingArea 变大）
③ 任务栏再次展开（WorkingArea 变小）
④ 窗口仍保持 ② 时候的矩形 → 超出屏幕
```

**与 D2 的关系**

D2 修的是**进入最大化那一刻**的边界（`WM_GETMINMAXINFO`）；
但这条路是**最大化之后工作区发生变化**，`WM_GETMINMAXINFO` 不会再被调用，
窗口也不会自己缩回来。

**为什么现有的事件订阅没兜住**

`GuiWeb.cs` 里订阅的是：

```csharp
SystemEvents.DisplaySettingsChanged += ...   // 分辨率/DPI 变化才触发
```

而**任务栏自动隐藏/展开、任务栏高度变化不会触发 `DisplaySettingsChanged`**，
Windows 是通过 `WM_SETTINGCHANGE`（`lParam = "TraySettings"`）通知的。
所以这条路径完全没有被监听 → 窗口不会重算边界。

**建议修法（记录，未执行）**

```
① WndProc 处理 WM_SETTINGCHANGE，lParam 为 "TraySettings" 时：
     重算 Screen.WorkingArea → 若最大化态且越界，SetWindowPos 到工作区
② 或（更稳）在最大化态监听 WM_WINDOWPOSCHANGED / WM_SIZE，
     发现 Bounds 超出 WorkingArea 就纠正一次（带重入锁，避免 D2 那种自激闪烁）
③ 加防抖：任务栏动画期间会连续发消息，200ms 内只纠正一次
④ 复用 D2 的 _fixingMax 重入锁，避免又出现"上下闪"
```

**优先级**：高（全屏是常用状态，界面被裁会影响操作）

---

## D14 投屏页（Scrcpy）搜索失效：搜出结果但屏幕还是投屏页内容

**现象**：在「Scrcpy投屏」分组下，搜索框输入「重启」，标题变成"搜索结果"，
但主区域显示的还是「屏幕投屏 / 仪表投屏」的卡片，看不到搜索结果。

**根因（代码定位）**

实际生效的搜索渲染是 `window.renderSearchResults`（`ui.html:21571`）。
它在渲染前会隐藏其它面板，但**漏了投屏面板**：

```js
var panel = document.getElementById('vr-panel');        if (panel) panel.style.display = 'none';
var ttR0  = document.getElementById('tt-row2');         if (ttR0)  ttR0.style.display  = 'none';
var ap    = document.getElementById('apk-panel');       if (ap)    ap.style.display    = 'none';
var np    = document.getElementById('netsim-panel');    if (np)    np.style.display    = 'none';
var cp    = document.getElementById('custom-panel');    if (cp)    cp.style.display    = 'none';
var g0    = document.getElementById('quick-grid');      if (g0)    g0.style.display    = '';
// ↑ 没有 cast-panel
```

而投屏面板正是靠它显示/隐藏的（`ui.html:14724`）：

```js
castPanel.style.display = (g.panel === 'cast') ? '' : 'none';
```

所以链路是：

```
在 Scrcpy 分组 → cast-panel display=''
在搜索框输入 → _quickFilter 有值 → renderSearchResults()
  → 隐藏了 apk / netsim / custom / vr，唯独没隐藏 cast-panel
  → cast-panel 仍占据主区域，搜索结果的 #quick-grid 被挤到下面（看不见）
  → 用户看到"标题变了、内容没变" = 搜索失效
```

**为什么在其它分组能搜**：那些分组用的是 items 卡片（无 panel），
`cast-panel` 本来就是 `display:none`，所以不受影响。

**修法建议（记录，未执行）**

```
① renderSearchResults 里补一行：
     var castP = document.getElementById('cast-panel'); if (castP) castP.style.display = 'none';
② 更好的做法：抽一个 hideAllPanels()，搜索/切分组都调它，避免下次又漏一个
③ 加自检：搜索态下 cast/apk/netsim/custom/vr 五个面板都必须 display:none
```

**优先级**：高（投屏页是常用分组，搜索完全不可用）

---

## D15 搜索结果卡片 hover 时顶部被遮挡

**现象**：搜索结果里鼠标移到卡片上，卡片顶部（圆角/上边框）被切掉或盖住。

**已知相关样式**

```css
/* ui.html:1207 —— 悬停时加阴影 */
@media (hover:hover){
  .qcard:hover{ border-color:var(--accent); box-shadow:var(--shadow-md); }
}

/* ui.html:374 —— 滚动容器裁掉溢出 */
.quick-scroll{ flex:1; min-height:0; overflow-y:auto; overflow-x:hidden; }
```

**两个可疑点（需一次实测确认）**

```
A. 溢出裁剪：.quick-scroll 的 overflow 会把 hover 阴影/外扩部分裁掉，
   第一行卡片最明显（阴影往上长，正好被容器上边缘切掉）
B. 网格行高：搜索结果按 data-g/data-j 渲染，若某张卡带 .hasinp（输入框），
   行高变化会让相邻行在 hover 时视觉重叠
```

**确认方法（不改代码）**

```
① 把搜索区滚到底部再看 hover —— 若底部卡片不被裁，则是 A（容器边缘裁剪）
② hover 一张不带输入框的卡 —— 若正常，则是 B（hasinp 行高）
③ 用开发者工具看 hover 那张卡的 boundingRect.top 是否 < 容器 rect.top
```

**修法方向（按原因二选一）**

```
若 A：给 .quick-scroll 留 padding-top（或 hover 不用外扩阴影，改成 inset 描边）
若 B：给 .qcard 固定 min-height，或给行容器加 row-gap 抵消
```

**优先级**：中（视觉问题，不影响点击）

---

## D16 指令执行中点击「停止/暂停」无效（长驻命令尤其明显）

**现象**：卡片指令正在执行（绿灯/执行中/输出在滚），点停止按钮没反应，任务继续跑。

**根因（代码链路，三条叠加）**

**① 长驻命令不登记到槽位进程表**

`RunRaw`（`Adb.cs:186`）：

```csharp
if (PERSIST_CHANNEL)
{
    Process prevP = PERSIST_RUNNING;
    if (prevP != null) { try { if (!prevP.HasExited) prevP.Kill(); } catch { } }
    PERSIST_RUNNING = p;          // ← 只记独立引用，不写 RUNNING_SLOTS
}
else
{
    RUNNING = p;
    RUNNING_SLOTS[slot] = p;      // ← 只有普通命令登记
}
```

而 `IsPersistentCmd` 把这几类都判为长驻（`GuiWeb.cs:4177`）：

```
monkey / logcat -f / scrcpy-server / app_process
```

**② 停止只杀槽位表里的进程**

`StopWorker`（`GuiWeb.cs:4102`）：

```csharp
_stopRequested[slot] = true;
App.GUISTOP = true;
if (App.REC_GRAB_RUNNING[slot]) { App.StopRecGrab(slot); return; }
if (!App.KillRunning(slot))                 // 长驻命令没登记 → 返回 false
{
    if (App.RUNNING != null && !App.RUNNING.HasExited) App.RUNNING.Kill();   // persist 路径没设 RUNNING → 杀不到
}
```

**③ 设备侧只清了两类**

`KillDeviceSidePersistent`（`GuiWeb.cs:4152`）：

```bash
pkill -f com.android.commands.monkey; pkill -f 'logcat -f'
```

`scrcpy-server` / `app_process` **不在清理列表**里。

**④ 停止标志写了没人读**

```
_stopRequested[]  → 全仓只有写入与清零，没有任何读取点（死标志）
GUISTOP           → 只有 TaskCmds.cs:1941 读过一次
```

**结果**：点停止后，PC 端进程没被杀、设备端进程按类型可能还在跑、
worker 也不检查停止标志 → 命令照常执行到结束，界面一直"执行中"。

**建议修法（记录，未执行）**

```
① 长驻命令也登记：PERSIST_RUNNING 之外补 RUNNING_SLOTS[slot] = p
② StopWorker 增加：if (App.PERSIST_RUNNING 未退出) Kill()
③ 设备侧 pkill 列表补 scrcpy / app_process
④ 让 worker 在长等待/循环处读 _stopRequested[slot]，命中即收尾
⑤ 停止后立即 PushEnd(false)，不要等命令自己退出（UI 才有反馈）
```

**优先级**：高（用户无法中断长任务，只能杀进程重开）

---

## D17 终端：CUR 失效导致「车机信息整体错位 + cd .. 失败 + ls 报断连」

**现象**（用户日志）：

```
车型      GACNE_AHT_IDC_S2_261125_1503F_D     ← 实际是 short_name
SOC 版本  AHT_IDM_01_42.290_261118_R
MCU 版本  12                                  ← 实际是 Android 版本
Android   HACRA3G30S1S02426
...
存储      Physical size: 2880x1620;           ← 实际是分辨率
屏幕分辨率 -

cd ..   → 进入失败：目录不存在 '..'
ls      → 查询失败：设备连接中断
```

**根因（一条链）**

提示符里的路径是 `/iflytek_a/iflytek/res/T09M/SRRes`，而当前设备是 AHT。
实测该目录**在这台设备上不存在**：

```
$ adb shell "cd '/iflytek_a/iflytek/res/T09M/SRRes' && echo OK || echo FAIL"
FAIL
/system/bin/sh: cd: ... : No such file or directory
```

而 `ShellCall` 原来把所有命令拼成：

```csharp
string full = "cd '" + cur + "' && " + cmd;
```

`&&` 会**短路**：cd 失败 → 后面整条不执行。

对车机信息采集来说，后果是**第一个标记 `##0` 被跳过**：

```
预期输出            实际输出
  ##0                 156            ← 少了一行标记
  156                 ##1
  ##1                 GACNE_AHT...
  GACNE_AHT...        ...
```

`ParseMarkedTextN` 按"标记出现顺序"计数，于是把 `##1` 当成第 0 段 →
**所有字段整体上移一格**（MCU 显示成 Android 12 就是这么来的）。

同一个失效 CUR 也解释了另外两条：

```
cd ..   → 实际执行 `cd '<失效CUR>' && cd '..'` → 第一条就失败 → 报"目录不存在 '..'"
ls      → 同上，输出为空 + rc≠0 → 被归类成"设备连接中断"（误报）
```

**修复（已改）**

```csharp
// ShellCall / ShellCallStream：
full = "cd '" + c + "' 2>/dev/null; " + cmd;   // 分号，cd 失败不短路
```

**验证（同一条命令，换分号后）**

```
markers seen: 4
车型 => 156
SOC  → GACNE_AHT_IDC_S2_261125_1503F_D
MCU  → AHT_IDM_01_42.290_261118_R
Android => 12
```

值全部对齐，错位消失；`cd ..` / `ls` 也不再被 CUR 拖累。

**还需要跟进（记录）**

```
① 换设备/设备上线时应校验 CUR 是否仍存在，失效就回落到 /（提示符别停在幽灵路径）
② ParseMarkedTextN 可加自检：seen < n 时说明标记缺失，应报"采集不完整"而不是硬塞
③ "设备连接中断"文案要区分"cd 失败 / 目录不存在 / 真的断链"   ← 2026-12-02 已修，见 D20
④ jump 点 logs 指向 /log/android_log/androidlog，在该设备不存在 → 需按机型配置
```

**优先级**：高（信息错位会误导判断，且现象像"设备问题"）

---

## D20 终端：空目录被误报「查询失败：设备连接中断」（D17 遗留③的落地修复）

**现象**（用户截图 + 原话「设备在线为什么不能查询？怎么出现功能回退了？」）：

```
设备在线（● 311b4567 在线）
ls /data/anr   →  × 查询失败：设备连接中断
```

用户第一反应是"以前修过的问题又回来了"。实测该目录**存在、可读、只是没有可见条目**：

```
$ adb shell "ls -ld /data/anr"
drwxrwxr-x 2 system system 3452 1970-01-01 08:00 /data/anr
$ adb shell "ls -1pF /data/anr 2>&1"
（空输出，rc=0）
```

**根因**：`LsRender()` 在解析之前先判空输出就直接定罪：

```csharp
if (string.IsNullOrEmpty(outStr))
{
    Fail("查询失败：设备连接中断");   // ← 空目录也被判成断连
    return;
}
```

可「目录为空」是**正常结果**（rc==0，命令正常返回），后面那段 `items.Count == 0 → 显示（空）`
的分支永远走不到。同类病灶还有三处：

| 位置 | 原写法 | 问题 |
|---|---|---|
| `LsRender` | 空输出 → 断连 | 空目录被冤枉 |
| `LsCall` | `out e` 后就丢掉 | adb 层的 `error: device offline` 只在 stderr，上层看不见 |
| `LsRender` 诊断 | 只读 stdout | 同上，证据不全 |
| `DoCd` | 含 `not found` → 断连 | `No such file` / `sh: cd: not found` 都中招 |

**修复**（`_cs/Adb.cs`）：

1. `LsCall` 增加 `out string errStr`，不再丢弃 stderr；三档降级判断改用 `MergeStream`
2. 新增 `LooksOffline()`：只认 `error: device` / `device not found` / `device offline` /
   `error: closed` / `no devices` / `not connected` 这类**adb 原话**，绝不拿"输出为空"当断连证据
3. `LsRender` 改为证据优先：permission denied → 路径不存在 → 不是目录 → 断连原话 →
   命令缺失 → `rc != 0` 兜底 → 最后才是（空）。删掉原来抢跑的 `IsNullOrEmpty` 分支
4. 空目录正常收尾：`（空）` + `该目录可读，没有可见条目（隐藏项用 ls -a）`，`CMD_OK = true`
5. `DoCd` 的 `not found` 拆成"断连原话"与"路径不存在或不可访问"两种

**顺带修的新暴露问题**：`ls /sdcard` 明明有 15 项却显示（空）。
`/sdcard` 是符号链接（`-> /storage/self/primary`），toybox `ls -1pF /sdcard`（不带尾斜杠）
只回一行 `/sdcard@`，被"跳过自己"的规则吃掉。现在先 `test -d`：

* 是目录 → 补斜杠重列一次
* 是普通文件 → 把它自己显示出来（`共 1 项 · 这是单个文件`）

**真机验证**（311b4567 / A8R / SA8295 / Android 12）

| 命令 | 修复前 | 修复后 |
|---|---|---|
| `ls /data/anr` | × 设备连接中断 | （空）该目录可读 · rc=0 |
| `lsf /data/anr` | × 设备连接中断 | （空）· rc=0 |
| `ls /sdcard` | （空） | 共 15 项 · 目录 8 · 文件 7 |
| `ls /sdcard/max.uuid` | （空） | 单文件 1 项 · rc=0 |
| `ls /data/nosuchdir` | × 设备连接中断 | × 路径不存在 · rc=1 |
| `cd /data/nosuchdir` | × 设备连接中断 | × 目录不存在 · rc=1 |
| `cd /sdcard` | √ | √ 已进入 /storage/emulated/0 |

**为什么用户会觉得"回退了"**：D17 当时把 ③ 明确记为遗留项（只修了 CUR 短路那条链），
本轮才真正落地。属于**未修完的遗留项**，不是新引入的回归。

**优先级**：高（把合法空结果说成故障，用户没法信任"设备在线"这个状态）
