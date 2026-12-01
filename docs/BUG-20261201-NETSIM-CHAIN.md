# 弱网五步链路实测：配置 → 生效 → 不影响 adb → 取消 → 恢复

> 2026-12-01 · 设备 746f2719（USB，Android 12 / SA8295P）· 真机 GUI 全链路
> 验收口径（用户原话）：「配置弱网-生效-不影响 adb-取消配置-弱网环境恢复生效」

## 一、最终实测结果

| 步骤 | 验收点 | 实测证据 | 结论 |
|---|---|---|---|
| ① 配置 | 代理三键 + reverse 隧道都在 | `127.0.0.1:8888 / 127.0.0.1 / 8888`；`adb reverse --list` 有 `tcp:8888` | ✅ |
| ② 生效 | 限速真的限住 | 车机 200KB：**5.476 s → 37.4 KB/s ≈ 299 kbps**（设定 300kbps） | ✅ |
| ② 生效 | 真实 App 流量也走代理 | 面板出现 `转发 CONNECT ap-guangzhou.cls.tencentcs.com:443`（车机日志上传 SDK 自己发起） | ✅ |
| ② 生效 | HTTPS 也限速 | `https://www.baidu.com` 2443B：**1.105 s**（直连 0.068 s，慢 16 倍） | ✅ |
| ③ 不影响 adb | 限速下载进行中测 adb | 5.5 s 下载全程并发：`adb devices` 360~663 ms、`adb shell` 356~544 ms（空载基线 360~400 ms） | ✅ |
| ④ 取消 | 三键清空 + 隧道撤销 | 回读 `null / null / null`；`reverse --list` 只剩测试用的 `tcp:9999`；8888 无监听 | ✅ |
| ⑤ 恢复 | 网络回到原速 | 同一条 https：**0.068 s**（与配置前 0.074 s 一致）；200KB 本地文件 0.005 s | ✅ |

采样脚本与原始日志：`C:\Users\SunWwei\AppData\Local\Temp\ns_probe2.html`（WebView2 真实 GUI 探针）、
`/tmp/ns_gui7.log`（27 秒窗口内的完整 netsimlog/netsimstat）。

## 二、这一轮修掉的 4 个真 bug

### 1. 请求头收尾空行被裁掉 → 代理永远返回空响应（P0）

`NetSim.ReadHeader` 恰好停在 `CRLFCRLF`，`text` 以 `"\r\n\r\n"` 结尾；
后面 `restHead.IndexOf("\r\n\r\n")` 命中的是**结尾那一处**，
`Substring(0, blank + 2)` 只留到最后一个头字段的 `CRLF`。
转出去的请求少一个空行，服务端认为"头还没发完"，永远不返回字节。

车机侧看到的就是：`curl -x http://127.0.0.1:8888 ...` → `exit 52` / `code=000` / `size=0`，
而面板上 conns 在涨、字节数很小 —— 之前一直误判成"限速没生效/链路抖动"。

修：保留收尾空行（`blank + 4`），只有后面真跟着 body 时才裁 body。
顺带把头按 ISO-8859-1 逐字节搬运，别再用 `Encoding.ASCII` 把 >0x7F 换成 `?`。

### 2. `AdbCallQuiet` 其实不静默 → 后台巡检把配置命令杀了（P0）

`AdbCallQuiet` 只把 `SILENT` 置上（不闪等待指示），`RunRaw` 仍以 `quiet=false` 执行，
照样登记进 `RUNNING_SLOTS[slot]`。同槽位的后台巡检（`RunDeviceListJob` 的 `adb devices`）
一起来就把它 `Kill` 掉。现场：

```
代理三键**没写成功**：127.0.0.1:8888 / null / null     ← 只写进第一个键就断了
adb reverse 失败：                                       ← rc≠0，stdout/stderr 全空
```

修：`AdbCall` 加 `quiet` 重载，真正传进 `RunRaw`；`AdbCallQuiet`/`ShellCallQuiet` 真的不进槽位表。
弱网相关调用（reverse、settings put/get/delete）全部改走静默版。

### 3. 令牌桶额度算法自我抵消 → 限速失效（P0，上一轮）

```csharp
// 旧：一减一加，等于每连接独享整条带宽，跑一会儿就完全不限速
long budget = (long)(elapsed * rate) - (isUp ? UpBytes : DownBytes) + GetDirBytes(isUp);
```

修：按**本连接已发字节** `sent` 算额度。实测两连接并发时各自限 300kbps（总数 600kbps），
与参考工具 mitmproxy 的 per-flow 语义一致。

### 4. 停止链路留尾巴 → adb 被拖死（P0，上一轮起）

顺序固定为：**清三键 → 关 PC 监听 → 撤 reverse（6 秒硬超时）→ 等 600ms → 彻底停止**。
先关监听，设备侧的重连立刻失败，adb 控制通道才腾得出来撤隧道；
反过来先撤 reverse，请求会堵在 USB 多路复用通道里，`remove` 自己先超时、隧道残留。

## 三、可复现的量化手段（新增）

弱网数字以前只能靠"车机 curl + GUI 探针"，中间隔着 USB 隧道、ROM 的 curl、WebView2 回传，
数字不对分不清是谁的问题。现在加了一个只跑代理本身的入口：

```
adb_log_export.exe -netsimtest <port> <upKbps> <downKbps> <upDelay> <downDelay> <upLoss> <downLoss> [秒]
```

PC 上直接 `curl --noproxy "" -x http://127.0.0.1:<port> ...` 就能量到：

```
204800 B / 5.483 s = 37346 B/s = 298.8 kbps     （设定 300kbps）
500 ms 延迟：0.505 / 0.506 / 0.516 s            （设定 500ms）
```

> 注意：本机环境有 `NO_PROXY=127.0.0.1,localhost`，curl 默认**绕过**回环地址的代理。
> 量化时必须加 `--noproxy ""`，否则测到的是直连速度（这一坑实测踩过）。

## 四、仍未覆盖 / 已知边界

- **丢包是"整块丢弃"**（4KB 粒度），不是真正的 TCP 丢包；`Content-Length` 对不上时表现为连接挂住而非快速失败。
- **每个连接独立限速**：并发 N 条流总量 = N × 设定值，与 mitmproxy 一致，但与"总带宽限速"不同。
- 只影响走 HTTP(S) 代理的流量；原生 socket / UDP 不受影响（与参考工具一致）。
- 车机 `curl -x` 若被 ROM 忽略而走系统代理，也会命中同一端口，现象一致，不影响结论。
