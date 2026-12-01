using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace AdbLogExport
{
    /// <summary>
    /// 弱网模拟（PC 端代理）。
    ///
    /// 为什么不用设备端 tc netem：
    ///   实测这台车机内核没编 sch_netem —— 连 `tc qdisc add dev lo root netem` 都报
    ///   "RTNETLINK answers: No such file or directory"，tbf 同样失败。
    ///   参考工具（SynTestUtil）走的是 PC 端 mitmproxy + 车机 http_proxy 指向 PC，
    ///   不需要 root、不依赖内核模块，所以它稳定可用。这里用**内置代理**对齐这条路：
    ///   不引入 Python/mitmproxy，直接在本进程里做 TCP 转发 + 上下行整形。
    ///
    /// 能力边界（与参考工具一致）：
    ///   · 只影响走 HTTP(S) 代理的流量（浏览器/App 的 HTTP 请求）；
    ///   · UDP / 直连 socket 不受影响；
    ///   · 丢包是"整块丢弃"，不是真正的 TCP 丢包。
    /// </summary>
    internal static class NetSim
    {
        internal static int Port = 8888;

        // 上下行分别是两套参数（对齐参考工具的 UPLOAD_* / DOWNLOAD_*）
        internal static int UpRateKbps, DownRateKbps;
        internal static int UpDelayMs, DownDelayMs;
        internal static int UpLossPct, DownLossPct;

        internal static volatile bool Running;
        private static TcpListener _srv;
        private static Thread _accept;
        private static readonly List<TcpClient> _conns = new List<TcpClient>();
        private static readonly object _lock = new object();
        private static Random _rnd = new Random();

        internal static long UpBytes, DownBytes;
        internal static int ConnTotal, ConnActive;

        internal static Action<string> OnLog;

        /* HTTP 头一律按字节 1:1 搬运。
           Encoding.ASCII 会把 >0x7F 的字节换成 '?'，Cookie 里带中文/emoji 时
           转发出去的头就变了；ISO-8859-1 是逐字节映射，不丢信息。 */
        private static readonly Encoding HeadEnc = Encoding.GetEncoding(28591);

        private static void Log(string s)
        {
            Action<string> h = OnLog;
            if (h != null) { try { h(s); } catch { } }
        }

        /// <summary>取本机局域网 IPv4（车机要能访问到的那一个）。</summary>
        internal static string LocalIp()
        {
            string best = "";
            try
            {
                NetworkInterface[] nis = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < nis.Length; i++)
                {
                    NetworkInterface ni = nis[i];
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    IPInterfaceProperties props = ni.GetIPProperties();
                    bool hasGw = false;
                    try { hasGw = props.GatewayAddresses.Count > 0; } catch { }
                    foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string s = ua.Address.ToString();
                        if (s.StartsWith("169.254.")) continue;
                        if (hasGw) return s;          // 有网关的优先（真正的局域网口）
                        if (best.Length == 0) best = s;
                    }
                }
            }
            catch { }
            return best;
        }

        internal static bool Start(int port, int upRate, int downRate,
                                  int upDelay, int downDelay, int upLoss, int downLoss)
        {
            if (Running) Stop();
            try
            {
                Port = (port <= 0) ? 8888 : port;
                UpRateKbps = upRate; DownRateKbps = downRate;
                UpDelayMs = upDelay; DownDelayMs = downDelay;
                UpLossPct = upLoss; DownLossPct = downLoss;
                UpBytes = DownBytes = 0; ConnTotal = 0; ConnActive = 0;

                _srv = new TcpListener(IPAddress.Any, Port);
                _srv.Start();
                Running = true;

                _accept = new Thread(AcceptLoop);
                _accept.IsBackground = true;
                _accept.Start();

                Log("代理已启动，监听 0.0.0.0:" + Port);
                Log("网络参数：上行 " + upRate + "kbps / " + upDelay + "ms / " + upLoss + "%，"
                    + "下行 " + downRate + "kbps / " + downDelay + "ms / " + downLoss + "%");
                return true;
            }
            catch (Exception ex)
            {
                Running = false;
                Log("启动失败：" + ex.Message + "（端口 " + Port + " 可能被占用）");
                return false;
            }
        }

        /* 2026-12-01（实测 P0）：只关监听，不动已建立的连接。
           停止弱网时必须先用它 —— PC 端端口一关，adb server 转发过来的 OPEN
           立刻失败，设备侧那些重连才会快速结束，adb 的控制通道（同一条 USB
           多路复用）才腾得出来撤 reverse。反过来先撤 reverse 的话，请求会在
           拥塞的通道里排队，remove 自己先超时，隧道残留 → devices/shell 一起卡。 */
        internal static void StopListening()
        {
            Running = false;
            try { if (_srv != null) _srv.Stop(); } catch { }
            _srv = null;
        }

        internal static void Stop()
        {
            Running = false;
            try { if (_srv != null) _srv.Stop(); } catch { }
            _srv = null;
            lock (_lock)
            {
                for (int i = 0; i < _conns.Count; i++)
                {
                    try { _conns[i].Close(); } catch { }
                }
                _conns.Clear();
            }
            ConnActive = 0;
            Log("代理已停止");
        }

        private static void AcceptLoop()
        {
            while (Running)
            {
                TcpClient c = null;
                try { c = _srv.AcceptTcpClient(); }
                catch { break; }
                ConnTotal++;
                lock (_lock) { _conns.Add(c); }
                Thread t = new Thread(delegate() { Handle(c); });
                t.IsBackground = true;
                t.Start();
            }
        }

        // 2026-12-01：连目标站点加 8 秒上限。
        // TcpClient.Connect 默认可能挂 20 秒以上，这段时间车机侧那条请求一直吊着，
        // 用户看到的是"开了弱网页面就卡死"，其实只是对端不可达。
        private static void ConnectWithTimeout(TcpClient c, string host, int port)
        {
            IAsyncResult ar = c.BeginConnect(host, port, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(8000, false))
            {
                try { c.Close(); } catch { }
                throw new IOException("连接 " + host + ":" + port + " 超时");
            }
            c.EndConnect(ar);
        }

        private static void Handle(TcpClient client)
        {
            ConnActive++;
            TcpClient up = null;
            try
            {
                client.NoDelay = true;
                NetworkStream cs = client.GetStream();
                /* 2026-11-30：读请求头只给 3 秒。原来 30 秒，
                   PC 侧代理没起来时车机的连接会一直挂着，堆积在 adbd 的转发通道里，
                   把 adb shell / adb devices 一起拖到超时。快速失败优先。 */
                cs.ReadTimeout = 3000;

                // ---- 读请求头（到空行为止）----
                byte[] head = ReadHeader(cs);
                /* 2026-12-01（实测）：这四处 return 原来都是"静默"的。
                   车机那边看到的就是"连上了、什么都没回"（curl exit 52 / code=000），
                   而工具面板只有 conns 在涨、没有任何日志 —— 完全没法定位。
                   失败必须留痕，否则用户只能报"开了弱网就上不了网"。 */
                if (head == null || head.Length == 0)
                {
                    /* 每次"开始弱网"都会看到这一条：那是本工具自己做的端口探活
                       （连一下确认代理真的在监听）。写得像报错会吓人，所以说清楚。 */
                    Log("对端连上后没发请求（端口探活即如此，属正常），已关闭");
                    return;
                }
                cs.ReadTimeout = 30000;      // 头部已到，后续转发恢复长超时
                string text = HeadEnc.GetString(head);
                string firstLine = text.Split('\n')[0].Trim();
                string[] parts = firstLine.Split(' ');
                if (parts.Length < 3)
                {
                    Log("请求行无法解析：" + Short(firstLine) + "（已关闭）");
                    return;
                }
                string method = parts[0];

                string host;
                int hostPort;
                byte[] toSend;

                if (method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    // HTTPS 隧道：不解析内容，纯转发
                    ParseHostPort(parts[1], 443, out host, out hostPort);
                    up = new TcpClient();
                    up.NoDelay = true;
                    ConnectWithTimeout(up, host, hostPort);
                    byte[] ok = HeadEnc.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
                    cs.Write(ok, 0, ok.Length);
                    toSend = null;
                    /* HTTPS 隧道也要留痕：用户最常问的就是"我的 https 到底走没走代理"。
                       没有这行日志，面板上只能看到字节数在涨，看不出走了哪儿。 */
                    Log("转发 CONNECT " + host + ":" + hostPort);
                }
                else
                {
                    // 普通 HTTP：把绝对 URI 改写成 origin-form 再转发
                    string uri = parts[1];
                    if (uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                    {
                        string rest = uri.Substring(7);
                        int slash = rest.IndexOf('/');
                        string hostPart = (slash < 0) ? rest : rest.Substring(0, slash);
                        string pathPart = (slash < 0) ? "/" : rest.Substring(slash);
                        ParseHostPort(hostPart, 80, out host, out hostPort);
                        string newHead = method + " " + pathPart + " "
                                       + string.Join(" ", parts, 2, parts.Length - 2);
                        toSend = HeadEnc.GetBytes(newHead + "\r\n");
                    }
                    else
                    {
                        // 不是代理式请求（罕见）：直接按 Host 头转发
                        host = HeaderValue(text, "Host");
                        int idx = host.IndexOf(':');
                        if (idx > 0) { int.TryParse(host.Substring(idx + 1), out hostPort); host = host.Substring(0, idx); }
                        else hostPort = 80;
                        if (string.IsNullOrEmpty(host))
                        {
                            Log("请求没有 Host 头，无法确定目标：" + Short(firstLine));
                            return;
                        }
                        toSend = HeadEnc.GetBytes(firstLine + "\r\n");
                    }

                    // 除首行外的其余头原样带上
                    /* 2026-12-01（实测 P0）：这里原来把"请求头结束的空行"裁掉了。
                       ReadHeader 恰好停在 CRLFCRLF 上 —— text 就是以 "\r\n\r\n" 结尾，
                       于是 restHead.IndexOf("\r\n\r\n") 命中的正是**结尾那一处**，
                       Substring(0, blank+2) 只留到最后一个头字段的 CRLF。
                       转发出去的请求少了收尾空行，服务端认为"头还没发完"，一直等下去，
                       永远不返回任何响应字节。车机侧看到的就是：
                         curl -x http://127.0.0.1:8888 ... → exit 52（空响应）/ code=000 / size=0
                       而 PC 面板上只有 conns 在涨、字节数很小 —— 极难定位。
                       现在保留收尾空行，只有它后面真的跟着 body 时才裁掉 body。 */
                    int nl = text.IndexOf("\r\n");
                    if (nl >= 0)
                    {
                        string restHead = text.Substring(nl + 2);
                        int blank = restHead.IndexOf("\r\n\r\n");
                        if (blank >= 0 && blank + 4 < restHead.Length)
                            restHead = restHead.Substring(0, blank + 4);
                        if (restHead.Length > 0)
                        {
                            byte[] rb = HeadEnc.GetBytes(restHead);
                            byte[] merged = new byte[toSend.Length + rb.Length];
                            Buffer.BlockCopy(toSend, 0, merged, 0, toSend.Length);
                            Buffer.BlockCopy(rb, 0, merged, toSend.Length, rb.Length);
                            toSend = merged;
                        }
                    }

                    up = new TcpClient();
                    up.NoDelay = true;
                    ConnectWithTimeout(up, host, hostPort);
                    if (toSend != null && toSend.Length > 0)
                    {
                        up.GetStream().Write(toSend, 0, toSend.Length);
                        /* 这段请求头是直写的（没走 Pump），不计数的话面板上行永远是 0，
                           用户会以为"弱网只限了下行"。补上。 */
                        Interlocked.Add(ref UpBytes, toSend.Length);
                    }
                    Log("转发 " + method + " " + host + ":" + hostPort);
                }

                NetworkStream us = up.GetStream();
                // 上行 = 客户端→服务器，下行 = 服务器→客户端（与面板列一致）
                Thread t1 = new Thread(delegate() { Pump(cs, us, true, true); });
                Thread t2 = new Thread(delegate() { Pump(us, cs, false, false); });
                t1.IsBackground = true; t2.IsBackground = true;
                t1.Start(); t2.Start();
                t1.Join(); t2.Join();
            }
            catch (Exception ex)
            {
                // 连接级异常很常见（客户端取消、目标拒绝），不当作错误刷屏
                Log("连接结束：" + Short(ex.Message));
            }
            finally
            {
                try { if (up != null) up.Close(); } catch { }
                try { client.Close(); } catch { }
                lock (_lock) { _conns.Remove(client); }
                ConnActive--;
            }
        }

        /// <summary>单向转发：限速 + 首包延迟 + 按块丢包。</summary>
        private static void Pump(NetworkStream src, NetworkStream dst, bool isUp, bool closeDst)
        {
            byte[] buf = new byte[4096];
            int rate = isUp ? UpRateKbps : DownRateKbps;
            int delay = isUp ? UpDelayMs : DownDelayMs;
            int loss = isUp ? UpLossPct : DownLossPct;
            double bytesPerSec = rate > 0 ? rate * 1000.0 / 8.0 : 0;   // kbps → B/s
            bool delayDone = false;
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            long sent = 0;          // 本连接已发字节（限速额度只算自己这一条）

            try
            {
                while (true)
                {
                    int n = src.Read(buf, 0, buf.Length);
                    if (n <= 0) break;

                    // 往返延迟：方向上首次数据前等一次（近似 RTT，不是逐包）
                    if (delay > 0 && !delayDone)
                    {
                        delayDone = true;
                        Thread.Sleep(delay);
                    }

                    // 丢包：整块丢弃（与参考工具"整请求丢弃"同粒度）
                    if (loss > 0 && _rnd.Next(100) < loss) continue;

                    if (bytesPerSec > 0)
                    {
                        /* 令牌桶：允许累计 = 经过时间 × 速率，本块超出额度就按差额等。
                           2026-12-01（实测）：原来这里算的是
                             elapsed*rate - 全局UpBytes + 全局UpBytes
                           —— 一减一加自己抵消，等于每个连接都独享整条带宽，
                           而且比的是"累计额度"不是"剩余额度"，跑一会儿就完全不限速。
                           多连接时上行总量被放大 N 倍，弱网手感根本对不上设定值。
                           现在只按本连接的已发字节算。 */
                        long allow = (long)(sw.Elapsed.TotalSeconds * bytesPerSec);
                        long over = sent + n - allow;
                        if (over > 0)
                        {
                            int waitMs = (int)(over * 1000.0 / bytesPerSec);
                            if (waitMs > 2000) waitMs = 2000;     // 单块最多等 2 秒，别把连接吊死
                            if (waitMs > 0) Thread.Sleep(waitMs);
                        }
                    }

                    dst.Write(buf, 0, n);
                    dst.Flush();
                    sent += n;
                    if (isUp) Interlocked.Add(ref UpBytes, n);
                    else Interlocked.Add(ref DownBytes, n);
                }
            }
            catch { }
            finally
            {
                try { if (closeDst) dst.Close(); } catch { }
            }
        }

        private static long GetDirBytes(bool isUp)
        {
            return isUp ? Interlocked.Read(ref UpBytes) : Interlocked.Read(ref DownBytes);
        }

        private static byte[] ReadHeader(NetworkStream s)
        {
            MemoryStream ms = new MemoryStream();
            int b, prev = -1;
            while ((b = s.ReadByte()) >= 0)
            {
                ms.WriteByte((byte)b);
                if (b == '\n' && prev == '\r') break;          // 只读到第一行结束
                if (b == '\n') break;
                prev = b;
                if (ms.Length > 65536) break;
            }
            // 继续把剩下到空行的头读掉
            if (ms.Length == 0) return null;
            byte[] firstLine = ms.ToArray();
            MemoryStream all = new MemoryStream();
            all.Write(firstLine, 0, firstLine.Length);
            int state = 0;
            while (true)
            {
                b = s.ReadByte();
                if (b < 0) break;
                all.WriteByte((byte)b);
                if (b == '\n')
                {
                    state++;
                    if (state >= 1 && all.Length >= 2)
                    {
                        byte[] arr = all.ToArray();
                        int len = arr.Length;
                        if (len >= 2 && arr[len - 2] == '\r' && arr[len - 1] == '\n' && len >= 2)
                        {
                            // 空行判定：前一行也是空
                            if (len >= 4 && arr[len - 4] == '\r' && arr[len - 3] == '\n') break;
                        }
                    }
                }
                if (all.Length > 65536) break;
            }
            return all.ToArray();
        }

        private static void ParseHostPort(string s, int defPort, out string host, out int port)
        {
            host = s; port = defPort;
            int i = s.LastIndexOf(':');
            if (i > 0)
            {
                int p;
                if (int.TryParse(s.Substring(i + 1), out p)) { host = s.Substring(0, i); port = p; }
            }
            // IPv6 字面量 [::1]:80 的极简处理
            if (host.StartsWith("[") && host.EndsWith("]")) host = host.Substring(1, host.Length - 2);
        }

        private static string HeaderValue(string head, string name)
        {
            string[] lines = head.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string l = lines[i].Trim();
                int c = l.IndexOf(':');
                if (c <= 0) continue;
                if (l.Substring(0, c).Equals(name, StringComparison.OrdinalIgnoreCase))
                    return l.Substring(c + 1).Trim();
            }
            return "";
        }

        private static string Short(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ");
            return s.Length > 80 ? s.Substring(0, 80) + "…" : s;
        }

        /* ==================== 独立验收入口 ====================
           2026-12-01：弱网这条链路的量化验证一直靠"车机 curl + GUI 探针"，
           中间隔着 USB 隧道、ROM 的 curl 行为、WebView2 消息回传，一旦数字不对
           根本分不清是代理算错了还是链路抖了。这里给一个只跑代理本身的入口：
             adb_log_export.exe -netsimtest <port> <up> <down> <upD> <downD> <upL> <downL> <sec>
           起来后在 PC 上直接 curl -x 打它，速率/延迟/丢包全部可量化。 */
        internal static int RunProbe()
        {
            OnLog = delegate(string t) { Console.WriteLine("  " + t); };
            if (!Start(Port, UpRateKbps, DownRateKbps, UpDelayMs, DownDelayMs, UpLossPct, DownLossPct))
                return 1;
            Console.WriteLine("NETSIM_READY port=" + Port);
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            int lastUp = -1, lastDown = -1;
            while (sw.Elapsed.TotalSeconds < ProbeSeconds)
            {
                Thread.Sleep(500);
                int u = (int)Interlocked.Read(ref UpBytes);
                int d = (int)Interlocked.Read(ref DownBytes);
                if (u == lastUp && d == lastDown && ConnActive == 0 && lastUp >= 0) continue;
                lastUp = u; lastDown = d;
                Console.WriteLine("stat t=" + sw.Elapsed.TotalSeconds.ToString("0.0")
                    + " up=" + u + " down=" + d
                    + " conns=" + ConnTotal + " active=" + ConnActive);
            }
            Console.WriteLine("NETSIM_END up=" + Interlocked.Read(ref UpBytes)
                + " down=" + Interlocked.Read(ref DownBytes) + " conns=" + ConnTotal);
            Stop();
            return 0;
        }

        internal static int ProbeSeconds = 20;
    }
}
