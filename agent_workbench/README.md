# Agent 工作台

> **接手开发请先读 [HANDOFF.md](HANDOFF.md)** —— 那里有红线、已验证事实、踩过的坑和下一步任务。

给 Adb_Tool 新做的任务编排界面。**独立目录，不进主应用源码树。**

---

## 隔离规则（重要）

```
Adb_Tool/
├── adb_log_gui/webview2/     ← 主应用源码，本工作台**不往里写任何文件**
├── tools/extract_tokens.py   ← 只读 ui.html，输出到下面
└── agent_workbench/          ← 全部产物都在这里
    ├── agent.html
    ├── agent.css
    ├── agent.js
    ├── agent-bridge.js       ← 阶段二：iframe 侧通信桥（配对/超时/容错）
    ├── agent_host.js         ← 阶段三：父页宿主桥（转发/推主题/桩兜底）
    ├── gen/
    │   ├── tokens.css        ← 自动生成，勿手改
    │   └── components.css    ← 自动生成，勿手改
    ├── tests/                ← 协议内核 / 浏览器 E2E / UI 冒烟 / 嵌入态验收
    └── README.md             ← 本文件
```

**为什么这么严**：`adb_log_gui/webview2/` 里的文件会被 `build_gui.bat`
打进 `dist` 发布包。那里多一个文件，用户的安装包里就多一份永远用不到的
实验代码 —— 属于污染。

**嵌入阶段（阶段三）**才会把 4 个文件复制到 `dist/internal/`，
但**源码仍留在本目录**，不进主应用源码树。

---

## 样式从哪来

不手抄。全部由脚本从主界面抽取：

```bash
python tools/extract_tokens.py          # 生成
python tools/extract_tokens.py --check  # 只校验是否同步
```

| 文件 | 内容 |
|---|---|
| `gen/tokens.css` | 258 个令牌定义 / 3 套主题 / 48 条强调色矩阵 / 基础重置 / 无障碍媒体查询 |
| `gen/components.css` | 公共组件：`.btn`（25 条）、`.set-seg`、`.h5-seg` |

**主界面改动后必须重跑**，否则样式会漂移。`--check` 用一个 md5 判断是否同步。

### 一个已知限制

主界面**没有**通用的 `.inp` / `.card` / `.mini-btn` —— 输入框是各页面自己写的
（`qinp` / `mk-inp` / `clu-inp`），卡片只有 `diag-card`（页面专属）。

所以 `agent.css` 里的卡片和输入框是**新建**的，但每一处颜色/圆角/间距都取自令牌，
视觉与主界面一致。

---

## 当前状态：阶段二完成（通信桥）

阶段一保留的三栏布局与 4 个视觉样例任务仍可直接打开查看；
**新发任务一律走真实通信桥**。

已完成：
- 三栏布局（任务列表 / 执行时间线 / 步骤详情）、步骤折叠、主题接收
- `agent-bridge.js`：id 配对、默认 30s 超时、乱序/并发、孤儿/重复回包识别
- 三个 op：`adb.shell {cmd}` / `fs.read {path}` / `logcat.tail {n}`
- `fs.read` 路径白名单（发送前拒绝，C# 侧仍需再校验一次）
- 失败步骤整卡标红，详情面板显示 `err`；桥状态显示待回包数

**独立打开即可看**（不需要主应用）：双击 `agent.html`。
此时桥启用本地桩（走真实 `postMessage` 回路），可用
`AgentBridge.stub.configure({mode:'fail'|'drop'|'duplicate'})` 演示容错。
嵌入 iframe 时桩自动关闭，只认父页回包。

一键验收：

```bash
python agent_workbench/tests/run_tests.py
```

实测结果：协议内核 11/11、浏览器四段协议 6/6、UI 冒烟 4/4、样式漂移检查 PASS。
浏览器测试用真实 iframe + `postMessage`，`bridge-browser.html` 会打印
四段协议中 `agentreq` / `agentres` 的实际 JSON。

---

## 阶段三已完成（嵌入主应用）

`ui.html` 只做增量：新增页签、iframe 容器块、三处 `pushThemeToAgent()`；
旧 `<script src="agent.js">` 换成 `<script src="agent_host.js">`。
`switchTab` 未改，页签激活态由宿主桥的 MutationObserver 同步。

`build_gui.bat` 从 `agent_workbench/`（不是 `webview2/`）复制 7 个文件：
`agent.html` / `agent.css` / `agent.js` / `agent-bridge.js` / `agent_host.js`
以及 `gen/tokens.css` / `gen/components.css`，并建立 `internal\gen\` 目录。
源码目录 `adb_log_gui/webview2/` 里遗留的旧 agent 文件不再参与打包。

**验收**：`python agent_workbench/tests/phase3_verify.py`（6/6）。
它组装与 dist 等价的临时目录，用真实 iframe 验证页签、请求往返与主题联动。

**当前 C# 还没有 `case "agentreq"`**：宿主桥转发后 60ms 无真实回包时，
由本地桩返回三个 op 的示意数据（界面能跑通，但不是真实 adb 执行）。
真实回包先到会自动取消桩；C# 接上后删除桩分支即可。

---

## 通信协议

```
agent  → 父页   { __agent:1, type:'req', id:'r-0017', op:'adb.shell', args:{cmd} }
父页   → C#     { kind:'agentreq', id:'r-0017', op, args }
C#     → 父页   { kind:'agentres', id:'r-0017', ok, data, err }
父页   → agent  { __agent:1, type:'res', id:'r-0017', ok, data, err }
```

主题同步：

```
父页 → agent  { __agent:1, type:'theme', theme, accent(HEX), accentSoft, onAccent, fsize }
```

**为什么必须走父页转发**：WebView2 只往顶层文档注入 `chrome.webview`，
iframe 里拿不到。这一点无法绕过。

**为什么 accent 要传 HEX 而不是名字**：iframe 里没有 `[data-accent="blue"]`
这类规则，传 `'blue'` 是无效 CSS 值。父页算好 HEX 再推，agent 侧直接 `setProperty`。

### 桥的调用方式与错误码

```js
AgentBridge.request('adb.shell', { cmd: 'getprop ro.product.model' })
  .then(res => { /* res.id / res.op / res.data / res.ms */ })
  .catch(err => { /* err.code / err.id / err.op / err.err */ });
```

| `err.code` | 含义 |
|---|---|
| `timeout` | 超过 30s（或单例指定的 `timeoutMs`）没有回包 |
| `remote` | C# 回包 `ok:false`，原文在 `err.err` |
| `invalid_arg` | 参数非法 / `fs.read` 路径不在白名单 |
| `unsupported_op` | 不在三个 op 白名单内 |
| `post_failed` | 无法向父页投递消息 |

桥只暴露 `request / on / off / stats / configure / postReady / handleResponse`。
主题的 `type:'theme'` 与 `type:'res'` 由桥统一接收并分发事件，页面不再自己监听 `message`。

**安全边界**：前端白名单只用于"早失败"。真正的目录限制必须在 C# 侧
处理 `kind:'agentreq'` 时再校验一次；阶段三接宿主时不要漏掉。
