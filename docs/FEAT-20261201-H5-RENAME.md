# H5 管理：分组重命名（2026-12-01，第 26 批）

## 1. 用户原话与现状

> 「H5 管理添加的分组不能重命名，要增加下重命名功能」

改之前的实情：分组名只在「+ 添加分组」那一次输入框里写死，建完之后没有任何入口能改。
分组头当时只有五个元素：

```
[折叠箭头] 组名 [计数]  ……  [+ 添加]  [×]
```

组名 `<span class="h5-gname">` 的 `onclick` 已经被「折叠 / 展开」占用了，所以
**不能**在组名上再挂一个改名点击（点一下到底该折叠还是改名，说不清）。

## 2. 做法：一个弹窗两用，不另起一套 DOM

没有新建弹窗。「添加分组」那个自绘弹窗（第 20 批 S6 为了摆脱原生 `prompt()`
的白框做的，`#h5g-mask` + `#h5g-name` + `#h5g-err`）直接复用：

| | 新建模式 | 改名模式 |
|---|---|---|
| 触发 | 左上「+ 添加分组」 | 分组头「改名」按钮 |
| 标题 | 添加分组 | 重命名分组 |
| 输入框 | 空 | 预填旧名并全选 |
| 提交 | `groups.push({...})` | 找到同 id 分组改 `name` |

状态位只有一个：`_h5.editGid`。空 = 新建，非空 = 正在改哪个分组。
`h5AddGroupClose()` 里统一清零 —— 点 ×、按 Esc、点遮罩空白处三条关闭路径都走它，
所以不会有"关掉弹窗但改名模式还残留着，下次点添加分组却变成改名"这种脏状态。

### 2.1 改名的三道校验（沿用并微调原有逻辑）

1. **非空**：`trim()` 后为空 → 提示「分组名不能为空」，弹窗不关；
2. **不与其它分组重名**：循环里 `if (_h5.groups[i].id === editing) continue;`
   —— 跳过自己，否则"只改大小写/原样点确定"会被判成重名（新加的这行是关键）；
3. **改回原名的短路**：名字跟旧的一样就直接关弹窗，不弹 toast 打扰。

## 3. 改动清单

| 文件 | 改了什么 |
|---|---|
| `adb_log_gui/webview2/ui.html` | `_h5` 加 `editGid`；`h5Render()` 分组头加「改名」按钮；新增 `h5RenameGroup()`；`h5AddGroup()` / `h5AddGroupClose()` / `h5AddGroupCommit()` 改成两用；弹窗标题 `<span>` 加 `id="h5g-title"` |
| `_gate_invariants.py` | 新增 `A42_ADDS`（onclick `h5RenameGroup`、id `h5g-title`）。冻结层的规矩是"允许新增但必须逐条登记"，不登记会判违约 |
| `377/_test_ui_behavior.py` | 新增 H26 套件 24 条（chrome-headless 真 DOM 点击） |
| `377/_test_h5_rename.py` | 新增：真实 WebView2 + 打进 exe 的 ui.html，16 条断言 |
| `_shot_h5rename.py` + `docs/shots/h5rename-*.png` | 出图人工核对 |

## 4. 验证

| 项 | 结果 |
|---|---|
| `_gate_invariants.py` | 44 / 44 |
| `377/_test_ui_behavior.py` | **304 / 304**（原 280 + 本轮 24） |
| `377/_test_h5_rename.py`（真 WebView2） | **16 / 16** |
| `377/_test_cmd_send.py` | PASS |
| `adb_log_export.exe -selftest` | 499 条 0 失败 |
| `adb_Tool.exe --selfcheck` | 18 / 19（红的还是那条「版本水印」，历史遗留，与本轮无关） |
| `_cs/build.bat` / `adb_log_gui/build_gui.bat` | Compile success |
| `package.py` | `release/adb_Tool_20261201_1735.zip`，46 文件 19.5 MB，包内 `internal/ui.html` 与源 md5 一致 |

### 4.1 为什么要有两份 UI 测试

- `_test_ui_behavior.py`：chrome-headless 跑**磁盘上的** ui.html。快，能跑几十上百条，
  适合验"逻辑对不对"。
- `_test_h5_rename.py`：跑**打好的 exe 里嵌进去的** ui.html + 真 WebView2。
  能抓住"源文件改了但资源没重打"「某个 API 在 WebView2 里不存在」这类只在真壳子里
  才暴露的问题。两条都绿，才算这条链路真的通。

## 5. 视觉核对（三主题）

`docs/shots/` 下四张图：

- `h5rename-light-list.png` —— 分组头三按钮布局。特意放了一个超长组名
  （「研发平台 · 这个组名故意写得很长…」），确认长名字只是把组名挤窄、
  三个按钮 `flex:0 0 auto` 不会被压变形或换行；
- `h5rename-light-dlg / dark-dlg / eye-dlg.png` —— 三套主题下的改名弹窗。
  标题「重命名分组」、输入框预填旧名（全选状态）、取消/确定，配色全部跟主题走，
  没有退回原生 `prompt()` 那个白框。

## 6. 边界与没做的事

- **没有做拖拽排序分组**、没做分组改名后同步 alter 条目上的任何字段 —— 条目是
  `{id,name,url}`，本来就不存分组名（靠 `gid` 归属），改名天然不影响条目。
- **没有在组名上挂双击改名**：双击会先触发两次单击（折叠 → 展开），视觉上闪一下，
  不值得。想要快捷方式的话，后面可以加右键菜单，一起做比较合适。
- `--selfcheck` 里「版本水印」那条红项仍是历史遗留：`PushOnUi` 在 WebView2 就绪前
  被丢弃一次。修它要动核心推送链路，本轮没碰。
