// ============================================================================
//  GuiWeb.cs - WebView2 版界面外壳（v8.2）
//
//  UI 从 WinForms 换成 WebView2 内嵌 HTML（ui.html），彻底解决 GDI+ 做不出
//  现代质感的问题。命令逻辑仍然一行不改：
//    页面按键 → postMessage('cmd', text) → 这里调 App.Dispatch（与命令行同一个函数）
//    命令输出 → Console → GuiSink 拆行 → PostWebMessageAsJson('line', …) → 页面着色
//
//  依赖：Microsoft.Web.WebView2.WinForms / Core（net462 版，随包放 webview2\ 目录）
//  语法：全部走 C# 5.0（事件 + BeginInvoke），不用 async/await —— 与 build.bat
//        的 /langversion:5 保持一致。
// ============================================================================
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace AdbLogExport.Gui
{
    internal sealed class GuiWeb : Form
    {
        private WebView2 _web;
        private GuiSink _sink;
        private System.Windows.Forms.Timer _tick;
        // 需求1（并行多命令）：单 worker → 每槽位一个 worker / busy / 来源 / 停止标记。
        // 槽位 0 = 主输入框，1/2 = 点 + 加出来的输入框。快捷指令页命令固定走槽位 0。
        private const int MAX_SLOT = App.SLOT_COUNT;
        private Thread[] _worker = new Thread[MAX_SLOT];
        private volatile bool[] _busy = new bool[MAX_SLOT];
        private volatile int[] _cmdSource = new int[MAX_SLOT];   // 0=指令输入页 1=快捷指令页
        private volatile bool[] _stopRequested = new bool[MAX_SLOT];
        private string[] _lastCmd = new string[MAX_SLOT];
        private string _uiPath;

        /* 2026-11-23（第 23 批）：记住页面最后要求的缩放值。
           用途：从任务栏 / Dock 恢复窗口时，WebView2 有时会把 ZoomFactor
           退回默认 1.0，导致"从 dock 打开再操作，界面缩一下"。
           记下来就能在窗口激活时立刻纠正，用户看不到中间那一帧。 */
        private double _wantZoom = -1;

        // 原生加载遮罩（WebView2 就绪前的过渡，避免白屏）
        private Panel _splashPanel;
        private System.Windows.Forms.Timer _splashTimer;

        // ---------------- 自检通道（2026-11-17 O6） ----------------
        // 目的：让 --selfcheck 测**真正在跑的界面**（GuiWeb + ui.html），
        // 而不是 A12 之后就没再上过阵的 WinForms 老窗体 GuiMain。
        // 打开方式：GuiEntry 在 --selfcheck 时不直接 return，而是照常建窗，
        // 把 SelfCheckMode 置 true —— 复用真实启动链路（Embed 释放、GuiBoot、
        // WebView2 初始化、页面加载），测出来的才是用户看到的东西。
        internal bool SelfCheckMode = false;
        private volatile bool _navDone = false;
        private bool _selfCheckStarted = false;

        // ---- UI 测试通道（377 用，2026-11-18）----
        // 为什么需要：377 原来用 msedge --headless --dump-dom 量 ui.html。换到
        // Edge 154 之后，headless 下根元素(html/body)与伪元素(::after)的
        // getComputedStyle 返回的是**不更新的快照**（现场插 !important 规则都不生效），
        // 且 --virtual-time-budget 会冻结动画时钟，.frame 的入场动画(fill:backwards)
        // 被钉在 opacity:0 —— 9 条断言必红，跟代码对错无关。
        // 现在改为在**真实 WebView2** 里跑：同一个 GuiWeb、同一个渲染器，量到的就是
        // 用户看到的东西。复用的是自检那条链路（离屏窗口 + 页面就绪后 ExecuteScriptAsync）。
        // ProbeJs 非空即进入该模式：页面就绪后执行它，结果经 ProbeResult 回传。
        internal string ProbeJs = null;
        internal int ProbeWaitMs = 800;
        internal Action<string> ProbeResult = null;
        // 诊断用：off-screen 窗口会被 Chromium 判为"被遮挡"，动画/合成被节流，
        // 入场动画永远停在 currentTime=0，量出来的是"隐藏态"。置 true 时窗口留在
        // 屏幕内，动画按真实时钟跑完 —— 用来区分"页面真有问题"和"离屏导致的假象"。
        internal bool ProbeOnScreen = false;

        internal bool NavDone { get { return _navDone; } }

        // 页面就绪后延迟一拍再跑（splash 淡出 280ms + buildSlots 在 DOMContentLoaded）
        private void StartSelfCheck()
        {
            if (_selfCheckStarted) return;
            _selfCheckStarted = true;
            System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
            t.Interval = ProbeWaitMs > 0 ? ProbeWaitMs : 800;
            t.Tick += delegate
            {
                try { t.Stop(); t.Dispose(); } catch { }
                string js = ProbeJs;
                if (js != null)
                {
                    // UI 测试：把页面里注入的断言脚本的自述结果取回来。
                    // 2026-11-19：原来只等固定 ProbeWaitMs 就取一次 —— 页面里的
                    // 断言如果比我等的久（比如多了切换页签、拉文件列表），取到的是
                    // 空结果，看起来像"脚本崩了"。改成**轮询取**：拿到真结果就走，
                    // 最多再等 8 秒（每 400ms 一次）。
                    TryEvalProbe(js, 0);
                    return;
                }
                try { GuiSelfCheck.RunOn(this); } catch (Exception ex) { GuiEntry.Dump("selfcheck", ex); }
            };
            t.Start();
        }

        // 轮询取断言结果：页面还没跑完就隔 400ms 再取，最多 20 次（约 8 秒）。
        // 一旦取到非空结果就立刻回传 —— 别为了"等一个固定时间"把快测拖成慢测。
        private void TryEvalProbe(string js, int attempt)
        {
            EvalForSelfCheck(js, delegate(string r)
            {
                // 页面回传里可能带 BOM（U+FEFF），比对前先剔掉 ——
                // 否则 "__NO_RESULT__\ufeff" 会被当成"真结果"，轮询直接结束。
                bool empty = string.IsNullOrEmpty(r)
                             || r.Replace("\ufeff", "").Contains("__NO_RESULT__");
                if (empty && attempt < 30)
                {
                    System.Windows.Forms.Timer t2 = new System.Windows.Forms.Timer();
                    t2.Interval = 400;
                    t2.Tick += delegate
                    {
                        try { t2.Stop(); t2.Dispose(); } catch { }
                        TryEvalProbe(js, attempt + 1);
                    };
                    t2.Start();
                    return;
                }
                try { if (ProbeResult != null) ProbeResult(r); }
                catch (Exception ex) { GuiEntry.Dump("uitest result", ex); }
            });
        }

        // 把一段 JS 丢给页面执行，结果回 UI 线程。
        // 自检专用：不参与任何业务逻辑，失败一律回空串而不是抛。
        internal void EvalForSelfCheck(string js, Action<string> done)
        {
            try
            {
                if (_web == null || _web.CoreWebView2 == null) { done(""); return; }
                System.Threading.Tasks.Task<string> task =
                    _web.CoreWebView2.ExecuteScriptAsync(js);
                task.ContinueWith(delegate(System.Threading.Tasks.Task<string> x)
                {
                    string r = "";
                    try { r = x.Result; }
                    catch (Exception ex) { GuiEntry.Dump("selfcheck eval", ex); }
                    // 注意：不能写 (done)(r) —— C# 会把 (done) 当成类型做强制转换。
                    try { done(r); }
                    catch { }
                }, System.Threading.Tasks.TaskScheduler.FromCurrentSynchronizationContext());
            }
            catch (Exception ex)
            {
                GuiEntry.Dump("selfcheck eval", ex);
                try { done(""); } catch { }
            }
        }

        internal GuiWeb(string uiPath)
        {
            _uiPath = uiPath;
            // A17：标题只留产品名。原来叫「网联服务_Adb_Tool」——
            // 用户看到的是任务栏预览 / Alt+Tab 里那一长串，而且"网联服务"是
            // 某一轮需求里加的定语，不是产品名，容易误以为是另一个工具。
            Text = "Adb_Tool";
            ShowIcon = false;
            // 需求2：多屏场景下强制居中到**主屏**。
            // FormStartPosition.CenterScreen 在多显示器下会居中到"当前工作屏幕"
            // （可能是副屏/拓展屏），用户取消拓展后副屏没了，窗口就可能出现在
            // 屏幕外看不见。这里改成 Manual，在 Load 时按 Screen.PrimaryScreen
            // 的工作区中心定位，保证永远落在主屏、永远可见。
            StartPosition = FormStartPosition.Manual;
            ClientSize = new Size(1100, 760);
            MinimumSize = new Size(820, 560);

            // ---- 2026-11-15：自绘标题栏 ----
            // 原生 DWM 标题栏实测在深色 / 浅色下都是纯黑 #000、文字恒白：
            // 既跟不上应用主题，字体也改不了（用户连续三条反馈：颜色不跟随、
            // 切模式没变化、字体和全局不一致）。改成无边框窗口，标题栏画进 ui.html，
            // 颜色走 CSS 令牌、字体跟随全局字体设置，窗口按钮也统一成一套视觉。
            FormBorderStyle = FormBorderStyle.None;

            // Dock/任务栏图标：加载 exe 内嵌的黑猫 ico（Windows 任务栏/Alt+Tab
            // 切换器里显示它，与文件管理器、标题栏一致）
            TrySetCatIcon();

            // 预先创建桌面 logcat 文件夹：截图/录屏/HCI 导出都往这里放（需求5）
            EnsureLogcatDir();

            // 顺手清掉老版本留在 exe 同级的 WebView2 缓存（约 70 MB）。
            // 后台线程执行，不阻塞窗口显示。
            CleanupLegacyWebData();

            BuildUi();
            InstallSink();
            BootDevice();

            // 深色标题栏：默认是白底标题栏 + 深色界面，两者衔接突兀。
            // 延迟到句柄就绪后再开 immersive dark mode。
            HandleCreated += (s, e) => ApplyDarkTitleBar();

            // 2026-11-26（D2）：任务栏/分辨率/DPI 变化后重算最大化边界
            try
            {
                Microsoft.Win32.SystemEvents.DisplaySettingsChanged += delegate
                {
                    try
                    {
                        BeginInvoke((Action)delegate
                        {
                            UpdateMaximizedBounds();
                            if (WindowState == FormWindowState.Maximized) EnsureInsideWorkingArea(true);
                        });
                    }
                    catch { }
                };
            }
            catch { }

            // 窗口显示前居中到主屏（需求2：取消拓展屏后仍落在主屏）
            Load += (s, e) => CenterToPrimaryScreen();
        }

        // 把窗口居中到主显示器的工作区（需求2）。
        // 用 PrimaryScreen.WorkingArea 而非 Bounds：避开任务栏，保证窗口标题栏可见。
        private void CenterToPrimaryScreen()
        {
            try
            {
                // 自检模式：窗口移到屏幕外。WebView2 需要真实 HWND 与消息泵才能
                // 完成初始化，所以不能"不显示"；但也不能抢用户焦点。
                // ProbeOnScreen 时例外：离屏会被判为遮挡，动画被节流（见字段注释）。
                if (SelfCheckMode && !ProbeOnScreen)
                {
                    Location = new System.Drawing.Point(-8000, 0);
                    return;
                }
                Screen primary = Screen.PrimaryScreen;
                if (primary == null) return;
                System.Drawing.Rectangle wa = primary.WorkingArea;
                int x = wa.Left + Math.Max(0, (wa.Width - Width) / 2);
                int y = wa.Top + Math.Max(0, (wa.Height - Height) / 2);
                // 若窗口比工作区还大（极小屏），贴左上角，避免负坐标跑到屏外
                Location = new System.Drawing.Point(x, y);
            }
            catch { }
        }

        // 预建导出目录树：桌面\logcat\<今天>\{screencap,screenrecord,HCI}
        // 需求：导出文件按「日期 / 分类」两级存放，不再全平铺在 logcat 根下。
        // 启动时就建好，用户点导出必然有落点，不会因为目录不存在而写失败
        // （重定向 `> path` 到不存在的目录是直接报错的）。
        private void EnsureLogcatDir()
        {
            try
            {
                // 不带分类 = 只到日期层；再逐个补三个分类子目录。
                // 走 App.OutDir 保证与 cmds.ini 里 $(out:xxx) 用的是同一套规则。
                App.OutDir("");
                App.OutDirFor("shot", "shot");
                App.OutDirFor("rec", "rec");
                App.OutDirFor("hci", "hci");
            }
            catch { }
        }

        // 从 exe 所在目录加载黑猫 ico 设为窗口图标（找不到则尝试内嵌图标）
        private void TrySetCatIcon()
        {
            /* 2026-11-27（D11）：任务栏 hover 小弹窗显示"原始图标"。
               根因：这里找 dist\adb_Tool.ico，但构建脚本只把 ico 放到
               dist\internal\adb_Tool.ico → 文件判断恒 false，
               永远走 ExtractAssociatedIcon 兜底，且 ShowIcon=false 下
               任务栏拿不到正确的大图标，退而显示默认图标。
               修法：先找 internal\adb_Tool.ico，再找 exe 同级，最后才从 exe 提取。 */
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string[] candidates = new string[]
                {
                    System.IO.Path.Combine(baseDir, "internal", "adb_Tool.ico"),
                    System.IO.Path.Combine(baseDir, "adb_Tool.ico"),
                };
                string icp = null;
                for (int i = 0; i < candidates.Length; i++)
                {
                    string c = candidates[i];
                    if (!string.IsNullOrEmpty(c)
                        && System.IO.File.Exists(c)
                        && c.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
                    { icp = c; break; }
                }

                if (icp != null)
                {
                    using (Icon ic = new Icon(icp)) { _appIcon = (Icon)ic.Clone(); }
                    try { _icoSmall = new Icon(icp, 16, 16); } catch { }
                    try { _icoBig   = new Icon(icp, 32, 32); } catch { }
                }
                else
                {
                    // 兜底：从 exe 本身提取图标（/win32icon 已把黑猫嵌入）
                    string exe = System.Reflection.Assembly.GetEntryAssembly().Location;
                    _appIcon = System.Drawing.Icon.ExtractAssociatedIcon(exe);
                }
                Icon = _appIcon;

                /* ShowIcon=false 时 WinForms 不会发 WM_SETICON，
                   任务栏按钮/悬停小弹窗拿不到窗口图标，退而显示默认图标。
                   这里在句柄就绪后显式发一次 WM_SETICON（大 + 小），
                   任务栏就能显示黑猫。 */
                HandleCreated += delegate
                {
                    try
                    {
                        if (Handle != IntPtr.Zero)
                        {
                            /* 2026-11-27（D11 第二次）：ICON_SMALL 必须是 16x16 的小图标。
                               上次把 256x256 的大图当小图发，Windows 直接忽略 →
                               任务栏缩略图标题栏仍是"原始图标"。 */
                            if (_icoBig != null)
                                SendMessage(Handle, WM_SETICON, (IntPtr)ICON_BIG, _icoBig.Handle);
                            if (_icoSmall != null)
                                SendMessage(Handle, WM_SETICON, (IntPtr)ICON_SMALL, _icoSmall.Handle);
                        }
                    }
                    catch { }
                };
            }
            catch { }
        }

        // ---------------- 深色标题栏 ----------------

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(
            IntPtr hwnd, int attr, ref int attrValue, int attrSize);
        /* 2026-11-27：玻璃主题要"真透明"——让 DWM 在窗口后面画亚克力模糊，
           页面 html 背景设为透明即可看到桌面被模糊后的颜色。
           只对 glass 生效，其它三档仍是不透明纯色（避免低端机拖影）。 */
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct AccentPolicy
        {
            public int AccentState;
            public int AccentFlags;
            public int GradientColor;   // 0xAABBGGRR
            public int AnimationId;
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct WindowCompositionAttributeData
        {
            public int Attribute;
            public IntPtr Data;
            public int SizeOfData;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int SetWindowCompositionAttribute(IntPtr hwnd,
            ref WindowCompositionAttributeData data);

        private const int WCA_ACCENT_POLICY = 19;
        private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;

        private void ApplyAcrylic(bool on)
        {
            try
            {
                AccentPolicy ap = new AccentPolicy();
                ap.AccentState = on ? ACCENT_ENABLE_ACRYLICBLURBEHIND : 0;
                ap.AccentFlags = 2;
                ap.GradientColor = unchecked((int)0x40FFFFFF);   // AABBGGRR：很淡的白
                ap.AnimationId = 0;

                int size = System.Runtime.InteropServices.Marshal.SizeOf(typeof(AccentPolicy));
                IntPtr ptr = System.Runtime.InteropServices.Marshal.AllocHGlobal(size);
                try
                {
                    System.Runtime.InteropServices.Marshal.StructureToPtr(ap, ptr, false);
                    WindowCompositionAttributeData d = new WindowCompositionAttributeData();
                    d.Attribute = WCA_ACCENT_POLICY;
                    d.Data = ptr;
                    d.SizeOfData = size;
                    SetWindowCompositionAttribute(Handle, ref d);
                }
                finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(ptr); }
            }
            catch { }
        }


        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;   // Win10 19041+/Win11
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19; // 旧版回退值

        private void ApplyDarkTitleBar()
        {
            SetTitleBarDark(true);
        }

        // ---------------- 自绘标题栏：原生能力桥接（2026-11-15） ----------------
        // 无边框后这些能力都得自己接：拖动 = 伪造一次"点在标题栏上"，
        // 边缘缩放 = 伪造一次"点在某条边框上"，都交回系统做（含 DPI、最小尺寸、
        // 贴边分屏），不自己算坐标 —— 自己算在缩放/多屏下必翻车。
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private const int WM_NCLBUTTONDOWN = 0x00A1;
        private const int HTCAPTION = 2;
        private const int WM_SETICON = 0x0080;
        private const int WM_GETICON = 0x007F;
        private const int WM_SETTINGCHANGE = 0x001A;
        private const int WM_SHOWWINDOW = 0x0018;   // 2026-11-28（D18）
        private const int ICON_SMALL2 = 2;
        private const int ICON_SMALL = 0;
        private const int ICON_BIG = 1;

        // 页面驱动的边缘缩放：记住按下瞬间的窗口矩形，之后只套"总位移"
        private bool _rzActive = false;
        // 2026-11-27（D11）：保存加载到的黑猫图标，供任务栏显式 WM_SETICON
        private Icon _appIcon = null;
        private Icon _icoSmall = null;   // 16x16 → 缩略图标题栏 / Alt+Tab 小图标
        private Icon _icoBig   = null;   // 32x32 → 任务栏按钮 / 缩略图大图标
        // 2026-11-26：D2 修复引入的死循环保护 —— Normal↔Maximized 切换会再次触发 OnResize
        private bool _fixingMax = false;
        private int _lastMaxFixTick = 0;   // 2026-11-28 热修：纠正频率闸
        private System.Windows.Forms.Timer _trayTimer = null;   // 任务栏变化防抖
        private string _rzDir = "";
        private Rectangle _rzRect = Rectangle.Empty;

        // 无边框窗口默认最大化会铺满整屏、盖住任务栏：限制到当前屏工作区。
        // 拖到别的显示器后要重算，否则在副屏最大化会跑偏。
        private void UpdateMaximizedBounds()
        {
            try
            {
                /* 2026-11-28（D19）：原来非 Normal 直接 return，导致最大化状态下来到副屏
                   永远用旧边界。改：任何状态都更新 MaximizedBounds（它只影响下一次
                   进入最大化，不会当场改变窗口尺寸，安全）。 */
                Rectangle wa = Screen.FromControl(this).WorkingArea;
                if (MaximizedBounds != wa) MaximizedBounds = wa;
            }
            catch { }
        }

        // ================= A13：圆角窗口 + 跨屏最大化 =================
        //
        // 为什么圆角要分两条路：
        //   Win11 有 DWMWA_WINDOW_CORNER_PREFERENCE，交给 DWM 画，边缘是抗锯齿的；
        //   Win10 没有这个属性，只能 SetWindowRgn 按像素裁，边缘必然有 1px 台阶。
        //   这不是"没做好"，是系统能力差异 —— WebView2 不支持透明分层窗口，
        //   所以 Win10 上不存在第二条能出抗锯齿的路。
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        private static extern IntPtr CreateRoundRectRgn(
            int x1, int y1, int x2, int y2, int w, int h);

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(
            IntPtr hwnd, int attr, out int val, int size);

        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWCP_ROUND = 2;      // 标准圆角（系统设置页同款）
        private const int DWMWCP_ROUNDSMALL = 3; // 小圆角

        private const int WM_GETMINMAXINFO = 0x0024;
        // 2026-11-21：无边框窗口的缩放热区（FormBorderStyle.None 没有系统热区）
        private const int WM_NCHITTEST = 0x0084;
        private const int WM_ENTERSIZEMOVE = 0x0231;
        private const int WM_EXITSIZEMOVE = 0x0232;
        private const int HTCLIENT = 1, HTLEFT = 10, HTRIGHT = 11, HTTOP = 12,
                          HTTOPLEFT = 13, HTTOPRIGHT = 14, HTBOTTOM = 15,
                          HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;
        private const int WM_DPICHANGED = 0x02E0;
        private const int WM_SIZE = 0x0005;            // 2026-11-28（D19）
        private const int WM_DISPLAYCHANGE = 0x007E;   // 2026-11-28（D19）

        private bool _dwmCorner = false;   // DWM 圆角是否接管（true 时不再设 region）
        private int _cornerDip = 8;        // 圆角半径（DIP，按 DPI 换算成像素）

        [System.Runtime.InteropServices.StructLayout(
            System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct POINTAPI { public int X; public int Y; }

        // 2026-11-23：跨屏最大化要用"窗口所在显示器"的矩形
        [System.Runtime.InteropServices.StructLayout(
            System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        private const int MONITOR_DEFAULTTONEAREST = 2;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [System.Runtime.InteropServices.StructLayout(
            System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public int dwFlags;
        }

        /* 2026-11-28：参考通行实现（pastebin/CSDN 上被反复使用的
           WmGetMinMaxInfo 版本），这里额外取 rcWork。 */
        private static bool GetMonitorWorkRect(IntPtr hMon, out RECT work, out RECT mon)
        {
            work = new RECT(); mon = new RECT();
            try
            {
                MONITORINFO mi = new MONITORINFO();
                mi.cbSize = System.Runtime.InteropServices.Marshal.SizeOf(typeof(MONITORINFO));
                if (!GetMonitorInfo(hMon, ref mi)) return false;
                work = mi.rcWork;
                mon = mi.rcMonitor;
                return true;
            }
            catch { return false; }
        }

        private static bool GetMonitorInfoRect(IntPtr hMon, out RECT mon)
        {
            mon = new RECT();
            try
            {
                MONITORINFO mi = new MONITORINFO();
                mi.cbSize = System.Runtime.InteropServices.Marshal.SizeOf(typeof(MONITORINFO));
                if (!GetMonitorInfo(hMon, ref mi)) return false;
                mon = mi.rcMonitor;
                return true;
            }
            catch { return false; }
        }

        [System.Runtime.InteropServices.StructLayout(
            System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINTAPI ptReserved;
            public POINTAPI ptMaxSize;       // 最大化时的宽高
            public POINTAPI ptMaxPosition;   // 最大化时的左上角
            public POINTAPI ptMinTrackSize;
            public POINTAPI ptMaxTrackSize;
        }

        // 窗体底色跟主题 —— 圆角裁开四角后，露出来的就是这层颜色。
        // 不跟着主题的话，白天/护眼主题下四角会露出构造时写死的深色块。
        private void ApplyChromeColor()
        {
            try
            {
                Color bg;
                bool glass = (App.THEME == "glass");
                if (App.THEME == "light") bg = Color.FromArgb(254, 254, 255);
                else if (App.THEME == "eye") bg = Color.FromArgb(255, 251, 240);
                else if (glass) bg = Color.Transparent;
                else bg = Color.FromArgb(13, 17, 23);
                BackColor = bg;
                /* 2026-11-27：glass 走 DWM 亚克力 + WebView2 透明底，
                   这样页面里 html 透明时能直接看到桌面被模糊的颜色。 */
                ApplyAcrylic(glass);
                if (_web != null) _web.DefaultBackgroundColor = bg;
            }
            catch { }
        }

        // Win11：交给 DWM 画抗锯齿圆角。返回非 0 说明系统不支持（Win10），
        // 之后统一走 region 兜底。
        private void TryDwmCorner()
        {
            try
            {
                int build = Environment.OSVersion.Version.Build;
                if (build < 22000) { _dwmCorner = false; return; }

                int v = DWMWCP_ROUND;
                int hr = DwmSetWindowAttribute(
                    Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref v, sizeof(int));
                _dwmCorner = (hr == 0);

                // 读回校验：属性没被采纳时（部分无边框窗口会被忽略）退回 region。
                if (_dwmCorner)
                {
                    int back = -1;
                    if (DwmGetWindowAttribute(
                            Handle, DWMWA_WINDOW_CORNER_PREFERENCE, out back, sizeof(int)) == 0)
                    {
                        if (back != DWMWCP_ROUND && back != DWMWCP_ROUNDSMALL) _dwmCorner = false;
                    }
                }
            }
            catch { _dwmCorner = false; }
        }

        // 按当前尺寸 / DPI / 窗口状态重设圆角。三种情况：
        //   · 最大化或全屏  -> 取消圆角（全屏圆角是错的，而且尺寸变化会闪）
        //   · DWM 已接管     -> 什么都不做，交给系统（Win11，抗锯齿）
        //   · 其余            -> SetWindowRgn 按像素裁（Win10，1px 台阶）
        private void ApplyWindowCorner()
        {
            try
            {
                if (!IsHandleCreated) return;

                if (WindowState != FormWindowState.Normal)
                {
                    SetWindowRgn(Handle, IntPtr.Zero, true);
                    return;
                }
                if (_dwmCorner) return;

                int dpi = 96;
                try { dpi = DeviceDpi; } catch { }
                int r = (int)Math.Round(_cornerDip * (dpi / 96.0));
                if (r < 2) r = 2;

                // 宽高 +1：CreateRoundRectRgn 的右/下边界是开区间，不加会在右边和下边
                // 各少 1px，表现为窗口右下角有一条 1px 的缝。
                IntPtr h = CreateRoundRectRgn(0, 0, Width + 1, Height + 1, r * 2, r * 2);

                // SetWindowRgn 会接管这个 region 的所有权，系统负责释放 ——
                // 这里绝对不能再 DeleteObject，否则重复释放直接崩。
                SetWindowRgn(Handle, h, true);
            }
            catch { }
        }

        // ==================== A15：窗口开合与任务栏收起 ====================
        //
        // 1) 点任务栏图标不收起 —— 根因是样式位缺 WS_MINIMIZEBOX。
        //    实测本窗口样式 0x16010000 = VISIBLE|CLIPSIBLINGS|CLIPCHILDREN|TABSTOP，
        //    没有 WS_MINIMIZEBOX(0x00020000)。资源管理器据此判定"不可最小化"，
        //    点任务栏只激活不发 SC_MINIMIZE。无 WS_CAPTION 时补这一位不会画出
        //    系统按钮（标题栏是我们自绘的），只影响外壳判定。
        private const int WS_MINIMIZEBOX = 0x00020000;
        private const int WM_ACTIVATE = 0x0006;
        private const int WA_INACTIVE = 0;

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.Style |= WS_MINIMIZEBOX;
                // A17：无边框窗口在浅色桌面上"看不出边界"。
                // CS_DROPSHADOW 让系统给一层投影（配合页面内的 1px 描边），
                // 比自己在网页里画外阴影可靠 —— 网页画不了窗口以外的区域。
                cp.ClassStyle |= 0x00020000;   // CS_DROPSHADOW
                return cp;
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after,
            int x, int y, int cx, int cy, uint flags);

        private bool _tbChecking = false;

        /// <summary>
        /// 兜底：个别外壳版本即便有 WS_MINIMIZEBOX 也不发 SC_MINIMIZE（无边框窗口常见）。
        /// 判定方式 —— 窗口失活后看前台窗口的类名：任务是 Shell_TrayWnd /
        /// Shell_SecondaryTrayWnd 就说明用户点的是任务栏图标，自己收起。
        /// 点其它窗口时前台是那个窗口，不会误触发。
        /// </summary>
        private void CheckTaskbarMinimize()
        {
            if (_tbChecking) return;
            if (_closing) return;         // A17：正在关就别再插一脚把它最小化
            _tbChecking = true;
            System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
            t.Interval = 120;
            t.Tick += delegate
            {
                t.Stop();
                t.Dispose();
                _tbChecking = false;
                try
                {
                    IntPtr fg = GetForegroundWindow();
                    if (fg == IntPtr.Zero) return;
                    StringBuilder sb = new StringBuilder(96);
                    GetClassName(fg, sb, sb.Capacity);
                    string cn = sb.ToString();
                    if (cn == "Shell_TrayWnd" || cn == "Shell_SecondaryTrayWnd")
                        if (WindowState != FormWindowState.Minimized)
                            // A16：不再改窗口尺寸；A17：补上内容层收起动效。
                            PlayOutThen(delegate
                            {
                                if (WindowState != FormWindowState.Minimized)
                                    WindowState = FormWindowState.Minimized;
                            });
                }
                catch { }
            };
            t.Start();
        }

        // ==================== A16：窗口开合（不再改窗口尺寸） ====================
        // 上一版为了让窗口"从任务栏长出来"，用 SetWindowPos 把窗口**真缩**到 168x100，
        // 再靠 11 帧定时器放大回去。三个必现故障全部出在"改尺寸"这一步本身：
        //   ① 动画目标是运行时读的 Bounds —— 只要重入一次，目标就变成 168x100，
        //      窗口永远回不到正常大小；
        //   ② WebView2 初始化会堵住 UI 线程消息泵 1~3 秒，定时器帧整段丢失，
        //      动画停在第一帧，用户看到的就是"打开很小、点不动"；
        //   ③ 任何中断（另一个动画 Stop 掉这一个、OnFormClosing 被取消）都会把窗口
        //      停在中间尺寸**且不最小化** —— 用户截图里那个矮窗口正是这个残局。
        // 这一版彻底不碰窗口尺寸：窗口一步到位，动效交给页面内容
        // transform:scale(.94)→1 淡入（120ms，只重排一次，比每帧重排 11 次更省）。
        // 另加一道 EnsureSaneBounds 兜底，尺寸只要低于 MinimumSize 就立刻拉回。
        private Rectangle _sane;      // 最近一次"正常尺寸"，只用于兜底恢复

        // ==================== A17：收起 / 关闭动效（同样不碰窗口尺寸） ====================
        // 页面侧只加一个 .v17-out class（scale .96 + opacity 0，130ms），
        // 播完再由这里执行真正的动作（最小化 / Close）。
        // 这样"点一下就有反馈"，即使后面的清理慢，用户也不会以为没点上。
        private bool _closing;

        /// <summary>
        /// 关窗看门狗：清理路径（adb 同步读、线程 Abort）有可能卡住，
        /// 卡住时用户看到的是"窗口没了但进程还在、任务管理器里还挂着一个"。
        /// 给一个硬上限，超过就直接退，绝不把"关不掉"留给用户。
        /// 用后台线程而不是 Timer：UI 线程此时正好可能被清理堵住。
        /// </summary>
        private static void StartExitWatchdog(int ms)
        {
            try
            {
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    try { System.Threading.Thread.Sleep(ms); } catch { }
                    try { Environment.Exit(0); } catch { }
                });
            }
            catch { }
        }

        /// <summary>先让页面播 130ms 的收起动效，再执行 after。</summary>
        private void PlayOutThen(Action after)
        {
            bool started = false;
            try
            {
                if (_web != null && _web.CoreWebView2 != null)
                {
                    _web.CoreWebView2.ExecuteScriptAsync("window.v17Out && window.v17Out()");
                    started = true;
                }
            }
            catch { }
            if (!started) { try { after(); } catch { } return; }
            System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
            t.Interval = 130;
            t.Tick += delegate
            {
                t.Stop();
                t.Dispose();
                try { after(); } catch { }
            };
            t.Start();
        }

        /// <summary>记住当前正常尺寸（最小化 / 最大化时不动它）。</summary>
        private void RefreshSane()
        {
            try
            {
                if (IsDisposed) return;
                if (WindowState != FormWindowState.Normal) return;
                Rectangle b = Bounds;
                if (b.Width >= MinimumSize.Width && b.Height >= MinimumSize.Height) _sane = b;
            }
            catch { }
        }

        /// <summary>
        /// 尺寸兜底：窗口一旦被缩到比 MinimumSize 还小（历史遗留动画、外部
        /// SetWindowPos、Aero Snap 异常），立刻拉回 _sane，绝不留"小到不能用"的窗口。
        /// </summary>
        // 拖动缩放期间不许做"尺寸兜底"，否则会把正在拖的窗口拉回旧尺寸（回弹根因）
        private bool _inSizeMove;
        private int _hitBorder = 6;          // 缩放热区像素（按 DPI 换算）
        private int _lastCornerTick;
        private int _lastPushW = -1, _lastPushH = -1;

        private void EnsureSaneBounds()
        {
            try
            {
                if (IsDisposed || !IsHandleCreated) return;
                if (WindowState != FormWindowState.Normal) return;
                if (_inSizeMove) return;      // 正在拖缩放：别抢方向盘
                Rectangle b = Bounds;
                int minW = MinimumSize.Width, minH = MinimumSize.Height;
                if (b.Width >= minW && b.Height >= minH) { _sane = b; return; }

                Rectangle t = _sane;
                if (t.Width < minW || t.Height < minH)
                {
                    Rectangle wa = Screen.FromHandle(Handle).WorkingArea;
                    int w = Math.Min(Math.Max(minW, 1100), wa.Width);
                    int h = Math.Min(Math.Max(minH, 760), wa.Height);
                    t = new Rectangle(wa.Left + (wa.Width - w) / 2,
                                      wa.Top + (wa.Height - h) / 2, w, h);
                }
                // SWP_NOZORDER(0x0004) | SWP_NOACTIVATE(0x0010)
                SetWindowPos(Handle, IntPtr.Zero, t.X, t.Y, t.Width, t.Height, 0x0004 | 0x0010);
                _sane = t;
                GuiEntry.Dump("EnsureSaneBounds 拉回尺寸",
                    new Exception(b.Width + "x" + b.Height + " -> " + t.Width + "x" + t.Height));
            }
            catch { }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // 窗口尺寸在构造函数里就定了，这里只做一次兜底校验 ——
            // 不再存在"先缩小再放大"的中间态，从根上不可能出现小窗口。
            RefreshSane();
            EnsureSaneBounds();
            // 先强行给一个合法尺寸，再让 FitToScreen 只在"屏幕装不下"时收窄。
            // 这一步挡住一切历史脏尺寸（曾出现 300px 宽 → 只剩导航条）。
            MinimumSize = new Size(820, 560);
            if (Width < 820 || Height < 560) Size = new Size(1100, 760);
            FitToScreen();            // 扩展屏（可能比 1100x760 小）再适配

            // ===== 自测：跨屏最大化（ADBTOOL_WINTEST=1 时自动跑一次并写日志）=====
            // 为什么要有：这个 bug 我改了很多轮都没对，因为**从没在真实多屏上跑过**。
            // 现在让程序自己去第二块屏最大化，把几何写进日志，用数据判定对错。
            try
            {
                if (Environment.GetEnvironmentVariable("ADBTOOL_WINTEST") == "1")
                {
                    var scr = Screen.AllScreens;
                    GuiEntry.Dump("自测-屏幕清单", new Exception(
                        "共 " + scr.Length + " 块屏： " + string.Join(" | ",
                            Array.ConvertAll(scr, x => (x.Primary ? "主屏" : "副屏") + x.Bounds + " 工作区" + x.WorkingArea))));

                    if (scr.Length > 1)
                    {
                        Screen other = null;
                        for (int i = 0; i < scr.Length; i++) if (!scr[i].Primary) { other = scr[i]; break; }
                        if (other != null)
                        {
                            WindowState = FormWindowState.Normal;
                            Location = new Point(other.WorkingArea.Left + 60, other.WorkingArea.Top + 60);
                            Size = new Size(1000, 700);
                            var t = new System.Windows.Forms.Timer();
                            t.Interval = 1200;
                            t.Tick += delegate(object a, EventArgs b)
                            {
                                t.Stop(); t.Dispose();
                                try { WindowState = FormWindowState.Maximized; } catch { }
                                var t2 = new System.Windows.Forms.Timer();
                                t2.Interval = 1200;
                                t2.Tick += delegate(object c, EventArgs d)
                                {
                                    t2.Stop(); t2.Dispose();
                                    IntPtr hm = MonitorFromWindow(Handle, MONITOR_DEFAULTTONEAREST);
                                    RECT mr; GetMonitorInfoRect(hm, out mr);
                                    GuiEntry.Dump("自测-最大化结果", new Exception(
                                        "WindowState=" + WindowState + " Bounds=" + Bounds
                                        + " 显示器=" + mr.Left + "," + mr.Top + "-" + mr.Right + "," + mr.Bottom
                                        + " 目标副屏=" + other.Bounds));
                                    try { Application.Exit(); } catch { }
                                };
                                t2.Start();
                            };
                            t.Start();
                        }
                    }
                }
            }
            catch { }

            // 2026-11-23：把最终生效的几何写进日志，便于一眼确认"窗口到底多宽"。
            try
            {
                GuiEntry.Dump("启动窗口几何", new Exception(
                    "Bounds=" + Bounds.Width + "x" + Bounds.Height + "@" + Left + "," + Top
                    + "  Min=" + MinimumSize.Width + "x" + MinimumSize.Height
                    + "  屏=" + Screen.FromPoint(Cursor.Position).Bounds
                    + "  工作区=" + Screen.FromPoint(Cursor.Position).WorkingArea));
            }
            catch { }
            ClampToScreen();          // 再保证位置在可见区
        }

        /// <summary>适配扩展屏 / 小屏 / 竖屏（2026-11-23）。
        /// 现象：程序在主屏上开得好好的，拖到扩展屏（或直接被系统放到扩展屏）后
        /// 内容被右侧裁掉 —— 因为 ClientSize 写死 1100x760、MinimumSize 820x560，
        /// 而扩展屏可能只有 800~1024 宽。这里按当前屏工作区收紧尺寸和下限。
        /// </summary>
        private void FitToScreen()
        {
            try
            {
                if (IsDisposed || !IsHandleCreated) return;
                // 2026-11-23：启动时若已是最大化就不要再动它（否则会"还原成小窗"）
                // 用 FromHandle 在扩展屏（负坐标）上会拿到上一次残留位置算出的
                // 工作区，窗口被摆到屏幕外，只剩导航栏一条露出来（用户截图现象）。
                if (WindowState != FormWindowState.Normal) return;
                Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;

                int wantW = Math.Min(1100, Math.Max(520, wa.Width - 40));
                int wantH = Math.Min(760, Math.Max(420, wa.Height - 40));

                // 2026-11-23（根因修复）：**不要再改 MinimumSize**。
                // 之前这里把下限按屏宽缩过，一旦某次 wa 取错（负数/异常屏），
                // 下限就被永久改小，窗口被拖成 300px 宽也能成立 ——
                // 用户看到的就是"只剩一条导航，右边全黑"。
                // 下限恒为 820x560；屏幕更小时宁可窗口比屏宽，也不要让界面塌掉。
                MinimumSize = new Size(820, 560);

                if (Width < 820) Width = 820;
                if (Height < 560) Height = 560;
                if (Width > wa.Width || Height > wa.Height)
                    Size = new Size(wantW, wantH);

                Location = new Point(wa.Left + Math.Max(0, (wa.Width - Width) / 2),
                                     wa.Top + Math.Max(0, (wa.Height - Height) / 2));
                RefreshSane();
            }
            catch { }
        }

        // 最大化尺寸实时算：不用 MaximizedBounds。
        // MaximizedBounds 是"设一次就一直用"的缓存，窗口拖到另一块屏（不同分辨率/
        // 不同 DPI）后它还是老值 —— 这就是"接 27 寸屏后最大化没铺满"的根因。
        // WM_GETMINMAXINFO 每次最大化都会问一遍，在这里按当前屏工作区回答即可。
        protected override void WndProc(ref Message m)
        {
            try
            {
                /* 2026-11-28（D18）：最大化 → 最小化 → 从任务栏恢复，
                   窗口会被重算成 Screen.Bounds（含任务栏），底部压到任务栏下。
                   恢复必经 WM_ACTIVATE / WM_SHOWWINDOW，这里延后一帧再纠正 ——
                   当场改尺寸会被系统随后覆盖。 */
                if (m.Msg == WM_ACTIVATE || m.Msg == WM_SHOWWINDOW)
                {
                    if (WindowState == FormWindowState.Maximized && !_closing)
                    {
                        try
                        {
                            BeginInvoke((Action)delegate
                            {
                                if (!_closing) EnsureInsideWorkingArea(false);
                            });
                        }
                        catch { }
                    }
                }

                if (m.Msg == WM_SETTINGCHANGE)
                {
                    /* 2026-11-27（D13）：任务栏自动隐藏/展开、任务栏高度变化
                       不会触发 DisplaySettingsChanged，只发 WM_SETTINGCHANGE
                       （lParam = "TraySettings"）。这里接住并防抖纠正窗口。 */
                    try
                    {
                        string area = (m.LParam == IntPtr.Zero) ? ""
                            : (System.Runtime.InteropServices.Marshal.PtrToStringUni(m.LParam) ?? "");
                        if (area.IndexOf("TraySettings", StringComparison.OrdinalIgnoreCase) >= 0
                            || area.IndexOf("WindowMetrics", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            ScheduleMaxFix();
                        }
                    }
                    catch { }
                }
                if (m.Msg == WM_GETICON)
                {
                    /* 2026-11-27（D11）：ShowIcon=false 时窗口不主动提供图标，
                       Windows 问 WM_GETICON 只能拿到默认值 → 缩略图标题栏显示"原始图标"。
                       这里直接回答：小图标给 16、大图标给 32。 */
                    int which = (int)m.WParam.ToInt64();
                    if (which == ICON_SMALL || which == ICON_SMALL2)
                    {
                        if (_icoSmall != null) { m.Result = _icoSmall.Handle; return; }
                    }
                    else if (which == ICON_BIG)
                    {
                        if (_icoBig != null) { m.Result = _icoBig.Handle; return; }
                    }
                }
                /* 2026-11-28（D19 重构）：双击标题栏、Win+↑ 会发 SC_MAXIMIZE，
                   这里截住改成自算最大化；SC_RESTORE 同理。 */
                if (m.Msg == 0x0112 /* WM_SYSCOMMAND */)
                {
                    int sc = m.WParam.ToInt32() & 0xFFF0;
                    if (sc == 0xF030) { DoFakeMax(); return; }
                    /* 2026-11-28 热修：窗口是最小化状态时，SC_RESTORE 必须交给系统，
                       否则吞掉之后窗口永远停在最小化 —— 表现就是"dock 点不开"。 */
                    if (sc == 0xF120 && WindowState != FormWindowState.Minimized)
                    {
                        DoFakeRestore(); return;
                    }
                }

                if (m.Msg == WM_GETMINMAXINFO)
                {
                    /* 2026-11-23 最终处置：**不再自己算最大化几何**。
                       前几轮我们手工设置 ptMaxPosition / ptMaxSize，在跨屏时反复
                       出错（绝对坐标 vs 相对显示器、句柄缓存判错屏），而且和
                       ClampToScreen 互相打架。这些都属于"和系统抢活干"。
                       现在只约束最小尺寸，位置/大小全部交给 Windows 原生处理 ——
                       系统对多显示器最大化的实现本来就是对的。 */
                    MINMAXINFO mmi = (MINMAXINFO)m.GetLParam(typeof(MINMAXINFO));
                    mmi.ptMinTrackSize.X = MinimumSize.Width;
                    mmi.ptMinTrackSize.Y = MinimumSize.Height;

                    /* 2026-11-27（D2 真修）：无边框窗口最大化会铺满整屏、盖住任务栏。
                       MaximizedBounds 只在进入最大化那一刻生效，任务栏变化/换屏后失效
                       （用户实测：全屏后底部输出条被任务栏遮住）。
                       这里在 WM_GETMINMAXINFO 里直接把最大化矩形限制到工作区：
                       位置用「相对所在显示器原点」的坐标，避免跨屏绝对坐标出错。 */
                    try
                    {
                        /* 2026-11-28：换成通行实现（GitHub/CSDN 上被广泛使用的
                           WmGetMinMaxInfo）：MonitorFromWindow + GetMonitorInfo，
                           ptMaxSize **等于工作区尺寸本身**。
                           之前我们额外加了 nonClientW/H，无边框窗口下这个值不是 0，
                           于是最大化矩形比工作区大一圈 —— 副屏上就表现为底部溢出。 */
                        IntPtr hMon = MonitorFromWindow(m.HWnd, 2 /* MONITOR_DEFAULTTONEAREST */);
                        RECT work, mon;
                        if (hMon != IntPtr.Zero && GetMonitorWorkRect(hMon, out work, out mon))
                        {
                            mmi.ptMaxPosition.X = Math.Abs(work.Left - mon.Left);
                            mmi.ptMaxPosition.Y = Math.Abs(work.Top - mon.Top);
                            mmi.ptMaxSize.X = Math.Abs(work.Right - work.Left);
                            mmi.ptMaxSize.Y = Math.Abs(work.Bottom - work.Top);
                            if (mmi.ptMaxTrackSize.X < mmi.ptMaxSize.X) mmi.ptMaxTrackSize.X = mmi.ptMaxSize.X;
                            if (mmi.ptMaxTrackSize.Y < mmi.ptMaxSize.Y) mmi.ptMaxTrackSize.Y = mmi.ptMaxSize.Y;
                        }
                    }
                    catch { }

                    System.Runtime.InteropServices.Marshal.StructureToPtr(
                        mmi, m.LParam, false);
                    return;
                }
                /* 2026-11-28 热修：自算最大化时把窗口拖到另一块屏，
                   Bounds 仍是上一块屏的尺寸 → 在主屏上就溢出。
                   拖动结束（WM_EXITSIZEMOVE）后按"当前所在屏"重新贴合。 */
                if (m.Msg == 0x0232 /* WM_EXITSIZEMOVE */ && _fakeMax)
                {
                    try
                    {
                        IntPtr hm = MonitorFromWindow(Handle, MONITOR_DEFAULTTONEAREST);
                        RECT wk, mn;
                        if (hm != IntPtr.Zero && GetMonitorWorkRect(hm, out wk, out mn))
                        {
                            Rectangle wa = new Rectangle(wk.Left, wk.Top,
                                Math.Abs(wk.Right - wk.Left), Math.Abs(wk.Bottom - wk.Top));
                            if (Bounds != wa) { Bounds = wa; PushWinState(); }
                        }
                    }
                    catch { }
                }

                if (m.Msg == WM_ACTIVATE)
                {
                    // 点任务栏图标收起（兜底，见 CheckTaskbarMinimize 注释）
                    int wa2 = (int)(m.WParam.ToInt64() & 0xFFFF);
                    if (wa2 == WA_INACTIVE) CheckTaskbarMinimize();
                    else
                    {
                        // A16：从最小化恢复 / 被激活时校验一次尺寸。
                        // 用 BeginInvoke 延后，等 WindowState 真正回到 Normal 再判断，
                        // 否则会把恢复过程中的临时状态误判成"尺寸异常"。
                        try
                        {
                            BeginInvoke((Action)delegate
                            {
                                if (_closing) return;       // A17：正在关就别再拉尺寸
                                RefreshSane();
                                EnsureSaneBounds();
                                ClampToScreen();
                                // 从最小化恢复：把收起动效留下的 scale/opacity 复位
                                try
                                {
                                    if (_web != null && _web.CoreWebView2 != null)
                                        _web.CoreWebView2.ExecuteScriptAsync(
                                            "window.v17InRestore && v17InRestore()");
                                }
                                catch { }
                            });
                        }
                        catch { }
                    }
                }
                if (m.Msg == WM_ENTERSIZEMOVE)
                {
                    _inSizeMove = true;
                }
                if (m.Msg == WM_EXITSIZEMOVE)
                {
                    _inSizeMove = false;
                    ClampToScreen();
                    // 拖完再统一收尾：重设圆角 + 同步最大化状态（拖动中不做，省得卡）
                    ApplyWindowCorner();
                    PushWinState();
                    _lastPushW = Width; _lastPushH = Height;
                }
                if (m.Msg == WM_NCHITTEST)
                {
                    // 边角命中：返回 HT* 让系统接管缩放（左键拖动即可拉伸）
                    Point pt = PointToClient(new Point(
                        (short)(m.LParam.ToInt64() & 0xFFFF),
                        (short)((m.LParam.ToInt64() >> 16) & 0xFFFF)));
                    int W = ClientSize.Width, H = ClientSize.Height, b = _hitBorder;
                    bool left = pt.X <= b, right = pt.X >= W - b;
                    bool top = pt.Y <= b, bottom = pt.Y >= H - b;
                    int hit = 0;
                    if (top && left) hit = HTTOPLEFT;
                    else if (top && right) hit = HTTOPRIGHT;
                    else if (bottom && left) hit = HTBOTTOMLEFT;
                    else if (bottom && right) hit = HTBOTTOMRIGHT;
                    else if (left) hit = HTLEFT;
                    else if (right) hit = HTRIGHT;
                    else if (top) hit = HTTOP;
                    else if (bottom) hit = HTBOTTOM;
                    if (hit != 0 && WindowState == FormWindowState.Normal)
                    {
                        m.Result = (IntPtr)hit;
                        return;
                    }
                }
                if (m.Msg == WM_DISPLAYCHANGE)
                {
                    ScheduleScreenFix();          // 2026-11-28（D19）：分辨率/显示器变化
                    base.WndProc(ref m);
                    return;
                }
                if (m.Msg == WM_DPICHANGED)
                {
                    // 拖到另一块 DPI 不同的屏：圆角像素半径要按新 DPI 重算
                    ScheduleScreenFix();          // 2026-11-28（D19）：边界也要重算
                    base.WndProc(ref m);
                    ApplyWindowCorner();
                    return;
                }
            }
            catch { }
            base.WndProc(ref m);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            UpdateMaximizedBounds();

            // ---- A13：圆角 + 窗体底色 ----
            // 圆角要在句柄就绪后才能设；底色必须在圆角之前定好，
            // 否则裁掉四角的一瞬间会露出构造时那个深色底。
            ApplyChromeColor();
            TryDwmCorner();
            ApplyWindowCorner();
        }

        /// <summary>把窗口钳回当前屏幕工作区（2026-11-23）。
        /// 现象：最大化/还原后窗口跑到屏幕左侧之外，标题栏左边和内容被切掉，
        /// 用户看到的就是"全屏显示不全"。原因是多显示器/DPI 切换后 Location
        /// 可能落在负坐标，而我们只兜了尺寸、没兜位置。</summary>
        private void ClampToScreen()
        {
            try
            {
                if (IsDisposed || !IsHandleCreated) return;
                if (WindowState != FormWindowState.Normal) return;

                /* 2026-11-23（关键）：钳位**只能在本显示器内微调**，绝不能跨屏搬动。
                   之前用 Screen.FromHandle(Handle)：最大化过渡帧里句柄常被判定在
                   原来的笔记本屏上，于是"把扩展屏上的窗口搬回笔记本"，用户看到的
                   就是"点全屏→跳回笔记本且变小"。改成 MonitorFromWindow 取窗口
                   真正所在的屏，并且只在它自己的工作区内收边。 */
                IntPtr hm = MonitorFromWindow(Handle, MONITOR_DEFAULTTONEAREST);
                RECT mr;
                Rectangle wa;
                if (GetMonitorInfoRect(hm, out mr))
                    wa = Rectangle.FromLTRB(mr.Left, mr.Top, mr.Right, mr.Bottom);
                else
                    wa = Screen.FromHandle(Handle).WorkingArea;

                // 已经在工作区内就什么都不做（避免无谓的 Location 写入引发抖动）
                if (wa.Contains(new Rectangle(Left, Top, Math.Min(Width, 1), Math.Min(Height, 1)))
                    && Left + Width <= wa.Right && Top + Height <= wa.Bottom)
                    return;

                int x = Left, y = Top, w = Width, h = Height;
                bool mover = false;
                if (x + w <= wa.Left + 40) { x = wa.Left; mover = true; }      // 整窗在左侧外面
                if (x < wa.Left) { x = wa.Left; mover = true; }
                if (y < wa.Top) { y = wa.Top; mover = true; }
                if (x + w > wa.Right) { x = Math.Max(wa.Left, wa.Right - w); mover = true; }
                if (y + h > wa.Bottom) { y = Math.Max(wa.Top, wa.Bottom - h); mover = true; }
                if (mover) Location = new Point(x, y);
            }
            catch { }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);

            // 2026-11-21：拖动缩放时 OnResize 一秒几十次，原来每次都发 IPC + 重建 region，
            // 拖起来一顿一顿。现在：
            //   · 状态推送：尺寸变化 ≥8px 才发
            //   · region 重设：最快 80ms 一次；松手时（WM_EXITSIZEMOVE）再补一次精确的
            if (_lastPushW < 0 || Math.Abs(Width - _lastPushW) >= 8 || Math.Abs(Height - _lastPushH) >= 8)
            {
                PushWinState();
                _lastPushW = Width; _lastPushH = Height;
            }

            // 2026-11-23：这里不再调用 ClampToScreen。
            // 它会在最大化过渡帧把窗口搬回"它以为的屏"，正是"点全屏跳回笔记本"的元凶。

            int now = Environment.TickCount;
            if (_inSizeMove && now - _lastCornerTick < 80) return;
            _lastCornerTick = now;
            ApplyWindowCorner();

            /* 2026-11-26（D2）：最大化时窗口越界 → 底部输出条落到屏幕外。
               原因：MaximizedBounds 只在 OnLoad 算一次，换屏/任务栏变化/DPI 调整后失效。
               这里按当前状态补一次：正常态重算目标矩形，最大化态检查并纠正。 */
            /* 只在正常态重算目标矩形。最大化态的越界纠正放到 WM_EXITSIZEMOVE
               与显示设置变化事件里做 —— 在 OnResize 里切状态会自激（窗口上下闪）。 */
            if (WindowState == FormWindowState.Normal) UpdateMaximizedBounds();
        }

        /* 2026-11-28（D19）：拖到副屏最大化会溢出。
           根因：UpdateMaximizedBounds() 里有 `if (WindowState != Normal) return;`
           —— 窗口已经是最大化状态时它直接返回，MaximizedBounds 永远停在主屏矩形。
           这里单独做一次"允许在最大化状态下更新"的重算。 */
        private void RecalcForScreenChange()
        {
            try
            {
                Rectangle wa = Screen.FromControl(this).WorkingArea;
                bool changed = (MaximizedBounds != wa);
                if (changed) MaximizedBounds = wa;

                if (WindowState == FormWindowState.Maximized)
                {
                    Rectangle b = Bounds;
                    bool outOfArea = b.Bottom > wa.Bottom + 1 || b.Top < wa.Top - 1
                                  || b.Right > wa.Right + 1 || b.Left < wa.Left - 1;
                    if (changed || outOfArea) EnsureInsideWorkingArea(true);
                }
                else UpdateMaximizedBounds();
            }
            catch { }
        }

        private System.Windows.Forms.Timer _scrTimer;
        private void ScheduleScreenFix()
        {
            try
            {
                if (_scrTimer == null)
                {
                    _scrTimer = new System.Windows.Forms.Timer();
                    _scrTimer.Interval = 200;   // 跨屏拖动会连发多条，防抖
                    _scrTimer.Tick += delegate
                    {
                        _scrTimer.Stop();
                        if (_closing) return;
                        RecalcForScreenChange();
                    };
                }
                _scrTimer.Stop();
                _scrTimer.Start();
            }
            catch { }
        }

        /* 任务栏变化 250ms 内只纠正一次：动画期间会连发多条 WM_SETTINGCHANGE，
           每条都去切窗口状态就会闪。 */
        private void ScheduleMaxFix()
        {
            try
            {
                if (_trayTimer == null)
                {
                    _trayTimer = new System.Windows.Forms.Timer();
                    _trayTimer.Interval = 250;
                    _trayTimer.Tick += delegate
                    {
                        _trayTimer.Stop();
                        if (_closing) return;
                        try { EnsureInsideWorkingArea(false); } catch { }
                    };
                }
                _trayTimer.Stop();
                _trayTimer.Start();
            }
            catch { }
        }

        /* 纠正"最大化但超出工作区"：窗口 Bottom 超过 WorkingArea.Bottom 时，
           先回 Normal、设对 MaximizedBounds，再重新最大化。 */
        private void EnsureInsideWorkingArea(bool force)
        {
            try
            {
                Rectangle wa = Screen.FromControl(this).WorkingArea;
                Rectangle b = Bounds;
                bool outOfArea = b.Bottom > wa.Bottom + 1 || b.Top < wa.Top - 1
                              || b.Right > wa.Right + 1 || b.Left < wa.Left - 1;
                if (!outOfArea && !force) return;
                /* 2026-11-28（D18）：原来这里直接 return —— 若最大化恰好发生在
                   _fixingMax 为 true 的窗口期，这次纠正被丢弃且永不重来。
                   改成排队重试一次。 */
                /* 2026-11-28 热修：WM_SIZE 兜底会造成 Normal→Maximized→WM_SIZE 死循环
                   （窗口上下闪、关不掉）。除了删掉那个兜底，这里再加一道频率闸：
                   400ms 内最多纠正一次，任何调用方都不可能再把它变成振荡。 */
                int nowTick = Environment.TickCount;
                if (nowTick - _lastMaxFixTick < 400) return;
                _lastMaxFixTick = nowTick;

                if (_fixingMax)
                {
                    try { BeginInvoke((Action)delegate { if (!_closing) EnsureInsideWorkingArea(false); }); }
                    catch { }
                    return;
                }
                _fixingMax = true;
                MaximizedBounds = wa;
                if (WindowState == FormWindowState.Maximized)
                {
                    WindowState = FormWindowState.Normal;
                    WindowState = FormWindowState.Maximized;
                }
                // 用 BeginInvoke 解锁，避开本帧内的重入（否则仍可能在同一消息循环里连切）
                try { BeginInvoke((Action)delegate { _fixingMax = false; }); }
                catch { _fixingMax = false; }
            }
            catch { }
        }

        /* ★ 2026-11-23（第 23 批）：窗口激活（从任务栏 / Dock 唤起）时校正缩放。
           现象：从 dock 打开应用再操作，界面会"缩一下"。
           原因是 WebView2 在窗口重新激活/还原时，会把 ZoomFactor 退回默认 1.0
           一帧，然后页面或我们自己的 uizoom 再改回来 —— 这一来一回就是用户看到的闪缩。
           对策：记住页面最后要求的 _wantZoom，激活时如果发现被改掉了，
                立刻改回去。即使 WebView2 又重置一次，我们也在同一帧纠正，
                中间不会有可见的过渡。 */
        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            RestoreZoom();
        }

        private void RestoreZoom()
        {
            try
            {
                if (_web == null || _web.CoreWebView2 == null) return;
                double want = _wantZoom;
                if (want <= 0) want = PrefsZoom(App.PREFS);   // 页面还没报过，用 ini 的
                if (want <= 0) return;
                if (Math.Abs(_web.ZoomFactor - want) > 0.0001)
                    _web.ZoomFactor = want;
            }
            catch { }
        }

        // 最大化 / 还原后要告诉页面：最大化按钮图标要换成"还原"，边缘热区要藏起来。
        /* ===== 2026-11-28（D19 重构）：放弃系统最大化，改"自算最大化" =====
           系统最大化在无边框 + 多显示器场景下反复出问题（D2/D13/D18/D19 都是它）：
           MaximizedBounds、WM_GETMINMAXINFO、DPI、任务栏位置互相影响，难以收敛。
           这里改成：窗口永远保持 Normal，最大化 = 自己把 Bounds 设成当前显示器的工作区。
           好处：矩形来源单一（MonitorInfo.rcWork），不再受系统最大化几何影响。 */
        private bool _fakeMax = false;
        private Rectangle _preMaxBounds = Rectangle.Empty;

        private void DoFakeMax()
        {
            try
            {
                if (WindowState != FormWindowState.Normal) WindowState = FormWindowState.Normal;
                if (!_fakeMax) _preMaxBounds = Bounds;

                IntPtr hMon = MonitorFromWindow(Handle, MONITOR_DEFAULTTONEAREST);
                RECT work, mon;
                if (hMon != IntPtr.Zero && GetMonitorWorkRect(hMon, out work, out mon))
                {
                    _fakeMax = true;
                    Bounds = new Rectangle(work.Left, work.Top,
                                           Math.Abs(work.Right - work.Left),
                                           Math.Abs(work.Bottom - work.Top));
                    PushWinState();
                }
            }
            catch { }
        }

        private void DoFakeRestore()
        {
            try
            {
                _fakeMax = false;
                if (_preMaxBounds.Width > 200 && _preMaxBounds.Height > 200)
                {
                    Rectangle b = _preMaxBounds;
                    // 目标屏工作区内夹一下，避免还原到已拔掉的显示器
                    Rectangle wa = Screen.FromRectangle(b).WorkingArea;
                    if (!wa.IntersectsWith(b)) b = new Rectangle(wa.Left + 60, wa.Top + 60, 1000, 700);
                    Bounds = b;
                }
                PushWinState();
            }
            catch { }
        }

        private void PushWinState()
        {
            try
            {
                if (_web == null || _web.CoreWebView2 == null) return;
                PushOnUi(
                    "{\"kind\":\"winstate\",\"max\":"
                    + ((_fakeMax || WindowState == FormWindowState.Maximized) ? "1" : "0") + "}");
            }
            catch { }
        }

        private void PushRaw(string json)
        {
            if (json == null) return;
            try
            {
                if (_web == null)
                {
                    GuiEntry.Trace("PushRaw 丢弃（_web 未创建）");
                    return;
                }
                /* ★★ 2026-11-29：文本阅读"打不开"的**真正原因**
                   --------------------------------------------------------------
                   这里原来写的是：
                       if (_web != null && _web.CoreWebView2 != null) PushOnUi(json);
                   CoreWebView2 的 getter **只能在 UI 线程访问**。而本方法的调用方
                   全在后台线程（ReadTextFile 的读盘线程、RunTextSave 的保存线程），
                   于是每次都在这里抛：
                       InvalidOperationException: CoreWebView2 can only be accessed
                       from the UI thread
                   然后被外层 catch 吞掉 —— **消息从未发出**，页面一片安静。

                   现场日志（修前）：
                     21:07:20 textfile: 读到 244 字符 / 685 字节 / UTF-8
                     21:07:20 textfile: 已推送                ← 其实没推出去
                     gui_error.log: [PushRaw] CoreWebView2 can only be accessed from the UI thread

                   所以"选完文件没反应""拖进来没反应""保存没提示"是同一个 bug，
                   而且从文本编辑器上线起就一直是坏的（7 个 PushRaw 全中）。

                   修法：这里只判 _web 是否创建，**线程切换一律交给 PushOnUi**
                   （它内部用 InvokeRequired + BeginInvoke，那才是安全入口）。 */
                PushOnUi(json);
            }
            catch (Exception ex) { GuiEntry.Dump("PushRaw", ex); }
        }

        // ====================================================================
        //  2026-11-22（第 15 批）：后台线程安全推送
        // --------------------------------------------------------------------
        //  ★ 背景：WebView2 的 PostWebMessageAsJson 只能在 UI 线程调，
        //    后台线程直接调会抛 InvalidOperationException。
        //    如果外面套了 try{}catch{}（我们到处都是），异常被静默吞掉 ——
        //    表现就是"后台算完了，但页面什么都没收到"，极难排查。
        //
        //  已经踩过两次：
        //    · 第 12 批 定时任务日志推不出去（轮次在涨、页面没日志）
        //    · 第 14 批 诊断页车机信息卡在"正在读取"（就是本函数的由来）
        //
        //  ★ 以后**任何后台线程**要推消息，一律用这个，别直接调
        //    CoreWebView2.PostWebMessageAsJson。
        //
        //  用 BeginInvoke（异步投递）而不是 Invoke（同步等待）：
        //    Invoke 会阻塞后台线程等 UI 处理完，高频推送时会把节奏拖慢。
        // ====================================================================
        private void PushOnUi(string json)
        {
            if (json == null) return;
            try
            {
                if (_web == null) return;
                /* 2026-11-29：句柄还没创建时，InvokeRequired 在部分情况下会返回 false，
                   于是走到 else 分支直接在后台线程访问 CoreWebView2 → 抛
                   "can only be accessed from the UI thread"。这里先挡一道。
                   （窗口创建完成前的推送本来也送不到，留个痕迹即可。） */
                if (!_web.IsHandleCreated)
                {
                    GuiEntry.Trace("PushOnUi 丢弃（窗口句柄未创建）");
                    return;
                }

                if (_web.InvokeRequired)
                {
                    _web.BeginInvoke((MethodInvoker)delegate
                    {
                        try
                        {
                            if (_web != null && _web.CoreWebView2 != null)
                                _web.CoreWebView2.PostWebMessageAsJson(json);
                            else
                                GuiEntry.Trace("PushOnUi 丢弃（async 时 web 已失效）");
                        }
                        catch (Exception ex2) { GuiEntry.Dump("PushOnUi(async)", ex2); }
                    });
                }
                else
                {
                    if (_web.CoreWebView2 != null)
                        _web.CoreWebView2.PostWebMessageAsJson(json);
                    else
                        GuiEntry.Trace("PushOnUi 丢弃（CoreWebView2 为空）");
                }
            }
            catch (Exception ex) { GuiEntry.Dump("PushOnUi", ex); }
        }

        // ---------------- 界面搭建 ----------------

        // WebView2 用户数据目录（运行期缓存，约 70 MB，绝不能放进发布目录）。
        //
        // 落点优先级：
        //   1) %LOCALAPPDATA%\adb_Tool\WebView2   —— 正常情况
        //   2) %TEMP%\adb_Tool_WebView2           —— LocalAppData 取不到时兜底
        //   3) exe 目录\wb2data                   —— 最后兜底（至少能跑起来）
        // 每层都要保证目录存在，CreateAsync 不会替你建。
        private static string ResolveWebDataDir()
        {
            string root = "";
            try
            {
                root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            }
            catch { root = ""; }

            if (string.IsNullOrEmpty(root) || root.Trim().Length == 0)
            {
                try { root = Environment.GetEnvironmentVariable("LOCALAPPDATA"); }
                catch { root = ""; }
            }

            if (!string.IsNullOrEmpty(root) && root.Trim().Length > 0)
            {
                return System.IO.Path.Combine(root, "adb_Tool", "WebView2");
            }

            try
            {
                string tmp = System.IO.Path.GetTempPath();
                if (!string.IsNullOrEmpty(tmp) && tmp.Trim().Length > 0)
                {
                    return System.IO.Path.Combine(tmp, "adb_Tool_WebView2");
                }
            }
            catch { }

            return System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wb2data");
        }

        // 清理旧版本遗留在 exe 目录里的 wb2data（最多 70 MB）。
        //
        // 老版本把缓存写在 exe 同级，升级上来的机器目录里还留着这份垃圾。
        // 这里在启动时顺手删掉 —— 但要满足两个前提，避免误删或删一半：
        //   1) 目录必须在 exe 同级（只删自己那份，绝不碰别的路径）；
        //   2) 删除失败就静默放弃（可能被占用），下次启动再试，绝不报错打扰用户。
        // 用后台线程做，避免删除 70 MB 时窗口卡住。
        private static void CleanupLegacyWebData()
        {
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string legacy = System.IO.Path.Combine(baseDir, "wb2data");
                bool hasDir = System.IO.Directory.Exists(legacy);

                // 旧版本的诊断日志也写在 exe 同级，一并清掉（现在改到 LocalAppData\logs）。
                // 但如果日志目录本身就兜底回了 exe 同级，那就不能删 —— 那是当前正在写的。
                string[] legacyFiles = new string[] { "gui_trace.log", "gui_error.log", "gui_selfcheck.log" };
                bool hasFile = false;
                bool sameDir = string.Equals(
                    System.IO.Path.GetFullPath(GuiEntry.LogDir()).TrimEnd('\\'),
                    System.IO.Path.GetFullPath(baseDir).TrimEnd('\\'),
                    StringComparison.OrdinalIgnoreCase);
                if (!sameDir)
                {
                    for (int i = 0; i < legacyFiles.Length; i++)
                    {
                        if (System.IO.File.Exists(System.IO.Path.Combine(baseDir, legacyFiles[i])))
                            hasFile = true;
                    }
                }
                if (!hasDir && !hasFile) return;

                System.Threading.Thread t = new System.Threading.Thread(
                    new System.Threading.ThreadStart(delegate()
                    {
                        if (hasDir)
                        {
                            try { System.IO.Directory.Delete(legacy, true); }
                            catch { /* 被占用 / 无权限：留给下次 */ }
                        }
                        if (!sameDir)
                        {
                            for (int i = 0; i < legacyFiles.Length; i++)
                            {
                                try
                                {
                                    string f = System.IO.Path.Combine(baseDir, legacyFiles[i]);
                                    if (System.IO.File.Exists(f)) System.IO.File.Delete(f);
                                }
                                catch { }
                            }
                        }
                    }));
                t.IsBackground = true;
                t.Start();
            }
            catch { }
        }

        private void BuildUi()
        {
            _web = new WebView2();
            _web.Dock = DockStyle.Fill;

            /* ★ 2026-11-23（第 23 批）：修"黑夜模式下 Dock 唤起闪白"。
               WebView2 控件的 DefaultBackgroundColor 默认是**白色**。
               页面内容渲染出来之前（尤其从任务栏恢复、窗口重绘的瞬间），
               这块白底会露出来 → 深色主题下就是"闪一下白"。
               Form 的 BackColor 早就按主题设了，但 WebView2 是独立子窗口，
               它自己的底色不受 Form 影响，必须单独设。 */
            try
            {
                if (App.THEME == "light")
                    _web.DefaultBackgroundColor = Color.FromArgb(254, 254, 255);
                else if (App.THEME == "eye")
                    _web.DefaultBackgroundColor = Color.FromArgb(255, 251, 240);
                else if (App.THEME == "glass")
                    _web.DefaultBackgroundColor = Color.Transparent;
                else
                    _web.DefaultBackgroundColor = Color.FromArgb(13, 17, 23);
            }
            catch { }

            Controls.Add(_web);

            // 原生加载遮罩：WebView2 环境初始化 + 页面加载这段"白屏期"，
            // 用一个深色面板 + 黑猫 Drawing 盖住，打开应用立即看到动画，
            // 而不是白屏。页面真正渲染出来后（NavigationCompleted）再移除。
            AddSplashOverlay();

            // WebView2 环境初始化完成后加载本地 ui.html
            _web.CoreWebView2InitializationCompleted += OnCoreReady;

            // 页面发来的消息
            _web.WebMessageReceived += OnWebMessage;

            // 页面导航完成 = 网页已经加载（含它自己的黑猫 splash），
            // 此时可安全撤掉原生遮罩，交给网页端的 splash 继续过渡。
            _web.NavigationCompleted += (s, e) =>
            {
                _navDone = true;
                FinishInvoke(RemoveSplashOverlay);
                if (SelfCheckMode) FinishInvoke(StartSelfCheck);
            };
            // 【性能优化】原来 `CreateAsync(...).Result` 同步阻塞主线程，窗口白屏。
            // 改为纯异步:主线程立刻返回显示窗口+加载遮罩,运行时就绪后再加载页面。
            // 【体积优化 2026-11-12】WebView2 用户数据目录不能放在 exe 同级目录。
            //
            // 原写法 Path.Combine(BaseDirectory, "wb2data") 会把这块数据塞进发布目录。
            // 而 WebView2 首次运行会自动往这个目录下载/写入一堆组件：
            //     WidevineCdm（Widevine 解密模块）      22 MB
            //     component_crx_cache（组件包缓存）      22 MB
            //     Subresource Filter（广告过滤规则）     13 MB
            //     GrShaderCache / ShaderCache / GPUCache  7 MB
            //     Speech Recognition（语音识别）         2.6 MB
            //     hyphen-data（断词表）/ BrowserMetrics   3 MB
            // 合计 70 MB 上下 —— 这跟工具本身无关，纯属浏览器的运行期缓存。
            // 一旦用户点过一次 exe，发布目录就从 1 MB 涨到 70 MB，
            // 拷给别人/打压缩包时全部带上了，这就是"打包 40 多 MB"的真正来源。
            //
            // 现在改为"用户级应用数据目录"，与 exe 所在位置彻底解耦：
            //     %LOCALAPPDATA%\adb_Tool\WebView2
            // 好处：
            //   1) 发布目录永远只含程序本体（exe + dll + html + ini ≈ 1.2 MB）；
            //   2) 同一台机器上多个副本共用一份缓存，不会每个目录各涨 70 MB；
            //   3) 无写权限的目录（如放在 Program Files）也不会因创建失败而起不来。
            //
            // 注意不能直接用 %LOCALAPPDATA% 环境变量（GUI 环境里可能为空/被改），
            // 用 .NET 的 SpecialFolder 让系统给出权威路径。
            string dir = ResolveWebDataDir();
            try { System.IO.Directory.CreateDirectory(dir); }
            catch { /* 建不出来就让 WebView2 自己再试一次，失败会走下面的 catch */ }
            try
            {
                System.Threading.Tasks.Task<CoreWebView2Environment> t =
                    CoreWebView2Environment.CreateAsync(null, dir);
                t.ContinueWith(done =>
                {
                    if (done.IsFaulted || done.Result == null)
                    {
                        GuiEntry.Dump("WebView2 CreateAsync 失败",
                            done.Exception == null ? new Exception("env null") : done.Exception);
                        return;
                    }
                    try { _web.EnsureCoreWebView2Async(done.Result); }
                    catch (Exception ex) { GuiEntry.Dump("WebView2 Ensure", ex); }
                }, System.Threading.Tasks.TaskScheduler.FromCurrentSynchronizationContext());
            }
            catch (Exception ex)
            {
                GuiEntry.Dump("WebView2 初始化", ex);
                MessageBox.Show(
                    "WebView2 运行时不可用。\r\n请安装 Microsoft Edge WebView2 Runtime 后重试。\r\n\r\n" + ex.Message,
                    "adb_Tool", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // 原生加载遮罩：深色底 + 居中黑猫呼吸动效（只显示黑猫，不显示文字）
        private void AddSplashOverlay()
        {
            _splashPanel = new Panel();
            _splashPanel.Dock = DockStyle.Fill;
            // A17：启动层不再是纯黑一块。底色留给 SplashPaint 画渐变换掉，
            // 这里只保证未绘制前不是白闪。
            _splashPanel.BackColor = Color.FromArgb(10, 10, 12);
            _splashPanel.Paint += SplashPaint;
            // 30fps 重绘 + 渐变背景，不双缓冲会闪
            try
            {
                System.Reflection.PropertyInfo db = typeof(Panel).GetProperty(
                    "DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (db != null) db.SetValue(_splashPanel, true, null);
            }
            catch { }
            Controls.Add(_splashPanel);          // 先加入
            _splashPanel.BringToFront();         // 再置顶（顺序不能反，否则无效）

            // 驱动呼吸动画的重绘定时器
            _splashTimer = new System.Windows.Forms.Timer();
            _splashTimer.Interval = 33;  // ~30fps
            _splashTimer.Tick += delegate
            {
                try { if (_splashPanel != null && !_splashPanel.IsDisposed) _splashPanel.Invalidate(); }
                catch { }
            };
            _splashTimer.Start();
        }

        // WebView2 就绪后内部 HWND 可能重建，遮罩可能被盖到下面，
        // 这里再次置顶，确保加载期始终显示黑猫而不是白屏。
        private void ReTopSplash()
        {
            try
            {
                if (_splashPanel != null && !_splashPanel.IsDisposed) _splashPanel.BringToFront();
            }
            catch { }
        }

        private void RemoveSplashOverlay()
        {
            try
            {
                if (_splashTimer != null) { _splashTimer.Stop(); _splashTimer.Dispose(); _splashTimer = null; }
            }
            catch { }
            try
            {
                if (_splashPanel == null) return;
                if (_splashPanel.IsDisposed) return;
                Controls.Remove(_splashPanel);
                _splashPanel.Dispose();
                _splashPanel = null;
            }
            catch { }
        }

        // 强调色 → GDI+ 颜色。表已挪到 App.AccentArgb()（与 CLI 共用一份），
        // 这里只做 int → Color 的转换，避免两处各写一张 switch 再漂移。
        private static Color AccentColor()
        {
            int v = App.AccentArgb();
            return Color.FromArgb((v >> 16) & 0xFF, (v >> 8) & 0xFF, v & 0xFF);
        }

        // 启动层：图标 + 呼吸动画 + "正在连接设备"文字
        //
        // A15 修：这一层原来画的是**旧的黑猫**，而且颜色写死 (63,185,155)。
        // 上一轮只换了网页里的 .splash，而 WebView2 初始化要 0.5~2 秒，
        // 用户看到的正是这层原生绘制 —— 所以"启动动画没换"。
        // 现在几何改成与 ui.html / ico 同源（信号双弧 + 中控屏 + >_ + 底座），
        // 颜色取 App.ACCENT，换强调色启动层一起变。
        private void SplashPaint(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            int w = _splashPanel.Width, h = _splashPanel.Height;

            // A17：背景从"纯黑"换成"高斯模糊渐变" —— 见 PaintSplashBackdrop。
            PaintSplashBackdrop(g, w, h);

            // 呼吸缩放（用时间算，不依赖 timer）
            double t = (DateTime.Now.Ticks / 100000.0) % 2000.0 / 2000.0;  // 0~1 循环 2s
            double breathe = 1.0 + 0.06 * Math.Sin(t * Math.PI * 2);
            float size = (float)(116 * breathe);
            float cx = w / 2f, cy = h / 2f - 16f;

            // 图标颜色跟随强调色（App.AccentArgb，16 色齐全；三白也各是各的白）
            DrawLogo(g, AccentColor(), cx, cy, size);

            // "正在连接设备 …" 文字提醒
            using (SolidBrush tipBrush = new SolidBrush(Color.FromArgb(140, 146, 158)))
            using (Font tipFont = new Font("Microsoft YaHei UI", 12f))
            {
                string tip = "正在连接设备 …";
                SizeF ts = g.MeasureString(tip, tipFont);
                g.DrawString(tip, tipFont, tipBrush, cx - ts.Width / 2f, cy + size / 2f + 22f);
            }
        }

        // 启动层背景：竖向深灰渐变 + 两团强调色光晕（等价于"高斯模糊后的渐变"）。
        //
        // 为什么不用真 blur：GDI+ 没有高斯模糊；把整幅截图缩到 1/16 再双线性放大回来
        // 能做出 blur，但要每帧缩放一张 1100×760 的位图，30fps 下 CPU 直接飙。
        // 这里用 PathGradientBrush 画"中心有色、边缘透明"的径向渐变 —— 视觉上就是
        // 一团被模糊掉的光，成本是一次性画一张、之后每帧贴图。
        // 缓存键 = 尺寸 + 强调色，切强调色或改窗口大小才重画。
        private Bitmap _splashBg;
        private int _splashBgKey;

        private void PaintSplashBackdrop(Graphics g, int w, int h)
        {
            if (w <= 0 || h <= 0) return;
            int key = (w * 397) ^ h ^ (AccentColor().ToArgb() * 31);
            if (_splashBg == null || _splashBgKey != key)
            {
                try
                {
                    if (_splashBg != null) { _splashBg.Dispose(); _splashBg = null; }
                    Bitmap bmp = new Bitmap(w, h);
                    using (Graphics bg = Graphics.FromImage(bmp))
                    {
                        bg.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                        // ① 底：上浅下深的竖向渐变。
                        //    A18：整体提亮一档（原来 #1A1A20→#070709 太黑，用户要"再白一点"），
                        //    同时把中段拉到 #26282E —— 渐变在视觉上才有"过渡"，不是一块死黑。
                        using (System.Drawing.Drawing2D.LinearGradientBrush lg =
                            new System.Drawing.Drawing2D.LinearGradientBrush(
                                new Rectangle(0, 0, w, h),
                                Color.FromArgb(0x3C, 0x3E, 0x45),
                                Color.FromArgb(0x12, 0x13, 0x16), 90f))
                        {
                            System.Drawing.Drawing2D.ColorBlend cb =
                                new System.Drawing.Drawing2D.ColorBlend(3);
                            cb.Colors = new Color[] {
                                Color.FromArgb(0x3C, 0x3E, 0x45),
                                Color.FromArgb(0x26, 0x28, 0x2E),
                                Color.FromArgb(0x12, 0x13, 0x16) };
                            cb.Positions = new float[] { 0f, 0.52f, 1f };
                            lg.InterpolationColors = cb;
                            bg.FillRectangle(lg, 0, 0, w, h);
                        }
                        // ② 两团强调色光晕：主光在图标正后方，副光偏左下。
                        //    A18：半径与 alpha 都加大 —— 用户要"高斯模糊再多点"，
                        //    光晕铺得越开，越像被大半径模糊过的一张底图。
                        Color a = AccentColor();
                        float m = Math.Min(w, h);
                        DrawGlow(bg, a, w * 0.50f, h * 0.42f, m * 0.78f, 84);
                        DrawGlow(bg, a, w * 0.28f, h * 0.78f, m * 0.62f, 40);
                        // ③ 中央一层极淡白雾：压住上面的彩光，做出"磨砂玻璃"而不是"彩色灯箱"
                        DrawGlow(bg, Color.White, w * 0.50f, h * 0.38f, m * 0.66f, 16);
                        // ④ 四角压暗，把注意力收到中间（比 A17 轻，别又把画面压回黑）
                        DrawGlow(bg, Color.Black, w * 0.02f, h * 0.02f, m * 0.60f, 42);
                        DrawGlow(bg, Color.Black, w * 0.98f, h * 0.98f, m * 0.60f, 42);
                    }
                    _splashBg = bmp;
                    _splashBgKey = key;
                }
                catch { }
            }
            if (_splashBg != null) g.DrawImageUnscaled(_splashBg, 0, 0);
        }

        /// <summary>画一团"中心有色、边缘全透明"的径向渐变，模拟高斯模糊的光晕。</summary>
        private static void DrawGlow(Graphics g, Color c, float cx, float cy, float r, int alpha)
        {
            if (r <= 0) return;
            using (System.Drawing.Drawing2D.GraphicsPath gp = new System.Drawing.Drawing2D.GraphicsPath())
            {
                gp.AddEllipse(cx - r, cy - r, r * 2, r * 2);
                using (System.Drawing.Drawing2D.PathGradientBrush pg =
                    new System.Drawing.Drawing2D.PathGradientBrush(gp))
                {
                    pg.CenterColor = Color.FromArgb(alpha, c);
                    pg.SurroundColors = new Color[] { Color.FromArgb(0, c) };
                    pg.FocusScales = new PointF(0.12f, 0.12f);
                    g.FillPath(pg, gp);
                }
            }
        }

        // 启动层图形 —— A18 起与 ui.html 的 #appmark-glyph **完全同源**：
        // 同一套 100×100 坐标、同样的四块（屏幕面板 / >_ / 双弧 / 底座）、同样的透明度。
        //
        // 为什么必须改：A17 把网页与 ico 换成 100 视窗的简化稿，但这个方法里还留着
        // 24 视窗的旧几何（双弧+屏幕框那一版）。结果是**原生遮罩用旧图，网页 splash
        // 用新图**，两者交接的那一帧图形轮廓会跳一下 —— 用户说的"闪一帧"里有一半是它。
        private void DrawLogo(Graphics g, Color c, float cx, float cy, float size)
        {
            float s = size / 100f;
            float ox = cx - 50f * s, oy = cy - 50f * s;

            // ① 中控屏面板：fill 16% + 1.35 描边 30%（对应 <rect x13 y32 w74 h42 rx10>）
            using (GraphicsPath scr = RoundedRect(ox + 13f * s, oy + 32f * s, 74f * s, 42f * s, 10f * s))
            {
                using (SolidBrush fb = new SolidBrush(Color.FromArgb(41, c)))
                    g.FillPath(fb, scr);
                using (Pen sp = new Pen(Color.FromArgb(77, c), Math.Max(1f, 1.35f * s)))
                    g.DrawPath(sp, scr);
            }

            // ② 终端提示符 >_（唯一的一级高光，纯色不降透明度）
            using (Pen p = new Pen(c, Math.Max(1.6f, 5.8f * s)))
            {
                p.StartCap = System.Drawing.Drawing2D.LineCap.Round;
                p.EndCap = System.Drawing.Drawing2D.LineCap.Round;
                p.LineJoin = System.Drawing.Drawing2D.LineJoin.Round;
                g.DrawLines(p, new PointF[] {
                    new PointF(ox + 33f * s, oy + 46f * s),
                    new PointF(ox + 44f * s, oy + 53f * s),
                    new PointF(ox + 33f * s, oy + 60f * s)
                });
                g.DrawLines(p, new PointF[] {
                    new PointF(ox + 56f * s, oy + 60f * s),
                    new PointF(ox + 67f * s, oy + 60f * s)
                });
            }

            // ③ 信号双弧（圆心 50,27，半径 9 / 16，只画上半圆，透明度 55%）
            using (Pen ap = new Pen(Color.FromArgb(140, c), Math.Max(1f, 3f * s)))
            {
                ap.StartCap = System.Drawing.Drawing2D.LineCap.Round;
                ap.EndCap = System.Drawing.Drawing2D.LineCap.Round;
                g.DrawArc(ap, ox + 41f * s, oy + 18f * s, 18f * s, 18f * s, 180f, 180f);
                g.DrawArc(ap, ox + 34f * s, oy + 11f * s, 32f * s, 32f * s, 180f, 180f);
            }

            // ④ 中控台底座（34% 白）
            using (GraphicsPath led = RoundedRect(ox + 30f * s, oy + 79f * s, 40f * s, 4.5f * s, 2.25f * s))
            using (SolidBrush lb = new SolidBrush(Color.FromArgb(87, c)))
                g.FillPath(lb, led);
        }

        // 圆角矩形 path（GDI+ 无内置 RoundedRect，用 AddArc 拼）
        private GraphicsPath RoundedRect(float x, float y, float w, float h, float r)
        {
            GraphicsPath gp = new GraphicsPath();
            if (r <= 0) { gp.AddRectangle(new RectangleF(x, y, w, h)); return gp; }
            float d = r * 2;
            gp.AddArc(x, y, d, d, 180, 90);
            gp.AddArc(x + w - d, y, d, d, 270, 90);
            gp.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            gp.AddArc(x, y + h - d, d, d, 90, 90);
            gp.CloseFigure();
            return gp;
        }

        // 从 ini 的 prefs（base64 JSON）里解析字号并换算成 ZoomFactor。
        // 映射必须与页面 ui.html 里的 SIZES 一致，否则启动帧和页面自报值会打架。
        private static double PrefsZoom(string b64)
        {
            try
            {
                if (string.IsNullOrEmpty(b64)) return 1.00;
                string json = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                var m = System.Text.RegularExpressions.Regex.Match(
                    json, "\"size\"\\s*:\\s*\"([a-z]+)\"");
                if (!m.Success) return 1.00;
                switch (m.Groups[1].Value)
                {
                    case "xs": return 0.50;
                    case "s":  return 0.80;
                    case "m":  return 1.00;
                    case "l":  return 1.20;
                    case "xl": return 1.50;
                    default:   return 1.00;
                }
            }
            catch { return 1.00; }
        }

        private void OnCoreReady(object sender, CoreWebView2InitializationCompletedEventArgs e)
        {
            if (e.IsSuccess)
            {
                try
                {
                    _web.CoreWebView2.Settings.IsZoomControlEnabled = false;

                    /* ★ 2026-11-23（第 22 批）：**修 Dock 点击唤起闪烁**。
                       现象：从任务栏/ Dock 唤起窗口时，界面先按 100% 画一帧，
                             紧接着跳到用户设的字号（如 120%），看起来"闪一下"。
                       根因：ZoomFactor 从来没在启动时设过 —— 一直是 WebView2 默认 1.0，
                             等页面加载完发出 uizoom 消息才改，此时首帧已经画完。
                             （和上面"蓝图标"是同一类问题：用户偏好在页面自报之前没生效。）
                       修法：在 Navigate 之前就从 ini 的 prefs 解析出字号并把 ZoomFactor 定好，
                             页面第一帧就是正确尺寸，不存在后续跳变。 */
                    try
                    {
                        // 2026-11-23：缩放只认 prefs，且限制在合理区间。
                        // 实测若 ZoomFactor 变成 2~3，1100px 窗口只剩几百 CSS px，
                        // 视觉上就是"左边一列导航 + 右边一条黑"（用户反复报的现象）。
                        double z0 = PrefsZoom(App.PREFS);
                        if (z0 < 0.6) z0 = 1.0;
                        if (z0 > 1.6) z0 = 1.6;
                        _web.ZoomFactor = z0;
                    }
                    catch { }

                    // A18/A21：启动"最后一帧蓝色 icon"的根因与彻底修复。
                    //
                    // 根因：ui.html 里 <html data-theme="dark" data-accent="blue"> 是写死的。
                    // 启动层(#splash)图标的颜色 = currentColor = var(--accent)，
                    // 而 --accent 由 data-accent 决定。在用户保存的强调色（如 glasswhite）
                    // 被回填之前，data-accent 还是写死的 blue → 图标本体 + 外圈光晕
                    // 全部是蓝色。之前的修法只在 DocumentCreated 时用 JS 改 data-accent，
                    // 但那个脚本的执行时机晚于浏览器对 <html> 初始属性的首帧样式计算，
                    // 于是"启动动画最后一帧"仍能看到蓝色 —— 用户连报多轮都没根治。
                    //
                    // 彻底修复：不依赖任何 JS 时序，在 Navigate 之前直接把 ui.html 源文件里
                    // 写死的 data-accent / data-theme **字符串替换**成用户保存的真实值，
                    // 写到一个临时副本再加载。这样 HTML 源本身的第一帧就是正确强调色，
                    // 无论脚本何时执行都不会再有蓝帧。保留 DocumentCreated 脚本作为双保险
                    // （防止替换失败时仍回退默认蓝）。
                    string acc = App.NormalizeAccent(App.ACCENT);
                    string thm = App.THEME;
                    if (thm != "light" && thm != "eye") thm = "dark";

                    string uiPathForLoad = _uiPath;
                    // UI 测试模式（ProbeJs 非空）不许宿主改写页面的 data-theme /
                    // data-accent —— 否则测的不是"页面自己切过去的样子"。
                    if (ProbeJs == null)
                    try
                    {
                        string html = System.IO.File.ReadAllText(_uiPath, System.Text.Encoding.UTF8);
                        // 只替换 <html> 标签开头的两个属性值；用正则兜住属性顺序/引号差异。
                        string replaced = System.Text.RegularExpressions.Regex.Replace(
                            html,
                            "(<html[^>]*?data-theme=\")([^\"]*)(\")",
                            "$1" + thm + "$3",
                            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        replaced = System.Text.RegularExpressions.Regex.Replace(
                            replaced,
                            "(<html[^>]*?data-accent=\")([^\"]*)(\")",
                            "$1" + acc + "$3",
                            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                        /* ★ 2026-11-23（第 26 批）：**HEX 强调色必须在首帧就注入 CSS 变量**。
                           根因：启动过渡动画(.splash)的光晕用 var(--accent-soft)，
                                而 --accent 系列是由 [data-theme][data-accent="预设名"] 规则提供的。
                                自定义 HEX 时 data-accent 被写成 "#B28F98"，
                                **没有对应规则** → 变量仍是默认蓝 → 启动动画一片蓝，
                                跟用户选的强调色完全无关。
                           修法：HEX 时在 </head> 前插一段 :root 变量，
                                让首帧（含原生遮罩撤掉前的那一瞬）就是正确颜色。 */
                        if (acc.Length == 7 && acc[0] == '#')
                        {
                            int r = Convert.ToInt32(acc.Substring(1, 2), 16);
                            int g = Convert.ToInt32(acc.Substring(3, 2), 16);
                            int b = Convert.ToInt32(acc.Substring(5, 2), 16);
                            double lum = (0.299 * r + 0.587 * g + 0.114 * b) / 255.0;
                            string onAcc = lum > 0.62 ? "#1d1d1f" : "#ffffff";
                            /* 特异性必须**高于**主题色板：
                                 主题是  [data-theme="dark"][data-accent="blue"]  → (0,2,0)
                                 我们写 :root[data-theme="dark"][data-accent]      → (0,2,1) 赢
                               不能只用 :root{(0,1,0)} —— 会被主题色板直接盖掉，
                               那等于没注入（这正是第一次没生效的第二个原因）。
                               也不能加 !important —— 那会压死页面自己的 inline 覆盖，
                               用户后续拖滑块就不生效了。 */
                            string vars =
                                "<style id=\"custom-accent-firstframe\">"
                                + ":root[data-theme=\"" + thm + "\"][data-accent]{"
                                + "--accent:" + acc + ";"
                                + "--accent-soft:rgba(" + r + "," + g + "," + b + ",0.16);"
                                + "--on-accent:" + onAcc + ";"
                                + "}</style>";
                            /* ★ 这里必须用 <body 做锚点：本项目 ui.html **没有 </head>**
                               （结束标签被省略，浏览器容错），原来按 </head> 注入
                               根本不会命中 —— 这就是"注入了但没生效"的原因。 */
                            replaced = System.Text.RegularExpressions.Regex.Replace(
                                replaced, "(<body)", vars + "$1", 
                                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                            App.Trace("accent: HEX 首帧变量已注入 " + acc);
                        }
                        if (replaced != html)
                        {
                            /* ★ 2026-11-29：文件名必须**稳定**（原来带 Process.Id）。
                               原因：页面是 file:// 加载的，路径一变，页面 origin 就跟着变，
                               localStorage 里的东西（文本阅读会话 / 诊断折叠状态 / H5 书签）
                               下次启动就读不到了 —— 用户反馈"关掉再开，打开的文本就没了"。
                               改成固定名后，配置文件只影响内容、不再影响 origin。
                               缓存由 Navigate 的 ?v=<文件时间> 参数解决，不依赖文件名。 */
                            string tmp = System.IO.Path.Combine(
                                System.IO.Path.GetTempPath(), "adb_Tool_ui.html");
                            System.Text.UTF8Encoding enc8 = new System.Text.UTF8Encoding(false);
                            try
                            {
                                // 先写 .tmp 再替换：避免"另一个实例正好读到半截文件"
                                string tmpW = tmp + ".tmp";
                                System.IO.File.WriteAllText(tmpW, replaced, enc8);
                                if (System.IO.File.Exists(tmp))
                                {
                                    try { System.IO.File.Replace(tmpW, tmp, null); }
                                    catch
                                    {
                                        System.IO.File.Copy(tmpW, tmp, true);
                                        try { System.IO.File.Delete(tmpW); } catch { }
                                    }
                                }
                                else System.IO.File.Move(tmpW, tmp);
                            }
                            catch { System.IO.File.WriteAllText(tmp, replaced, enc8); }
                            uiPathForLoad = tmp;
                            App.Trace("accent: 已把 ui.html 默认 data-accent 替换为 " + acc
                                      + "（临时副本 " + tmp + "）");
                        }
                    }
                    catch (Exception exx) { App.Trace("accent: 替换 ui.html 默认值失败 " + exx.Message); }

                    // 双保险：DocumentCreated 时再同步改一次（若上面替换没生效，仍有这一层兜底）
                    /* 2026-11-23（第 26 批）：双保险脚本里也要处理 HEX ——
                       只设 data-accent 对自定义色无效（没有对应 CSS 规则），
                       必须同时把 --accent 系列写到行内。 */
                    if (ProbeJs == null)
                    {
                        string jsAcc = "d.setAttribute('data-accent','" + acc + "');";
                        if (acc.Length == 7 && acc[0] == '#')
                        {
                            int r2 = Convert.ToInt32(acc.Substring(1, 2), 16);
                            int g2 = Convert.ToInt32(acc.Substring(3, 2), 16);
                            int b2 = Convert.ToInt32(acc.Substring(5, 2), 16);
                            double lum2 = (0.299 * r2 + 0.587 * g2 + 0.114 * b2) / 255.0;
                            string onAcc2 = lum2 > 0.62 ? "#1d1d1f" : "#ffffff";
                            jsAcc = "d.setAttribute('data-accent','custom');"
                                  + "d.style.setProperty('--accent','" + acc + "');"
                                  + "d.style.setProperty('--accent-soft','rgba(" + r2 + "," + g2 + "," + b2 + ",0.16)');"
                                  + "d.style.setProperty('--on-accent','" + onAcc2 + "');";
                        }
                        _web.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                            "(function(){ var d=document.documentElement; " +
                            "d.setAttribute('data-theme','" + thm + "'); " + jsAcc + " })();");
                    }

                    // 2026-11-23：布局自检。用户反馈"只有左边一条，右侧全黑"，
                    // 但窗口/屏幕/导航宽度从代码上看都对不上，需要真实数值定位。
                    // 启动 2.5 秒后把关键盒模型与缩放写进日志（%TEMP%\adb_tool_*.log）。
                    try
                    {
                        var tmr = new System.Windows.Forms.Timer();
                        tmr.Interval = 2500;
                        tmr.Tick += delegate(object s2, EventArgs e2)
                        {
                            tmr.Stop(); tmr.Dispose();
                            try
                            {
                                _web.CoreWebView2.ExecuteScriptAsync(
                                    "(function(){var q=function(x){var el=document.querySelector(x);" +
                                    "if(!el)return x+'=null';var r=el.getBoundingClientRect();" +
                                    "return x+'='+Math.round(r.width)+'x'+Math.round(r.height)+'@'+Math.round(r.left)+','+Math.round(r.top);};" +
                                    "return [q('.quick-wrap'),q('.quick-nav'),q('.quick-body'),q('.quick-grid')," +
                                    "'vw='+innerWidth+'x'+innerHeight," +
                                    "'zoom='+(document.body.style.zoom||'-')," +
                                    "'dpr='+devicePixelRatio].join(' | ');})()")
                                .ContinueWith(t =>
                                {
                                    try
                                    {
                                        string v = t.Result ?? "";
                                        GuiEntry.Dump("UI 布局自检", new Exception(v));
                                    }
                                    catch { }
                                });
                            }
                            catch { }
                        };
                        tmr.Start();
                    }
                    catch { }

                    // 防止 WebView2 缓存旧版 ui.html：file:// 内容改动后
                    // 不刷新会一直显示上一次的界面（用户看到蓝色图标就是缓存）。
                    // 用时间戳 query 让每次加载都走新 URL。
                    string url = new Uri(uiPathForLoad).AbsoluteUri;
                    url += "?v=" + System.IO.File.GetLastWriteTimeUtc(uiPathForLoad).Ticks;
                    _web.CoreWebView2.Navigate(url);

                    // WebView2 内部 HWND 重建后，把原生遮罩重新置顶，
                    // 避免加载期被 WebView2 的白色默认底盖住（问题1）。
                    ReTopSplash();
                }
                catch (Exception ex) { GuiEntry.Dump("加载 ui.html", ex); }
            }
            else
            {
                GuiEntry.Dump("CoreWebView2 初始化失败", e.InitializationException);
            }
        }

        // ---------------- Console → 页面 ----------------

        private void InstallSink()
        {
            _sink = new GuiSink();
            Console.SetOut(_sink);
            Console.SetError(_sink);
            App.GUI_COLOR_HOOK = delegate(ConsoleColor c) { _sink.SyncColor(c); };
            // 流式输出在线程池线程上回调，CUR_SLOT 在那里恒为 0；
            // AdbCallStream 通过这个旁路把"这一行属于哪个槽"带过来。
            App.GUI_SLOT_HOOK = delegate(int slot) { GuiSink.SlotHint = slot; };
            // 后台能力（设备监听/自动重连）的轨迹写进 gui_trace.log：
            // 这类问题没法靠界面复现，只能靠日志定位。
            App.TRACE_HOOK = delegate(string m) { GuiEntry.Trace(m); };
            // 2026-11-15 闪退修复：标记 GUI 模式，CLI 的 q/quit/exit 分支据此
            // 拒绝 Environment.Exit（否则命令框敲 q = 整个窗口无提示消失）。
            App.GUI_MODE = true;

            _tick = new System.Windows.Forms.Timer();
            _tick.Interval = 50;
            _tick.Tick += delegate { PumpOutput(); };
            _tick.Start();

            // 空闲时定时器会降到 250ms（见 PumpOutput），这里在"有新行"的瞬间
            // 把它拉回 33ms —— 否则空闲后敲一条命令，第一行输出最多要等 250ms。
            _sink.OnFirstLine = delegate { WakePump(); };
        }

        // 队列由空变非空：把轮询提速（跨线程，必须回 UI 线程改 Timer）
        private void WakePump()
        {
            try
            {
                FinishInvoke(delegate
                {
                    // 窗口关闭时 Timer 可能已 Dispose，取 Interval 会抛，
                    // 这里必须自己兜住 —— 异常跑在 UI 线程上会直接崩程序。
                    try
                    {
                        if (_tick != null && _tick.Interval != 33) _tick.Interval = 33;
                    }
                    catch { }
                });
            }
            catch { }
        }

        private void PumpOutput()
        {
            // WinForms Timer 回调跑在 UI 线程上，这里任何一个异常都会直接崩程序。
            // 整个泵血逻辑都要兜住 —— 崩了宁可这一帧丢掉，下一 tick 接着来。
            try
            {
            if (_sink == null || _web == null) return;
            GuiSink s = _sink;

            long t0 = Stopwatch.GetTimestamp();
            List<GuiLine> batch = new List<GuiLine>(256);
            // 一次取一批：批量 JSON 后，200 条消息变成 1 条，
            // 200 次 JS 回调变成 1 次，200 次滚动变成 1 次。
            int n = s.DrainTo(batch, 500);
            int dropped = s.TakeDropped();

            if (n > 0 || dropped > 0) PushLines(batch, dropped);

            // 自适应节奏：有积压就快，空闲就慢（减少无意义的唤醒）。
            int interval = 50;
            if (n == 0 && dropped == 0) interval = 250;
            else if (s.Pending > 0) interval = 33;
            if (_tick.Interval != interval) _tick.Interval = interval;

            PerfSample(n, s.Pending, (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency);
            }
            catch (Exception ex) { GuiEntry.Dump("PumpOutput", ex); }
        }

        // 批量推一帧输出。items 里每条仍带 level/src/slot，
        // 页面按 src 分流（日志区 / 反馈区），语义与单行消息完全一致。
        private void PushLines(List<GuiLine> batch, int dropped)
        {
            try
            {
                StringBuilder sb = new StringBuilder(4096 + batch.Count * 64);
                sb.Append("{\"kind\":\"lines\",\"items\":[");
                bool firstItem = true;

                if (dropped > 0)
                {
                    sb.Append("{\"level\":3,\"src\":0,\"slot\":0,\"text\":")
                      .Append(Json("（输出过多，已丢弃最早的 " + dropped + " 行）"))
                      .Append('}');
                    firstItem = false;
                }

                for (int i = 0; i < batch.Count; i++)
                {
                    GuiLine l = batch[i];
                    if (!firstItem) sb.Append(',');
                    firstItem = false;
                    int slot = l.Slot;
                    if (slot < 0 || slot >= MAX_SLOT) slot = 0;
                    sb.Append("{\"level\":").Append(l.Level)
                      .Append(",\"src\":").Append(_cmdSource[slot])
                      .Append(",\"slot\":").Append(slot)
                      .Append(",\"text\":").Append(Json(l.Text))
                      .Append('}');
                }
                sb.Append("]}");
                PushOnUi(sb.ToString());
            }
            catch { }
        }

        // ---------------- 性能埋点 ----------------
        // 每 5 秒往 logs/gui_perf.log 落一行，便于对比优化前后：
        //   lines/s 吞吐、batch 最大批、q 队列深度、tick 单次耗时
        private long _perfLines = 0, _perfBatches = 0, _perfMaxBatch = 0, _perfLastWrite = 0;
        private double _perfTickMs = 0, _perfMaxTickMs = 0;

        private void PerfSample(int n, int qdepth, double tickMs)
        {
            if (n > 0)
            {
                _perfLines += n;
                _perfBatches++;
                if (n > _perfMaxBatch) _perfMaxBatch = n;
                _perfTickMs += tickMs;
                if (tickMs > _perfMaxTickMs) _perfMaxTickMs = tickMs;
            }
            long now = DateTime.Now.Ticks;
            if (_perfLastWrite == 0) { _perfLastWrite = now; return; }
            if (now - _perfLastWrite < 5 * TimeSpan.TicksPerSecond) return;
            if (_perfBatches == 0) { _perfLastWrite = now; return; }

            double secs = (now - _perfLastWrite) / (double)TimeSpan.TicksPerSecond;
            string line = "t=" + DateTime.Now.ToString("HH:mm:ss")
                + " lines/s=" + (long)(_perfLines / secs)
                + " batches=" + _perfBatches
                + " maxBatch=" + _perfMaxBatch
                + " q=" + qdepth
                + " tickAvg=" + (_perfTickMs / _perfBatches).ToString("0.00") + "ms"
                + " tickMax=" + _perfMaxTickMs.ToString("0.00") + "ms";

            _perfLines = 0; _perfBatches = 0; _perfMaxBatch = 0;
            _perfTickMs = 0; _perfMaxTickMs = 0; _perfLastWrite = now;

            try
            {
                string dir = GuiEntry.LogDir();
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                    File.AppendAllText(Path.Combine(dir, "gui_perf.log"), line + Environment.NewLine);
                }
            }
            catch { }
        }

        // ---------------- 页面 → 命令 ----------------

        private void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            // 拖拽文件：页面用 postMessageWithAdditionalObjects 把 File 对象传过来，
            // AdditionalObjects 里会有 CoreWebView2File。这是唯一使用
            // AdditionalObjects 的场景，直接优先处理，不依赖 JSON kind 解析
            // （postMessageWithAdditionalObjects 的 message 序列化格式不稳定）。
            if (e.AdditionalObjects != null && e.AdditionalObjects.Count > 0)
            {
                HandleFileDrop(e);
                return;
            }

            string json = null;
            try { json = e.WebMessageAsJson; }
            catch { try { json = e.TryGetWebMessageAsString(); } catch { } }

            if (string.IsNullOrEmpty(json)) return;

            string kind = GetField(json, "kind");
            switch (kind)
            {
                case "ready":
                    // 页面加载完成后请求状态：修复"设备号不显示"的竞态。
                    // 之前 PushStatus 只在 BootDevice 完成时推一次，而那一刻
                    // 页面可能还没就绪，消息被静默丢弃 -> 输入框 > 后永远空着。
                    PushStatus(App.DEVN > 0, 0, null);
                    // 同时把 cmds.ini 里的自定义命令推给页面（ui.html 不再硬编码）
                    PushCommands();
                    // APK 管理的应用列表（用户录入的名称 + 包名）
                    PushApkApps();
                    // 2026-11-30（用户要求 #7）：设置里的"路径"三项
                    PushPathInfo();
                    // 日志自动清理：每次启动跑一次（跨天开着不关的情况由 pathset 时的清理兜）
                    CleanOldLogsOnce();
                    break;

                case "cmd":
                    string txt = GetField(json, "data");
                    if (!string.IsNullOrEmpty(txt))
                    {
                        int src = 0;
                        string sraw = GetField(json, "src");
                        int.TryParse(sraw, out src);
                        // 需求1：槽位（哪个输入框）。默认 0，+号加出来的输入框带 slot。
                        int slot = 0;
                        string slraw = GetField(json, "slot");
                        int.TryParse(slraw, out slot);
                        SubmitCmd(txt, src, slot);
                    }
                    break;

                case "quick":
                    // 快捷指令页点击卡片触发：结果走反馈窗口（source=1），固定槽位 0
                    string qtxt = GetField(json, "data");
                    if (!string.IsNullOrEmpty(qtxt)) SubmitCmd(qtxt, 1, 0);
                    break;

                // ====================================================================
                // 2026-11-22（第 15 批）：补 case "run"
                // --------------------------------------------------------------------
                // ★ 这是个**大范围失效**的修复，不是新增功能。
                //
                // 页面里有 12 处用 post('run', cmd, src) 发后台命令，但本 switch
                // 只有 cmd / quick 两个分支，kind='run' 匹配不到 → 直接走到 switch
                // 末尾被静默丢弃，命令**从未下发**。
                //
                // 受影响的（全都不工作）：
                //   诊断页连通性      src=20
                //   Fastbot 运行      src=13      ← 点"开始"没反应
                //   Fastbot 白名单扫描 src=15
                //   Fastbot 部署前检查 src=10
                //   查设备 ABI        src=11
                //   读 crash-dump.log src=14
                //   APK 列表          src=4 / 8
                //   环境探测          src=5
                //   文件 push         src=9
                //   APK 操作          src=4
                //   logcat crash      src=6
                //   其他              src=7
                //
                // 为什么一直没被发现：几个入口有兜底路径掩盖了它
                //   · APK 列表：case "ready" 时 C# 主动 PushApkApps() 推了一份
                //   · Fastbot 部署：走 case "fbdeploy"（C# 实现），不是 run
                //   · Fastbot 运行：走 run，**这条一直是坏的**
                //
                // 语义与 case "cmd" 完全一致，区别只是 src 由页面指定
                // （决定输出路由到哪个收集器，而不是显示到终端）。
                // ====================================================================
                case "run":
                    {
                        string rtxt = GetField(json, "data");
                        if (!string.IsNullOrEmpty(rtxt))
                        {
                            int rsrc = 0;
                            string rsraw = GetField(json, "src");
                            int.TryParse(rsraw, out rsrc);
                            int rslot = 0;
                            string rlraw = GetField(json, "slot");
                            int.TryParse(rlraw, out rslot);
                            SubmitCmd(rtxt, rsrc, rslot);
                        }
                    }
                    break;

                /* 2026-11-25：导出路径的前端接口（供卡片弹窗读写）
                   act=set  → data=指令id，path=路径（空=恢复默认）
                   act=list → 返回所有已设置项 */
                /* 2026-11-25：选目录（导出路径的"浏览…"）。FolderBrowserDialog 必须在
                   STA 线程，这里单开一个 STA 线程弹窗，选完把路径回推给页面。 */
                /* 2026-11-30（用户要求 #7）：设置项「导出根目录 / adb 路径 / 日志清理」。
                   pathget   → 回一条 pathinfo
                   pathset   → JSON 里出现哪个字段就改哪个（root / keep / adb），写 ini 并即时生效
                   pickadb   → 弹文件框选 adb.exe，回 adbfile
                   logclean  → 按当前保留天数立刻清一次
                   openfolder→ 打开导出根目录（资源管理器） */
                case "pathget":
                    PushPathInfo();
                    break;

                case "pathset":
                    {
                        bool touched = false;
                        string msg = "";
                        if (json.IndexOf("\"root\"", StringComparison.Ordinal) >= 0)
                        {
                            string r = (GetField(json, "root") ?? "").Trim();
                            if (r.Length == 0 || Directory.Exists(r))
                            {
                                App.EXPORT_ROOT = r;
                                SaveIniKey("exportroot", r);
                                touched = true;
                                msg = r.Length == 0 ? "已恢复默认导出目录" : "导出根目录已设为 " + r;
                            }
                            else { msg = "目录不存在：" + r; }
                        }
                        if (json.IndexOf("\"keep\"", StringComparison.Ordinal) >= 0)
                        {
                            int k;
                            if (int.TryParse(GetField(json, "keep"), out k) && k >= 0 && k <= 3650)
                            {
                                App.LOG_KEEP_DAYS = k;
                                SaveIniKey("logkeep", k.ToString());
                                touched = true;
                            }
                        }
                        if (json.IndexOf("\"adb\"", StringComparison.Ordinal) >= 0)
                        {
                            string a = (GetField(json, "adb") ?? "").Trim();
                            if (a.Length == 0)
                            {
                                App.ADB = "adb"; App.ADB_SOURCE = "系统 PATH";
                                SaveIniKey("adb", "");
                                touched = true; msg = "已恢复为自动查找 adb";
                            }
                            else if (File.Exists(a))
                            {
                                App.ADB = a; App.ADB_SOURCE = "设置指定";
                                SaveIniKey("adb", a);
                                touched = true; msg = "adb 已切换到 " + a;
                            }
                            else msg = "找不到 adb.exe：" + a;
                        }
                        PushPathInfo();
                        PushOnUi("{\"kind\":\"toast\",\"ok\":" + (touched ? "true" : "false")
                                 + ",\"text\":" + Json(msg.Length > 0 ? msg : "没有变化") + "}");
                    }
                    break;

                case "pickadb":
                    {
                        Thread thAdb = new Thread(new ThreadStart(delegate()
                        {
                            string picked = "";
                            try
                            {
                                using (var dlg = new System.Windows.Forms.OpenFileDialog())
                                {
                                    dlg.Title = "选择 adb.exe（留空取消）";
                                    dlg.Filter = "adb (adb.exe)|adb.exe|所有文件 (*.*)|*.*";
                                    dlg.CheckFileExists = true;
                                    if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                                        picked = dlg.FileName;
                                }
                            }
                            catch (Exception ex) { GuiEntry.Dump("pickadb", ex); }
                            if (!string.IsNullOrEmpty(picked))
                                PushOnUi("{\"kind\":\"adbfile\",\"data\":" + Json(picked) + "}");
                        }));
                        thAdb.SetApartmentState(ApartmentState.STA);
                        thAdb.IsBackground = true;
                        thAdb.Start();
                    }
                    break;

                case "logclean":
                    {
                        int n = CleanOldLogs(App.LOG_KEEP_DAYS);
                        PushOnUi("{\"kind\":\"toast\",\"ok\":true,\"text\":"
                                 + Json(App.LOG_KEEP_DAYS <= 0
                                        ? "已关闭自动清理（保留天数设为 0）"
                                        : "已清理 " + n + " 个超过 " + App.LOG_KEEP_DAYS + " 天的目录") + "}");
                    }
                    break;

                case "openfolder":
                    {
                        try
                        {
                            string root = App.EXPORT_ROOT;
                            if (string.IsNullOrEmpty(root))
                                root = System.IO.Path.Combine(
                                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "logcat");
                            Directory.CreateDirectory(root);
                            System.Diagnostics.Process.Start("explorer.exe", "\"" + root + "\"");
                        }
                        catch (Exception ex) { GuiEntry.Dump("openfolder", ex); }
                    }
                    break;

                case "pickdir":
                    {
                        try
                        {
                            string init = GetField(json, "path");
                            Thread thPick = new Thread(new ThreadStart(delegate()
                            {
                                string picked = "";
                                try
                                {
                                    using (var dlg = new System.Windows.Forms.FolderBrowserDialog())
                                    {
                                        dlg.Description = "选择导出目录";
                                        dlg.ShowNewFolderButton = true;
                                        if (!string.IsNullOrEmpty(init) && System.IO.Directory.Exists(init))
                                            dlg.SelectedPath = init;
                                        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                                            picked = dlg.SelectedPath;
                                    }
                                }
                                catch (Exception ex) { GuiEntry.Dump("pickdir", ex); }
                                if (!string.IsNullOrEmpty(picked))
                                    PushOnUi("{\"kind\":\"outpathdir\",\"data\":" + Json(picked) + "}");
                            }));
                            thPick.SetApartmentState(ApartmentState.STA);
                            thPick.IsBackground = true;
                            thPick.Start();
                        }
                        catch (Exception ex) { GuiEntry.Dump("pickdir-start", ex); }
                    }
                    break;

                case "outpath":
                    {
                        try
                        {
                            string act2 = GetField(json, "act");
                            string id2 = GetField(json, "id");
                            string path2 = GetField(json, "path");
                            if (act2 == "del")
                            {
                                // 2026-11-26：一键删除该指令的自定义路径，回到默认目录
                                App.SetExportPath((id2 ?? "").Trim().ToLowerInvariant(), "");
                                PushOnUi("{\"kind\":\"toast\",\"ok\":true,\"text\":\"已恢复默认路径\"}");
                            }
                            else if (act2 == "set")
                            {
                                bool okSet = App.SetExportPath((id2 ?? "").Trim().ToLowerInvariant(), (path2 ?? "").Trim());
                                PushOnUi(okSet
                                    ? "{\"kind\":\"toast\",\"ok\":true,\"text\":\"导出路径已保存\"}"
                                    : "{\"kind\":\"toast\",\"ok\":false,\"text\":\"路径不合法，已拒绝\"}");
                            }
                            else
                            {
                                string all = App.ExportPathsJson();
                                PushOnUi("{\"kind\":\"outpathlist\",\"data\":" + Json(all) + "}");
                            }
                        }
                        catch (Exception ex) { GuiEntry.Dump("outpath", ex); }
                    }
                    break;

                case "stop":
                    int stopSlot = 0;
                    string ssraw = GetField(json, "slot");
                    int.TryParse(ssraw, out stopSlot);
                    StopWorker(stopSlot);
                    // 2026-11-25：还要杀**设备侧**的长驻进程。
                    // 只杀 PC 端 adb 客户端的话，设备上的 monkey/logcat -f 会继续跑
                    // （昨天就是"界面显示已停止，车机上 monkey 又跑了 13 小时"）。
                    try { KillDeviceSidePersistent(); } catch { }
                    break;

                /* 2026-11-27（终端第 4 批）：Tab 路径补全。
                   前端把"目录部分 + 前缀"发上来，这里 ls 一次回候选。 */
                case "tabpath":
                    RunTabPath(GetField(json, "dir"), GetField(json, "prefix"));
                    break;

                case "copy":
                    string c = GetField(json, "data");
                    if (!string.IsNullOrEmpty(c))
                    {
                        try { Clipboard.SetText(c); } catch { }
                    }
                    break;

                case "theme":
                    // 页面切主题：同步系统标题栏深浅（只有 dark 用深色标题栏，
                    // light / eye 都是浅底，标题栏必须跟着变浅）。
                    string th = GetField(json, "data");
                    /* 2026-11-27：glass（玻璃·柔白）作为第四档，标题栏按浅色处理 */
                    bool thLight = (th == "light" || th == "eye" || th == "glass");
                    App.THEME = thLight ? th : "dark";
                    SetTitleBarDark(App.THEME == "dark");
                    ApplyChromeColor();   // A13：圆角四角露出的底色也要跟着换
                    // UI 测试模式（ProbeJs 非空）禁止落盘：测试页会来回切主题，
                    // 写进 ini 就把受版本控制的模板改脏了（实测污染过 adb_log_gui 那份）。
                    if (ProbeJs == null) SaveThemePreference(App.THEME);
                    break;

                // ---------------- 自定义 ADB 指令（2026-11-15）----------------
                // 数据是不透明 base64 blob，C# 只存取不解析；执行仍复用 case "quick"
                // 的 SubmitCmd 链路，因此命令的原生输出 / 失败提示会照常回到输出框。
                case "customlist":
                    try
                    {
                        PushOnUi(
                            "{\"kind\":\"customcmds\",\"data\":"
                            + Json(AdbLogExport.CustomStore.Load()) + "}");
                    }
                    catch { }
                    break;

                case "customsave":
                    AdbLogExport.CustomStore.Save(GetField(json, "data"));
                    break;

                case "accent":
                    // 2026-11-15：强调色与明暗主题分开持久化，不动标题栏。
                    // A17：白名单统一走 App.NormalizeAccent（唯一一份）。
                    // 原来这里自带一张 9 色旧表，16 色扩完只改了 Program.cs，
                    // 于是 cyan/teal/graphite/三白 保存时全被改写成 blue ——
                    // 用户看到的就是"强调色设置后重启回默认"。
                    App.ACCENT = App.NormalizeAccent(GetField(json, "data"));
                    if (ProbeJs == null) SaveAccentPreference(App.ACCENT);   // 同上：测试模式不落盘
                    break;

                // ---------------- 自绘标题栏 / 设置（2026-11-15） ----------------
                case "windrag":
                    try
                    {
                        if (WindowState == FormWindowState.Maximized)
                        {
                            // 最大化时拖动 = 先还原到原尺寸的一半，再跟着鼠标走
                            // （和 Windows 原生标题栏的手感一致）
                            Point cp = PointToClient(Cursor.Position);
                            double rx = (double)cp.X / Math.Max(1, ClientSize.Width);
                            WindowState = FormWindowState.Normal;
                            Location = new Point(
                                (int)(Cursor.Position.X - Width * rx),
                                Math.Max(0, Cursor.Position.Y - 16));
                        }
                        ReleaseCapture();
                        SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
                    }
                    catch (Exception ex) { GuiEntry.Dump("windrag", ex); }
                    break;

                case "winresize2":
                    // 页面在四边/四角放了 5px 透明热区，按下后自己算位移，
                    // 把「方向 + 相对按下点的总位移」发过来，这里只负责套到窗口矩形上。
                    // 不用 NC 拖拽的原因见 _v12.js：无 WS_THICKFRAME 时系统不认。
                    try
                    {
                        string rdir = GetField(json, "dir");
                        int rdx = GetInt(json, "dx");
                        int rdy = GetInt(json, "dy");
                        if (GetField(json, "reset") == "1" || !_rzActive)
                        {
                            _rzRect = Bounds;
                            _rzDir = rdir;
                            _rzActive = true;
                        }
                        Rectangle r = _rzRect;
                        int minW = MinimumSize.Width, minH = MinimumSize.Height;

                        if (_rzDir == "n" || _rzDir == "s" || _rzDir == "nw"
                            || _rzDir == "ne" || _rzDir == "sw" || _rzDir == "se")
                        {
                            if (_rzDir == "n" || _rzDir == "nw" || _rzDir == "ne")
                            {
                                int ny = r.Y + rdy;
                                int nh = r.Bottom - ny;
                                if (nh >= minH) { r.Y = ny; r.Height = nh; }
                            }
                            else
                            {
                                int nh = _rzRect.Height + rdy;
                                if (nh >= minH) r.Height = nh;
                            }
                        }
                        if (_rzDir == "w" || _rzDir == "e" || _rzDir == "nw"
                            || _rzDir == "ne" || _rzDir == "sw" || _rzDir == "se")
                        {
                            if (_rzDir == "w" || _rzDir == "nw" || _rzDir == "sw")
                            {
                                int nx = r.X + rdx;
                                int nw = r.Right - nx;
                                if (nw >= minW) { r.X = nx; r.Width = nw; }
                            }
                            else
                            {
                                int nw = _rzRect.Width + rdx;
                                if (nw >= minW) r.Width = nw;
                            }
                        }
                        if (WindowState == FormWindowState.Normal) Bounds = r;
                    }
                    catch (Exception ex) { GuiEntry.Dump("winresize2", ex); }
                    break;

                case "winresizeend":
                    _rzActive = false;
                    break;

                case "winmin":
                    // A17：恢复"收起动效"，但**仍然不碰窗口尺寸** ——
                    // 动效做在页面内容层（scale .96 + 淡出，130ms），播完再最小化。
                    // A16 之所以把动效整段删掉，是因为那一版在改窗口尺寸；
                    // 这次改的只是渲染层，中断最多是"淡出没播完"，不会留下小窗口。
                    PlayOutThen(delegate
                    {
                        WindowState = FormWindowState.Minimized;
                    });
                    break;

                case "winmax":
                    /* 2026-11-28（D19 重构）：不再用系统最大化 */
                    if (_fakeMax) DoFakeRestore(); else DoFakeMax();
                    break;

                case "winclose":
                    // A17：关闭只做一次，且**立刻让窗口消失**。
                    // "偶发要点两次关闭"的根因不在页签按钮，而在 OnFormClosing：
                    //   停 track-devices 线程、CastStopAll、_worker[i].Abort() 都可能在
                    //   adb 的同步读上卡住，而这段全跑在 UI 线程 —— 窗口既不消失也不响应，
                    //   用户只能再点一次。第二次点击时窗口已经在关，才"看起来像"第二下生效。
                    // 现在：
                    //   ① 立刻播 130ms 收起动效（有反馈）；
                    //   ② 播完 Hide() —— 窗口和任务栏按钮当场消失，用户认为已关闭；
                    //   ③ 再 BeginInvoke 真正的 Close() 去跑清理；
                    //   ④ 起一个看门狗线程，2.5s 还没退就 Environment.Exit(0)，
                    //      不让"清理卡住"变成"关不掉"。
                    if (_closing)
                    {
                        try { Environment.Exit(0); } catch { }
                        break;
                    }
                    _closing = true;
                    PlayOutThen(delegate
                    {
                        try { Hide(); } catch { }
                        try
                        {
                            BeginInvoke((Action)delegate
                            {
                                try { Close(); } catch { }
                            });
                        }
                        catch { try { Close(); } catch { } }
                        StartExitWatchdog(2500);
                    });
                    break;

                // ---------------- A18：内嵌 scrcpy 投屏（每格一块） ----------------
                // 页面 -> 后端：scrcpyembed {data:"{slot,id}"}  启动并接管某格
                //              scrcpyembedstop {data:"{slot}"}  停某格
                //              castembedrect {data:"{slot,l,t,r,b}"}  某格区域比例
                //              castembedhide                       只要隐藏（切页 / 最小化）

                // ---------------- A15：日志等级（设备端 persist.log.tag） ----------------
                // 协议：
                //   前端 -> 后端  logget                   只读
                //                logset{data:V|D|I|W|E}   写后回读
                //   后端 -> 前端  logtag{data:当前值}
                // 为什么要回读：setprop 在部分车机上是只读/被 SELinux 拦住，
                // 发出去不代表生效，必须读回来再告诉用户。
                case "logget":
                    RunLogTagJob(null);
                    break;

                case "logset":
                    RunLogTagJob((GetField(json, "data") ?? "").Trim().ToUpperInvariant());
                    break;

                // ---------------- A15：设备管理 ----------------
                //   前端 -> 后端  devlist / devswitch{data:serial} / devdisconnect{data:serial}
                //   后端 -> 前端  devlist{data:"serial|model|state|cur\n…"}
                case "devlist":
                    RunDeviceListJob();
                    break;

                case "devswitch":
                    DoDeviceSwitch(GetField(json, "data"));
                    break;

                case "devdisconnect":
                    DoDeviceDisconnect(GetField(json, "data"));
                    break;

                // 2026-11-21：配置文件导出 / 导入（设置页两个按钮）
                // 对话框必须走 UI 线程 —— 这两个 case 就在 UI 线程上，直接调即可。
                case "cfgexport":
                    {
                        string p = Profile.DefaultExportPath();
                        string msg = "";
                        string file = p;
                        using (SaveFileDialog dlg = new SaveFileDialog())
                        {
                            dlg.Title = "导出配置文件";
                            dlg.Filter = "adb_Tool 配置文件 (*.adtprofile)|*.adtprofile|所有文件 (*.*)|*.*";
                            dlg.FileName = Path.GetFileName(p);
                            dlg.InitialDirectory = Path.GetDirectoryName(p);
                            if (dlg.ShowDialog(this) != DialogResult.OK) break;
                            file = dlg.FileName;
                        }
                        bool ok = Profile.Export(file, out msg);
                        PostToast(ok, msg);
                    }
                    break;
                case "cfgimport":
                    {
                        string file = "";
                        using (OpenFileDialog dlg = new OpenFileDialog())
                        {
                            dlg.Title = "导入配置文件（会覆盖当前配置并自动备份）";
                            dlg.Filter = "adb_Tool 配置文件 (*.adtprofile;*.zip)|*.adtprofile;*.zip|所有文件 (*.*)|*.*";
                            if (dlg.ShowDialog(this) != DialogResult.OK) break;
                            file = dlg.FileName;
                        }
                        string msg = "";
                        bool ok = Profile.Import(file, out msg);
                        PostToast(ok, msg);
                    }
                    break;

                // 2026-11-22：Monkey 多包配置持久化（应用清单 + 范围 + 执行方式 + 参数）
                // 存进 ini 的 monkey_cfg 键，单行 JSON —— 清单可能几十个包，
                // 用扁平 key 存不下，整体一个 JSON 更省事。
                case "monkeysave":
                    try
                    {
                        string cfg = GetField(json, "data");
                        if (ProbeJs == null)
                            SaveIniKey("monkey_cfg", cfg == null ? "" : cfg);
                    }
                    catch { }
                    break;

                // 2026-11-22：把白名单/黑名单文件写到本地 → 由页面侧再用
                // post('run','push ...') 推到设备。这里只负责生成本地文件，
                // 不直接调 adb —— 保持「adb 执行统一走一条通道」的既有约束。
                case "mkfile":
                    {
                        try
                        {
                            string content = GetField(json, "data");
                            string localPath = GetField(json, "local");
                            if (string.IsNullOrEmpty(localPath)) break;
                            File.WriteAllText(localPath, content ?? "", new UTF8Encoding(false));
                            // 不回调页面：本地文件生成后，页面侧继续用
                            // post('run','push ...') 推到设备即可，无需额外往返。
                        }
                        catch (Exception ex) { PostToast(false, "名单文件生成失败：" + ex.Message); }
                    }
                    break;

                // 2026-11-22：Fastbot 一键部署。
                // 页面侧没法读程序目录，也跑不了循环 push，所以部署动作放 C#：
                //   1. 把 <程序目录>/fastbot/ 下的 3 个 jar 推到 /sdcard/
                //   2. 把 fastbot/libs/<abi>/libfastbot_native.so 推到 /data/local/tmp/<abi>/
                // 实测要点：so **必须带 ABI 子目录**，推到 /data/local/tmp/ 平铺会
                //          dlopen failed（Fastbot 内部按 <ABI>/ 拼路径）。
                case "fbdeploy":
                    {
                        try
                        {
                            string abi = GetField(json, "abi");
                            if (string.IsNullOrEmpty(abi)) abi = "arm64-v8a";

                            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
                            string fbDir = Path.Combine(exeDir, "fastbot");

                            if (!Directory.Exists(fbDir))
                            {
                                PostToast(false, "找不到 fastbot 目录：" + fbDir);
                                break;
                            }

                            var sb = new StringBuilder();
                            int done = 0, fail = 0;

                            // ---- 1. 三个 jar ----
                            string[] jars = { "monkeyq.jar", "framework.jar", "fastbot-thirdpart.jar" };
                            foreach (string j in jars)
                            {
                                string local = Path.Combine(fbDir, j);
                                if (!File.Exists(local)) { sb.Append("缺文件 " + j + "; "); fail++; continue; }
                                string jerr;
                                if (RunAdbArgv(new List<string> { "push", local, "/sdcard/" + j }, out jerr))
                                    done++;
                                else { fail++; sb.Append("推送失败 " + j + (jerr.Length > 0 ? "（" + jerr + "）" : "") + "; "); }
                            }

                            // ---- 2. native so（按 ABI 子目录）----
                            string soLocal = Path.Combine(fbDir, Path.Combine("libs", Path.Combine(abi, "libfastbot_native.so")));
                            if (!File.Exists(soLocal))
                            {
                                sb.Append("缺少 " + abi + " 架构的 native 库; ");
                                fail++;
                            }
                            else
                            {
                                // 先建目录，再 push（PushFile 不会自动建父目录）
                                RunAdbRaw("shell mkdir -p /data/local/tmp/" + abi);
                                string serr;
                                if (RunAdbArgv(new List<string> { "push", soLocal, "/data/local/tmp/" + abi + "/libfastbot_native.so" }, out serr))
                                    done++;
                                else { fail++; sb.Append("native 库推送失败" + (serr.Length > 0 ? "（" + serr + "）" : "") + "; "); }
                            }

                            /* 2026-11-23：**清掉其它 ABI 的旧 so**。
                               实测事故：设备上留着旧 jar 时代的 libfastbot_native.so，
                               换上新的 monkeyq.jar 后启动直接 UnsatisfiedLinkError
                               （JNI 符号对不上），页面只显示"启动失败"，
                               用户完全看不出是"库与 jar 版本不匹配"。
                               现在每次部署都先删掉别的架构目录，再校验本架构 so 的 md5。 */
                            try
                            {
                                string[] otherAbis = { "arm64-v8a", "armeabi-v7a", "x86", "x86_64" };
                                string d1;
                                foreach (string oa in otherAbis)
                                    if (oa != abi) RunAdbArgv(new List<string> { "shell", "rm -rf /data/local/tmp/" + oa }, out d1);

                                string soMd5Local = Md5Of(soLocal);
                                string devMd5 = RunAdbRawExOut("shell md5sum /data/local/tmp/" + abi + "/libfastbot_native.so");
                                if (devMd5.IndexOf(soMd5Local, StringComparison.OrdinalIgnoreCase) < 0)
                                {
                                    fail++;
                                    sb.Append("原生库校验不一致（设备上的 so 与 jar 不同源）; ");
                                }
                            }
                            catch { }

                            string text = fail == 0
                                ? ("部署完成（" + done + " 个文件，架构 " + abi + "）")
                                : ("部分失败：" + sb.ToString());
                            PostDeployResult(fail == 0, text);
                        }
                        catch (Exception ex)
                        {
                            PostDeployResult(false, "部署异常：" + ex.Message);
                        }
                    }
                    break;

                // 2026-11-22（需求）：诊断页 —— 采集本机信息并回传。
                // 为什么走 C# 而不是页面 JS：浏览器里拿不到 WMI 数据
                // （CPU 型号、内存 DDR 代数、系统 Build 都只能从 Windows 查）。
                // 页面只负责渲染，数据由这里提供，保持"业务在页面、系统信息在 C#"的分工。
                case "diagget":
                    {
                        try
                        {
                            var rows = Diag.CollectLocal();
                            var sb2 = new StringBuilder();
                            sb2.Append("{\"kind\":\"diaglocal\",\"ok\":true,\"rows\":[");
                            for (int i = 0; i < rows.Count; i++)
                            {
                                if (i > 0) sb2.Append(',');
                                sb2.Append("{\"k\":").Append(Json(rows[i].K))
                                   .Append(",\"v\":").Append(Json(rows[i].V))
                                   .Append(",\"lv\":").Append(Json(rows[i].Lv)).Append('}');
                            }
                            sb2.Append("],\"adb\":").Append(Json(App.ADB == null ? "" : App.ADB))
                               .Append(",\"adbsrc\":").Append(Json(App.ADB_SOURCE == null ? "" : App.ADB_SOURCE))
                               .Append('}');
                            PushOnUi(sb2.ToString());
                        }
                        catch (Exception ex)
                        {
                            try
                            {
                                PushOnUi(
                                    "{\"kind\":\"diaglocal\",\"ok\":false,\"text\":" + Json(ex.Message) + "}");
                            }
                            catch { }
                        }
                    }
                    break;

                // 2026-11-22（需求）：诊断页 —— 车机信息。
                //
                // 必须放后台线程：App.LoadCarInfo() 是一次同步的 shell 往返，
                // 在 UI 线程上直接调会把界面卡住 0.5~2 秒（设备慢的时候更久）。
                // 采集完再 PostWebMessageAsJson 回页面，期间界面不冻结。
                case "diagcar":
                    {
                        Thread thc = new Thread(delegate()
                        {
                            try
                            {
                                bool online = !App.OFFLINE && App.DEVN > 0;
                                bool got = false;
                                if (online)
                                {
                                    try { got = App.LoadCarInfo(); } catch { }
                                }

                                StringBuilder cb = new StringBuilder();
                                cb.Append("{\"kind\":\"diagcar\",\"online\":")
                                  .Append(online ? "true" : "false")
                                  .Append(",\"got\":").Append(got ? "true" : "false");

                                // 是否 root：ROOTED 是探测结果，ROOT_PROBED 表示探过没有
                                cb.Append(",\"root\":").Append(App.ROOTED ? "true" : "false")
                                  .Append(",\"rootprobed\":").Append(App.ROOT_PROBED ? "true" : "false");

                                /* 2026-11-27：带设备当前时间戳，前端算"时间偏差"。
                                   时间不同步会让 logcat 时间戳与操作时间对不上，是隐形坑。 */
                                long devts = 0;
                                if (online)
                                {
                                    try
                                    {
                                        string tso = "", tse = "";
                                        App.ShellCall(App.CUR, "date +%s", out tso, out tse);
                                        long.TryParse((tso + tse).Trim(), out devts);
                                    }
                                    catch { }
                                }
                                cb.Append(",\"devts\":").Append(devts);

                                /* 2026-11-27：崩溃 / ANR 计数（诊断页"设备健康"）
                                   crash 缓冲通常只保留最近的崩溃，量小；ANR 从主缓冲 grep。 */
                                int crashN = 0, anrN = 0, crash5 = 0, anr5 = 0;
                                string lastPkg = "";
                                if (online)
                                {
                                    try
                                    {
                                        string co = "", ce = "";
                                        App.ShellCall(App.CUR,
                                            "logcat -b crash -d -v brief 2>/dev/null | grep -c 'FATAL EXCEPTION'",
                                            out co, out ce);
                                        int.TryParse((co + ce).Trim(), out crashN);

                                        string ao = "", ae = "";
                                        App.ShellCall(App.CUR,
                                            "logcat -d -v brief 2>/dev/null | grep -c 'ANR in'",
                                            out ao, out ae);
                                        int.TryParse((ao + ae).Trim(), out anrN);

                                        /* 2026-11-27：再算一次"最近 5 分钟"窗口。
                                           用设备自己的时间作基准，避开本机与车机时差。 */
                                        try
                                        {
                                            string dnow = "", dne = "";
                                            App.ShellCall(App.CUR, "date '+%Y-%m-%d %H:%M:%S'", out dnow, out dne);
                                            DateTime devNow;
                                            if (DateTime.TryParse((dnow + dne).Trim(), out devNow))
                                            {
                                                DateTime from = devNow.AddMinutes(-5);
                                                string c5o = "", c5e = "";
                                                App.ShellCall(App.CUR,
                                                    "logcat -b crash -d -t 400 -v time 2>/dev/null",
                                                    out c5o, out c5e);
                                                crash5 = CountSince(c5o + c5e, "FATAL EXCEPTION", devNow, from);

                                                string a5o = "", a5e = "";
                                                App.ShellCall(App.CUR,
                                                    "logcat -d -t 2000 -v time 2>/dev/null | grep 'ANR in'",
                                                    out a5o, out a5e);
                                                anr5 = CountSince(a5o + a5e, "ANR in", devNow, from);
                                            }
                                        }
                                        catch { }

                                        if (crashN > 0)
                                        {
                                            string po = "", pe = "";
                                            App.ShellCall(App.CUR,
                                                "logcat -b crash -d -v brief 2>/dev/null | grep -m1 'Process:'",
                                                out po, out pe);
                                            string pl = (po + pe).Trim();
                                            int ci = pl.IndexOf("Process:");
                                            if (ci >= 0) lastPkg = pl.Substring(ci + 8).Trim();
                                        }
                                    }
                                    catch { }
                                }
                                cb.Append(",\"crash\":").Append(crashN)
                                  .Append(",\"anr\":").Append(anrN)
                                  .Append(",\"crash5\":").Append(crash5)
                                  .Append(",\"anr5\":").Append(anr5)
                                  .Append(",\"lastcrash\":").Append(Json(lastPkg));
                                cb.Append(",\"serial\":").Append(Json(App.SERIAL == null ? "" : App.SERIAL));
                                cb.Append(",\"devn\":").Append(App.DEVN);

                                // 9 项车机信息：标签 + 值
                                cb.Append(",\"rows\":[");
                                for (int i = 0; i < App.CAR_LABELS.Length; i++)
                                {
                                    if (i > 0) cb.Append(',');
                                    cb.Append("{\"k\":").Append(Json(App.CAR_LABELS[i]))
                                       .Append(",\"v\":").Append(Json(App.CAR_VALS[i] == null ? "" : App.CAR_VALS[i]))
                                       .Append('}');
                                }
                                cb.Append("],\"res\":").Append(Json(App.CAR_RES == null ? "" : App.CAR_RES));
                                cb.Append('}');

                                // ★ 必须走 PushOnUi：本方法在后台线程，直接调
                                //   PostWebMessageAsJson 会抛异常被吞 → 页面永远卡在
                                //   "正在读取车机信息…"（第 14 批实测踩到）。
                                PushOnUi(cb.ToString());
                            }
                            catch (Exception ex)
                            {
                                PushOnUi("{\"kind\":\"diagcar\",\"online\":false,\"text\":" + Json(ex.Message) + "}");
                            }
                        });
                        thc.IsBackground = true;
                        thc.Start();
                    }
                    break;

                // 2026-11-22（需求）：诊断页 —— 本工具自身 CPU / 内存采样。
                // 只在页面点「开始采样」后由定时器轮询，停止就不再来问，
                // 保证平时零开销（用户明确要求"只在采样时开"）。
                case "diagsample":
                    {
                        try
                        {
                            string s = Diag.SampleSelf();   // "cpu|memMB"
                            int bar = s.IndexOf('|');
                            string cpu = bar > 0 ? s.Substring(0, bar) : "-1";
                            string mem = bar > 0 ? s.Substring(bar + 1) : "0";
                            PushOnUi(
                                "{\"kind\":\"diagsample\",\"cpu\":" + cpu
                                + ",\"mem\":" + mem + "}");
                        }
                        catch { }
                    }
                    break;

                // 2026-11-22（需求）：诊断页 —— 一键启用内置 adb。
                // 场景：机器上完全没装 adb，但包里带了 platform-tools。
                // 这里直接把 App.ADB 指向内置那份，不写 ini（下次启动仍按
                // PATH -> ... -> 内置 的优先级自动找，不会锁死）。
                case "diaguseadb":
                    {
                        try
                        {
                            /* 2026-11-27：改成真正的"释放并启用"。
                               顺序：① 程序目录已有就用它（绿色包）
                                     ② 没有则从 exe 内嵌资源释放到
                                        %LOCALAPPDATA%\adb_Tool\platform-tools\
                                     ③ 都失败 → 明确提示杀软/权限，而不是只报"没有文件" */
                            string builtin = Path.Combine(
                                AppDomain.CurrentDomain.BaseDirectory,
                                Path.Combine("platform-tools", "adb.exe"));
                            if (!File.Exists(builtin))
                            {
                                try { builtin = Embed.PrepareAdbTools(); } catch { builtin = null; }
                            }
                            if (string.IsNullOrEmpty(builtin) || !File.Exists(builtin))
                            {
                                PushOnUi(
                                    "{\"kind\":\"diagadbused\",\"ok\":false,\"text\":"
                                    + Json("内置 adb 释放失败：可能被杀毒软件拦截，或 %LOCALAPPDATA% 不可写。"
                                           + "请把 %LOCALAPPDATA%\\adb_Tool\\platform-tools 加入白名单后重试。") + "}");
                                break;
                            }
                            App.ADB = builtin;
                            App.ADB_SOURCE = "内置 adb（已释放）";

                            // 取一次版本号，顺带确认这份 adb 真能跑
                            string ver = "";
                            try
                            {
                                var psi = new ProcessStartInfo();
                                psi.FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
                                psi.Arguments = "/s /c \"\"" + builtin + "\" version\"";
                                psi.UseShellExecute = false;
                                psi.CreateNoWindow = true;
                                psi.RedirectStandardOutput = true;
                                psi.RedirectStandardError = true;
                                using (var p = Process.Start(psi))
                                {
                                    string o = p.StandardOutput.ReadToEnd();
                                    p.StandardError.ReadToEnd();
                                    if (!p.WaitForExit(8000)) { try { p.Kill(); } catch { } }
                                    // 输出形如：
                                    //   Android Debug Bridge version 1.0.41
                                    //   Version 35.0.0-11411520
                                    int vi = o.IndexOf("Version ");
                                    if (vi >= 0)
                                    {
                                        int nl = o.IndexOf('\n', vi);
                                        string line = nl > vi ? o.Substring(vi, nl - vi) : o.Substring(vi);
                                        ver = line.Trim();
                                    }
                                }
                            }
                            catch { }

                            App.ADB_BUILTIN_VER = ver;
                            if (ver.Length == 0)
                            {
                                PushOnUi(
                                    "{\"kind\":\"diagadbused\",\"ok\":false,\"text\":"
                                    + Json("adb.exe 已释放但无法执行（可能被杀毒软件拦截或缺少 AdbWinApi.dll）："
                                           + builtin) + "}");
                                break;
                            }
                            PushOnUi(
                                "{\"kind\":\"diagadbused\",\"ok\":true,\"text\":"
                                + Json(ver) + "}");
                        }
                        catch (Exception ex)
                        {
                            try
                            {
                                PushOnUi(
                                    "{\"kind\":\"diagadbused\",\"ok\":false,\"text\":"
                                    + Json(ex.Message) + "}");
                            }
                            catch { }
                        }
                    }
                    break;

                // 2026-11-27（D17）：诊断报告导出成文件。
                // 前端 diagExport() 按 #diag-fmt 生成正文（与「复制全部」逐字节相同）后发
                //   diagexport { data: 正文, fmt: text|md|json }
                // 这里只负责「弹保存框 + 落盘 + 回执」，内容一个字都不改 —— 格式化逻辑
                // 只在前端有一份，避免两边各写一套导致导出和复制不一致。
                // 与 cfgexport 同理：本 switch 在 UI 线程上，直接 ShowDialog 即可。
                // 失败不弹 MessageBox，统一走 diagexported 回执（页面用 toast 提示）。
                case "diagexport":
                    {
                        string dData = GetField(json, "data");
                        if (dData == null) dData = "";
                        string dFmt = (GetField(json, "fmt") ?? "text").Trim().ToLowerInvariant();

                        string dExt = ".txt";
                        string dFilter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*";
                        if (dFmt == "md")
                        {
                            dExt = ".md";
                            dFilter = "Markdown 文件 (*.md)|*.md|所有文件 (*.*)|*.*";
                        }
                        else if (dFmt == "json")
                        {
                            dExt = ".json";
                            dFilter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*";
                        }

                        string dFile = "";
                        using (SaveFileDialog dlg = new SaveFileDialog())
                        {
                            dlg.Title = "导出诊断报告";
                            dlg.Filter = dFilter;
                            dlg.FileName = "诊断报告_" + DateTime.Now.ToString("yyyyMMdd_HHmm") + dExt;
                            if (dlg.ShowDialog(this) != DialogResult.OK) break;
                            dFile = dlg.FileName;
                        }

                        try
                        {
                            // UTF8 无 BOM：BOM 会让部分工单系统/脚本把首行认成乱码
                            File.WriteAllText(dFile, dData, new UTF8Encoding(false));
                            PushOnUi(
                                "{\"kind\":\"diagexported\",\"ok\":true,\"text\":"
                                + Json(dFile) + "}");
                        }
                        catch (Exception ex)
                        {
                            try
                            {
                                PushOnUi(
                                    "{\"kind\":\"diagexported\",\"ok\":false,\"text\":"
                                    + Json("导出失败：" + ex.Message) + "}");
                            }
                            catch { }
                        }
                    }
                    break;

                // 2026-11-22（需求）：诊断页 —— 开始采样时重置 CPU 基准，
                // 否则第一帧会拿"上次采样到这次"的时间差，算出不合理的值。
                case "diagsample_reset":
                    try { Diag.ResetSample(); } catch { }
                    break;

                // ==================== 2026-11-22：定时任务（语音助手页）====================
                // 需求 2.1 / 2.2：把两个 bat 变成界面功能
                //   autostart  {mode:1|2, minutes}  启动（模式 1=导日志 2=监听异常）
                //   autopause / autoresume / autostop
                // 引擎在 AutoTask.cs，这里只做参数解析和日志转发。
                case "autostart":
                    {
                        try
                        {
                            string ms = GetField(json, "mode");
                            string mi = GetField(json, "minutes");
                            int mode = 1, minutes = 30;
                            int.TryParse(ms, out mode);
                            if (!int.TryParse(mi, out minutes) || minutes < 1) minutes = 30;
                            if (mode != 1 && mode != 2) mode = 1;

                            // 日志回调：每行都推到页面，同时不刷终端页
                            // （定时任务跑几小时，刷终端会把有用输出顶没）
                            //
                            // ★ 必须切回 UI 线程：AutoTask 在后台线程跑，
                            //   WebView2 的 PostWebMessageAsJson 只能在 UI 线程调，
                            //   跨线程直接调会抛 InvalidOperationException —— 被 catch
                            //   吞掉后表现就是"引擎在跑但页面一行日志都收不到"。
                            //   （真机端到端测出来的，纯页面测试发现不了。）
                            //   用 BeginInvoke 异步投递，不用 Invoke —— 高频日志下
                            //   Invoke 会阻塞后台线程等 UI，把导出节奏拖慢。
                            Action<string, string> rep = delegate(string text, string level)
                            {
                                try
                                {
                                    string payload =
                                        "{\"kind\":\"autolog\",\"text\":" + Json(text == null ? "" : text)
                                        + ",\"lv\":" + Json(level == null ? "" : level) + "}";

                                    if (_web.InvokeRequired)
                                    {
                                        _web.BeginInvoke((MethodInvoker)delegate
                                        {
                                            try { PushOnUi(payload); }
                                            catch { }
                                        });
                                    }
                                    else
                                    {
                                        PushOnUi(payload);
                                    }
                                }
                                catch { }
                            };

                            bool ok = AutoTask.Start(mode, minutes, rep);
                            PushAutoState(ok ? "" : "启动失败");
                        }
                        catch (Exception ex)
                        {
                            PostToast(false, "启动定时任务失败：" + ex.Message);
                        }
                    }
                    break;

                case "autopause":
                    try { AutoTask.Pause(); PushAutoState(""); } catch { }
                    break;

                case "autoresume":
                    try { AutoTask.Resume(); PushAutoState(""); } catch { }
                    break;

                case "autostop":
                    try { AutoTask.Stop(); PushAutoState(""); } catch { }
                    break;

                // 页面定时轮询状态（倒计时 / 轮次 / 暂停态）
                case "autostate":
                    try { PushAutoState(""); } catch { }
                    break;

                // 2026-11-22（第 14 批）：HeapDump 进程列表。
                // 页面打开浮层时拉一次，按 RSS 倒序（内存占用大的在前）——
                // 用户原始需求是"疑似内存泄漏时抓 dump"，谁占内存最多最有用。
                case "heaplist":
                    {
                        Thread thHl = new Thread(delegate()
                        {
                            try
                            {
                                bool all = GetField(json, "all") == "1";
                                var rows = App.ListProcRows(all);

                                StringBuilder sb = new StringBuilder();
                                sb.Append("{\"kind\":\"heaplist\",\"ok\":true,\"rows\":[");
                                for (int i = 0; i < rows.Count; i++)
                                {
                                    if (i > 0) sb.Append(',');
                                    sb.Append("{\"pid\":").Append(Json(rows[i][0]))
                                      .Append(",\"rss\":").Append(Json(rows[i][1]))
                                      .Append(",\"name\":").Append(Json(rows[i][2])).Append('}');
                                }
                                sb.Append("]}");

                                Action post = delegate
                                {
                                    try { PushOnUi(sb.ToString()); }
                                    catch { }
                                };
                                if (_web.InvokeRequired) _web.BeginInvoke(post);
                                else post();
                            }
                            catch (Exception ex)
                            {
                                try
                                {
                                    PushOnUi(
                                        "{\"kind\":\"heaplist\",\"ok\":false,\"text\":" + Json(ex.Message) + "}");
                                }
                                catch { }
                            }
                        });
                        thHl.IsBackground = true;
                        thHl.Start();
                    }
                    break;

                // 2026-11-22（第 14 批）：HeapDump 执行（页面浮层选中进程后调）。
                // 放后台线程：dump 大堆可能几分钟，不能卡住 UI 线程。
                // 用 PID 而不是包名 —— 页面已经拿到准确 PID，避免再解析一次。
                case "heapdump":
                    {
                        string pid = GetField(json, "pid");
                        Thread thHd = new Thread(delegate()
                        {
                            try { App.DoHeapDump(pid); }
                            catch (Exception ex)
                            {
                                try
                                {
                                    Action post = delegate
                                    {
                                        try { PushOnUi(
                                                "{\"kind\":\"toast\",\"ok\":false,\"text\":" + Json("抓堆失败：" + ex.Message) + "}"); }
                                        catch { }
                                    };
                                    if (_web.InvokeRequired) _web.BeginInvoke(post);
                                    else post();
                                }
                                catch { }
                            }
                        });
                        thHd.IsBackground = true;
                        thHd.Start();
                    }
                    break;

                // ====================================================================
                // 2026-11-22（第 16 批）：仪表（Cluster）通道与投屏
                // --------------------------------------------------------------------
                // 四个入口都放后台线程：登录要跑 adb root + lxc-attach 或 telnet 探测，
                // 单次可能 1~3 秒，放 UI 线程会卡界面。
                // 结果统一用 PushOnUi 回推 clustate —— 第 15 批的教训：
                // 后台线程直接调 PostWebMessageAsJson 会被静默吞掉。
                // ====================================================================
                case "cluget":
                    PushClusterState(null, null, null);
                    break;

                case "clulogin":
                    {
                        string cchip = GetField(json, "chip");
                        string chost = GetField(json, "host");
                        string cuser = GetField(json, "user");
                        string cpass = GetField(json, "pass");
                        string csu = GetField(json, "su");

                        // 凭据落 ini（只在本机；密码不回显、不进日志）
                        if (cchip != null && cchip.Length > 0) App.SaveClusterIni("clu_chip", cchip);
                        if (chost != null && chost.Length > 0) App.SaveClusterIni("clu_host", chost);
                        if (cuser != null && cuser.Length > 0) App.SaveClusterIni("clu_user", cuser);
                        if (cpass != null && cpass.Length > 0) App.SaveClusterIni("clu_pass", cpass);
                        if (csu != null && csu.Length > 0) App.SaveClusterIni("clu_su", csu);

                        Thread thC = new Thread(delegate()
                        {
                            try { App.ClusterLogin(cchip, chost, cuser, cpass, csu); }
                            catch (Exception ex) { App.CLU_ERR = ex.Message; }
                            PushClusterState(null, null, null);
                        });
                        thC.IsBackground = true;
                        thC.Start();
                    }
                    break;

                // 2026-11-23：跳过登录（投屏本来就不需要 telnet，登录只是通道自检）
                case "cluskip":
                    {
                        App.CLU_SKIP = GetField(json, "on") == "1";
                        App.SaveClusterIni("clu_skip", App.CLU_SKIP ? "1" : "0");
                        PushClusterState(App.CLU_SKIP ? "已开启：跳过登录直接投屏" : "已关闭：需要先登录",
                                         "ok", null);
                    }
                    break;

                // 2026-11-23：从 ClusterDebugTool 的 config_*.json 导入通道配置。
                // 值来自用户本地文件，我们只取键、只写本机 ini，不回显、不进日志。
                case "cluimport":
                    {
                        string file = "";
                        using (OpenFileDialog dlg = new OpenFileDialog())
                        {
                            dlg.Title = "选择 ClusterDebugTool 的通道配置（config_aht.json / config_t75.json）";
                            dlg.Filter = "配置文件 (*.json)|*.json|所有文件 (*.*)|*.*";
                            if (dlg.ShowDialog(this) != DialogResult.OK) break;
                            file = dlg.FileName;
                        }
                        int n = 0;
                        string msg = App.ImportFromTool(file, out n);
                        PushClusterState(msg, n > 0 ? "ok" : "bad", null);
                    }
                    break;

                case "clulogout":
                    try { App.ClusterLogout(); } catch { }
                    PushClusterState(null, null, null);
                    break;

                case "cludetect":
                    {
                        Thread thD = new Thread(delegate()
                        {
                            string got = "";
                            try { got = App.DetectChip(); } catch { }
                            PushClusterState(null, null, got);
                        });
                        thD.IsBackground = true;
                        thD.Start();
                    }
                    break;

                case "clucast":
                    {
                        int cdisp = GetInt(json, "display");
                        bool cview = GetField(json, "view") == "1";
                        Thread thK = new Thread(delegate()
                        {
                            try { App.ClusterCast(cdisp, cview); }
                            catch (Exception ex) { App.CLU_ERR = ex.Message; }
                            PushClusterState(null, null, null);
                        });
                        thK.IsBackground = true;
                        thK.Start();
                    }
                    break;

                case "clustop":
                    {
                        int n = 0;
                        try { n = Scrcpy.StopAllCasts(); } catch { }
                        PushClusterState(n > 0 ? ("已关闭 " + n + " 个投屏窗口") : "没有正在运行的投屏窗口",
                                        n > 0 ? "ok" : "warn", null);
                    }
                    break;

                // 2026-11-22（第 17 批需求 5）：把系统**已安装**的字体名回给页面。
                // 页面上的 FONT_LIST 是写死的候选（宋体/楷体/等线/Noto…），
                // 但换台机器 / 精简版 Windows 可能根本没装其中几个 ——
                // 选中一个不存在的字体，界面会静默回落到默认字体，用户以为"设置没生效"。
                // 这里用 System.Drawing 的 InstalledFontCollection 拿真实列表。
                case "fontlist":
                    {
                        StringBuilder fb = new StringBuilder();
                        fb.Append("{\"kind\":\"fontlist\",\"fonts\":[");
                        bool firstF = true;
                        try
                        {
                            using (System.Drawing.Text.InstalledFontCollection fc =
                                   new System.Drawing.Text.InstalledFontCollection())
                            {
                                foreach (System.Drawing.FontFamily ff in fc.Families)
                                {
                                    if (!firstF) fb.Append(',');
                                    firstF = false;
                                    fb.Append(Json(ff.Name));
                                }
                            }
                        }
                        catch { }
                        fb.Append("]}");
                        PushOnUi(fb.ToString());
                    }
                    break;

                // 2026-11-22（第 17 批需求 8.2）：用**系统默认浏览器**打开 URL。
                // 为什么不让页面直接 window.open：
                //   WebView2 里 window.open 会开一个内嵌窗口（还是本工具的壳），
                //   而用户要的是"点收藏用常用浏览器打开"，那必须走 ShellExecute。
                case "openurl":
                    {
                        string u = GetField(json, "url");
                        if (string.IsNullOrEmpty(u))
                        {
                            PostToast(false, "URL 为空");
                            break;
                        }
                        // 只放行 http/https —— 防止 file:// 或 javascript: 之类被塞进来
                        string low = u.ToLowerInvariant();
                        if (low.StartsWith("http://") || low.StartsWith("https://"))
                        {
                            try
                            {
                                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                                {
                                    FileName = u,
                                    UseShellExecute = true
                                });
                                PushOnUi("{\"kind\":\"toast\",\"ok\":true,\"text\":"
                                       + Json("已在浏览器打开") + "}");
                            }
                            catch (Exception ex)
                            {
                                PostToast(false, "打开失败：" + ex.Message);
                            }
                        }
                        else
                        {
                            PostToast(false, "只支持 http / https 链接");
                        }
                    }
                    break;

                // 2026-11-22（第 17 批需求 2）：动态列屏（投屏面板的"刷新"）。
                // 放后台线程：scrcpy --list-displays 要 push server 并等回包，1~3 秒。
                case "displays":
                    {
                        Thread thD2 = new Thread(delegate()
                        {
                            string derr = "";
                            var dl = new List<int[]>();
                            try { dl = Scrcpy.ListDisplays(out derr); } catch (Exception ex) { derr = ex.Message; }

                            StringBuilder db = new StringBuilder();
                            db.Append("{\"kind\":\"displays\",\"ok\":").Append(dl.Count > 0 ? "true" : "false")
                              .Append(",\"err\":").Append(Json(derr == null ? "" : derr))
                              .Append(",\"list\":[");
                            for (int i = 0; i < dl.Count; i++)
                            {
                                if (i > 0) db.Append(',');
                                db.Append("{\"id\":").Append(dl[i][0])
                                  .Append(",\"w\":").Append(dl[i][1])
                                  .Append(",\"h\":").Append(dl[i][2]).Append('}');
                            }
                            db.Append("]}");
                            PushOnUi(db.ToString());
                        });
                        thD2.IsBackground = true;
                        thD2.Start();
                    }
                    break;

                // 2026-11-22（第 18 批 D3/D4）：TOP5 进程
                // 放后台线程：WMI 200~500ms，车机 top 1~2s，都会卡界面。
                case "diagtop5":
                    {
                        Thread thT = new Thread(delegate()
                        {
                            string host = "{\"ok\":false}";
                            string car = "{\"ok\":false}";
                            try { host = Top5.HostTop5(); } catch (Exception ex) { host = "{\"ok\":false,\"err\":" + Json(BriefMsg(ex)) + "}"; }
                            try { car = App.CarTop5(); } catch (Exception ex) { car = "{\"ok\":false,\"err\":" + Json(BriefMsg(ex)) + "}"; }
                            PushOnUi("{\"kind\":\"diagtop5\",\"host\":" + host + ",\"car\":" + car + "}");
                        });
                        thT.IsBackground = true;
                        thT.Start();
                    }
                    break;

                // 2026-11-22（第 18 批 A9）：APK 管理手动刷新。
                // 其它页面都有刷新入口，只有 APK 管理原来要靠"切走再切回"。
                case "apkrefresh":
                    try { PushApkApps(); } catch { }
                    PushOnUi("{\"kind\":\"toast\",\"ok\":true,\"text\":" + Json("应用列表已刷新") + "}");
                    break;

                case "prefsave":
                    // 字体 / 字号 / 动效：和 accent 一样是不透明串，C# 只存取不解析
                    App.PREFS = GetField(json, "data");
                    // UI 测试模式不落盘（测试页会来回改字体/字号，写了就把 ini 弄脏）
                    if (ProbeJs == null) SaveIniKey("prefs", App.PREFS == null ? "" : App.PREFS);
                    break;

                // 2026-11-22（需求 B-3）：Monkey 稳定性测试报告导出。
                // 页面侧算好 CSV 与完整堆栈，这里只负责落盘 ——
                // 保持"业务逻辑在页面、文件 IO 在 C#"的既有分工。
                // 两个文件：Monkey_<包名>_<时间>.csv（概要+明细）与同名 .txt（完整堆栈）。
                case "mkreport":
                    {
                        try
                        {
                            string csv = GetField(json, "data");
                            string full = GetField(json, "full");
                            string pkg = GetField(json, "pkg");
                            if (string.IsNullOrEmpty(pkg)) pkg = "unknown";

                            string dir = GuiEntry.LogDir();
                            if (string.IsNullOrEmpty(dir))
                            {
                                PostToast(false, "找不到日志目录");
                                break;
                            }
                            Directory.CreateDirectory(dir);

                            // 文件名里的包名可能有 / 等非法字符，统一清洗
                            string safe = pkg;
                            foreach (char ch in System.IO.Path.GetInvalidFileNameChars())
                                safe = safe.Replace(ch, '_');
                            safe = safe.Replace('/', '_').Replace('\\', '_');

                            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                            string baseName = "Monkey_" + safe + "_" + stamp;

                            string csvPath = Path.Combine(dir, baseName + ".csv");
                            // UTF-8 无 BOM：页面侧已在字符串开头放了 \ufeff，
                            // 这里再用 UTF8Encoding(false) 写，避免出现两个 BOM
                            File.WriteAllText(csvPath, csv ?? "",
                                new System.Text.UTF8Encoding(false));

                            int txtLen = 0;
                            if (!string.IsNullOrEmpty(full))
                            {
                                string txtPath = Path.Combine(dir, baseName + ".txt");
                                File.WriteAllText(txtPath, full,
                                    new System.Text.UTF8Encoding(false));
                                txtLen = full.Length;
                            }

                            PostToast(true, "报告已导出：" + baseName + ".csv");
                        }
                        catch (Exception ex)
                        {
                            PostToast(false, "报告导出失败：" + ex.Message);
                        }
                    }
                    break;

                // A14：字体大小（小 0.9 / 中 1.0 / 大 1.15）。
                // 用 WebView2 的 ZoomFactor 而不是逐条改 CSS 字号：
                // 整页等比放大并重新排版，标题栏/卡片/输出区一起跟随，
                // 也不会出现"某个组件忘了改"的半吊子效果。
                // 2026-11-23：页面未捕获异常落到宿主日志（页面看不到控制台）
                // 2026-11-24：把设备上**系统产出的**报告整目录拉回本地。
                // 背景：页面自己只记录"它看到的崩溃"，而 ANR / tombstone / Fastbot 的
                // Logcat_*.log 都是系统写在 /sdcard/fb_ 里的，页面根本拿不到 ——
                // 所以用户点「导出报告」只得到一个空表，却能看到设备上有 ANR 文件。
                // 这里直接把整个输出目录（含 Anr_* 子目录）pull 下来。
                // 2026-11-24：快照即时落盘。页面内存里的快照一旦关工具就没了，
                // 长跑过夜时这很致命 —— 现在每抓一次就追加写本地文件，工具重启也不丢。
                // 2026-11-24：跑完自动汇总 snapshot.log → CSV + 折线图（无第三方依赖）
                case "snapsummary":
                    {
                        try { BuildSnapshotSummary(); }
                        catch (Exception ex) { GuiEntry.Dump("snapsummary", ex); }
                    }
                    break;

                // 2026-11-24：ANR/崩溃时的日志片段落盘（每次一个文件，便于逐次对照）
                case "logdump":
                    {
                        try
                        {
                            string body = GetField(json, "data");
                            string kind2 = GetField(json, "kind"); if (string.IsNullOrEmpty(kind2)) kind2 = "LOG";
                            if (string.IsNullOrEmpty(body)) break;
                            string dir2 = System.IO.Path.Combine(
                                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                                "logcat", DateTime.Now.ToString("yyyy-MM-dd"), "events");
                            System.IO.Directory.CreateDirectory(dir2);
                            string fp = System.IO.Path.Combine(dir2,
                                kind2 + "_" + DateTime.Now.ToString("HHmmss") + ".log");
                            System.IO.File.WriteAllText(fp, body, System.Text.Encoding.UTF8);
                            // 在总表里记一笔，方便知道哪个时间点抓过
                            try
                            {
                                System.IO.File.AppendAllText(
                                    System.IO.Path.Combine(System.IO.Path.GetDirectoryName(dir2), "snapshot.log"),
                                    "[" + DateTime.Now.ToString("HH:mm:ss") + "] 日志片段已存：" + System.IO.Path.GetFileName(fp) + "\r\n",
                                    System.Text.Encoding.UTF8);
                            }
                            catch { }
                        }
                        catch { }
                    }
                    break;

                case "snapappend":
                    {
                        try
                        {
                            string snapTxt = GetField(json, "data");
                            if (string.IsNullOrEmpty(snapTxt)) break;
                            string dir = System.IO.Path.Combine(
                                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                                "logcat", DateTime.Now.ToString("yyyy-MM-dd"));
                            System.IO.Directory.CreateDirectory(dir);
                            System.IO.File.AppendAllText(
                                System.IO.Path.Combine(dir, "snapshot.log"),
                                "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + snapTxt + "\r\n",
                                System.Text.Encoding.UTF8);
                        }
                        catch { }
                    }
                    break;

                case "fbpull":
                    {
                        try
                        {
                            string dir = GetField(json, "data");
                            if (string.IsNullOrEmpty(dir)) { PostToast(false, "没有可拉取的目录"); break; }
                            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                            string dest = System.IO.Path.Combine(
                                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                                "logcat", DateTime.Now.ToString("yyyy-MM-dd"), "fb_" + stamp);
                            try { System.IO.Directory.CreateDirectory(dest); } catch { }
                            string err2;
                            bool okp = RunAdbArgv(new List<string> { "pull", dir, dest }, out err2);
                            PortToastAndOpen(okp, okp
                                ? ("报告已拉取到：" + dest)
                                : ("拉取失败：" + (err2.Length > 0 ? err2 : "见日志")), dest);
                        }
                        catch (Exception ex) { PostToast(false, "拉取异常：" + ex.Message); }
                    }
                    break;

                case "jslog":
                    {
                        string jm = GetField(json, "data");
                        try { GuiEntry.Dump("页面 JS 异常", new Exception(jm)); } catch { }
                    }
                    break;

                case "uizoom":
                    {
                        string zs = GetField(json, "data");
                        double z = 1.0;
                        if (!string.IsNullOrEmpty(zs))
                            double.TryParse(zs, System.Globalization.NumberStyles.Float,
                                            System.Globalization.CultureInfo.InvariantCulture, out z);
                        // 夹在 0.75~1.6：防手改 ini / 异常值把界面缩没
                        if (z < 0.75) z = 0.75;
                        if (z > 1.6) z = 1.6;
                        /* 幂等：值没变就不要重复赋值。
                           WebView2 即使赋相同值也会触发一次整页重排 ——
                           反复触发在视觉上就是"缩一下"。 */
                        _wantZoom = z;
                        try
                        {
                            if (Math.Abs(_web.ZoomFactor - z) > 0.0001)
                                _web.ZoomFactor = z;
                        }
                        catch { }
                    }
                    break;

                // ---------------- 文本编辑器（2026-11-15）----------------
                case "textopen":
                    // 2026-11-26：支持「按指定编码重新打开」——enc/path 都给了就不弹对话框
                    RunTextOpen(GetField(json, "enc"), GetField(json, "path"), GetField(json, "name"));
                    break;

                case "textsave":
                    RunTextSave(json);
                    break;

                case "themeget":
                    // 页面启动时问一次当前主题（ini 里持久化的是三态字符串）。
                    // 顺手把标题栏也设对 —— 否则启动时内容是护眼/白天、标题栏还是黑的（用户反馈过）。
                    try
                    {
                        SetTitleBarDark(App.THEME == "dark");
                        PushOnUi(
                            "{\"kind\":\"theme\",\"name\":" + Json(App.THEME) + "}");
                        // 强调色单独回一条，让重启后按钮/进度条/选中态保持用户选的颜色
                        PushOnUi(
                            "{\"kind\":\"accent\",\"name\":" + Json(App.ACCENT) + "}");
                        // 字体 / 字号 / 动效偏好（base64 不透明串）
                        if (App.PREFS != null && App.PREFS.Length > 0)
                            PushOnUi(
                                "{\"kind\":\"prefs\",\"data\":" + Json(App.PREFS) + "}");
                        // 2026-11-22：Monkey 多包配置（应用清单/范围/执行方式/参数）。
                        // 单独一条而不是塞进 prefs —— prefs 里是字体/主题这类 UI 偏好，
                        // Monkey 配置属于测试业务数据，混在一起以后不好演进。
                        try
                        {
                            string mcfg = ReadIniKey("monkey_cfg");
                            if (!string.IsNullOrEmpty(mcfg))
                                PushOnUi(
                                    "{\"kind\":\"monkeycfg\",\"data\":" + Json(mcfg) + "}");
                        }
                        catch { }
                        // 2026-11-17：版本水印。现场出现过"改了却看不到变化"，
                        // 根因是同机器上跑着别的目录里的旧副本（另一个 exe + 另一份 ui.html）。
                        // 把「程序时间 / 界面时间 / 运行目录」推到设置面板的「关于」里，
                        // 一眼就能判断当前窗口是哪一份，不用再猜。
                        try
                        {
                            PushOnUi(
                                "{\"kind\":\"build\",\"exe\":" + Json(StampOf(Application.ExecutablePath))
                                + ",\"ui\":" + Json(StampOf(_uiPath))
                                + ",\"dir\":" + Json(AppDomain.CurrentDomain.BaseDirectory) + "}");
                        }
                        catch { }
                    }
                    catch { }
                    break;

                // 问题3：root 指示按钮。
                //   rootprobe —— 只查询，不改变设备状态（页面首次显示时调一次）
                //   root      —— 真提权（用户点了红色按钮）
                // 两者都走后台线程：adb root 会让 adbd 重启并等最多 6 秒，
                // 在 UI 线程上做会把整个窗口冻住。
                case "rootprobe":
                    RunRootJob(false);
                    break;

                case "root":
                    RunRootJob(true);
                    break;

                // ---------------- APK 管理 ----------------
                // 列表的增删在 UI 线程上做（只是改一个几十行的小文件，毫秒级），
                // 真正要连设备的三个动作和版本查询才另起 worker。
                case "apklist":
                    PushApkApps();
                    break;

                case "apkadd":
                    string addName = GetField(json, "name");
                    string addPkg = GetField(json, "pkg");
                    string addErr = "";
                    bool addOk = App.ApkListAdd(addName, addPkg, out addErr);
                    PushApkAck(addOk, addOk ? "" : addErr, "add");
                    if (addOk) PushApkApps();
                    break;

                case "apkdel":
                    string delPkg = GetField(json, "pkg");
                    string delErr = "";
                    bool delOk = App.ApkListRemove(delPkg, out delErr);
                    PushApkAck(delOk, delOk ? "" : delErr, "del");
                    if (delOk) PushApkApps();
                    break;

                case "apkact":
                    RunApkAct(GetField(json, "pkg"), GetField(json, "act"));
                    break;

                case "apkquery":
                    RunApkQuery(GetField(json, "pkg"));
                    break;

                case "apkver":
                    RunApkVer();
                    break;

                case "apkfront":
                    RunApkFront();
                    break;

                // 原来的前台指令（:pkg now / :front / :fstop / :apk）
                // 卡片从快捷指令下架了，但从 APK 管理页仍然要能完整用
                /* 2026-11-28：系统推包（见 _cs/ApkPush.cs） */
                case "syspush":
                    RunSysPush(GetField(json, "act"), GetField(json, "targets"), GetField(json, "opt"));
                    break;

                case "apkcmd":
                    RunApkCmd(GetField(json, "cmd"));
                    break;

                // ---------------- 投屏 ----------------

                // ---------------- 录屏编码器 ffmpeg（R9）----------------
                // 四个动作分开是为了让界面能显示"正在查找/正在校验"，
                // 而不是点一下之后几秒钟毫无反应。
                case "ffmpegstat": RunFfmpegJob(0, ""); break;
                case "ffmpegauto": RunFfmpegJob(1, ""); break;
                case "ffmpegset": RunFfmpegJob(2, GetField(json, "path")); break;
                case "ffmpegpick": RunFfmpegJob(3, ""); break;

                // ---------------- 外挂 scrcpy（R10）----------------
                case "scrcpystat": RunScrcpyJob(0, 0, 0); break;
                case "scrcpyauto": RunScrcpyJob(1, 0, 0); break;
                case "scrcpypick": RunScrcpyJob(3, 0, 0); break;
                case "scrcpyset": RunScrcpyJob(2, 0, 0, GetField(json, "path")); break;
                case "scrcpyopen": RunScrcpyJob(4, GetInt(json, "id"), GetInt(json, "slot")); break;

                // ---------------- 文件管理 ----------------
                case "fslist":
                    // T14a：带上请求序号，前端据此丢弃"迟到的旧响应"
                    RunFsList(GetField(json, "side"), GetField(json, "path"),
                              GetInt(json, "seq"));
                    break;

                // 文件页搜索（左右各自独立：side=local 只搜电脑，side=dev 只搜设备）
                case "fssearch":
                    RunFsSearch(GetField(json, "side"), GetField(json, "root"),
                                GetField(json, "q"), GetInt(json, "seq"));
                    break;

                case "fssearchcancel":
                    App.FS_SEARCH_CANCEL = true;
                    break;

                case "fscopy":
                    RunFsCopy(GetField(json, "dir"), GetField(json, "dst"),
                              GetField(json, "src"));
                    break;

                case "fscancel":
                    App.FS_CANCEL = true;
                    try { App.KillRunning(0); } catch { }
                    break;

                // ---- 网络模拟（T3 改向：PC 端内置代理，不再依赖设备 tc/netem）----
                case "netsimstart":
                    RunNetSimStart(GetInt(json, "port"), GetInt(json, "upRate"),
                                   GetInt(json, "downRate"), GetInt(json, "upDelay"),
                                   GetInt(json, "downDelay"), GetInt(json, "upLoss"),
                                   GetInt(json, "downLoss"));
                    break;

                case "netsimstop":
                    RunNetSimStop();
                    break;

                case "fsop":
                    RunFsOp(GetField(json, "op"), GetField(json, "side"),
                            GetField(json, "path"), GetField(json, "name"));
                    break;

                // ---------------- 无线 adb ----------------
                case "wadb":
                    RunWadbJob(GetField(json, "act"), GetField(json, "host"), GetField(json, "code"));
                    break;
            }
        }

        // root 查询/提权的后台执行壳。
        // 单独抽出来是为了让 probe 和 elevate 共用同一套
        // 「跑完 → 回 UI 线程 → 推状态」流程，避免两边各写一份。
        private void RunRootJob(bool elevate)
        {
            Thread th = new Thread(new ThreadStart(delegate()
            {
                bool rooted = false;
                try
                {
                    rooted = elevate ? App.RootElevate() : App.RootProbe();
                }
                catch (Exception ex)
                {
                    GuiEntry.Dump(elevate ? "RootElevate" : "RootProbe", ex);
                    rooted = false;
                }

                FinishInvoke(delegate
                {
                    // 明确回一条 rootdone：页面据此解除"提权中"状态。
                    // 只靠 status 里的 rooted 字段不够 —— 提权失败时 rooted
                    // 仍然是 false，与"还没查过"无从区分，按钮会一直转圈。
                    try
                    {
                        PushOnUi(
                            "{\"kind\":\"rootdone\",\"elevate\":" + (elevate ? "true" : "false")
                            + ",\"rooted\":" + (rooted ? "true" : "false") + "}");
                    }
                    catch { }

                    // 提权会把 adbd 重启，重启后设备号/分辨率都还有效，
                    // 但为了保险重推一次完整状态（含 rooted 字段）
                    PushStatus(App.DEVN > 0, 0, elevate ? (rooted ? "已 root" : "提权失败") : null);
                });
            }));
            th.IsBackground = true;
            th.Start();
        }

        // 处理拖拽文件：从 AdditionalObjects 取 CoreWebView2File.Path，回传给页面
        private void HandleFileDrop(CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                foreach (object obj in e.AdditionalObjects)
                {
                    CoreWebView2File f = obj as CoreWebView2File;
                    if (f != null && !string.IsNullOrEmpty(f.Path))
                    {
                        PushOnUi(
                            "{\"kind\":\"filePath\",\"data\":" + Json(f.Path) + "}");
                    }
                }
            }
            catch (Exception ex) { GuiEntry.Dump("fileDrop", ex); }
        }

        // 标题栏深浅跟随主题（深色=immersive dark，浅色=恢复默认）
        private void SetTitleBarDark(bool dark)
        {
            try
            {
                if (dark)
                {
                    int val = 1;
                    int hr = DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref val, sizeof(int));
                    // Win10 1809 之前属性号是 19；20/21 是新号。老系统上只试 20
                    // 会失败且不回退 —— 标题栏深浅就跟主题不同步了。
                    if (hr != 0)
                        DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, ref val, sizeof(int));
                }
                else
                {
                    int val = 0;
                    int hr = DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref val, sizeof(int));
                    if (hr != 0)
                        DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, ref val, sizeof(int));
                }
            }
            catch { }
        }

        // ---------------- 设备初始化（后台，分层加载） ----------------

        private void BootDevice()
        {
            Thread th = new Thread(new ThreadStart(delegate()
            {
                // ---- 第一层：轻量拿设备号（快，<1s），先显示出来 ----
                // 完整 InitEnv 里 AutoRoot/Probe/LoadDeviceInfo 会做多次 adb shell
                // 往返，累计好几秒。这段时间用户看到的是"设备号->空白"。
                // 所以先只跑一次 adb devices 拿到序列号，立即推给界面，
                // 用户一秒内就能看到"连上了哪台设备"。
                try
                {
                    string so = "", se = "";
                    int rc = App.AdbCall(new List<string> { "devices" }, out so, out se);
                    if (rc == 0)
                    {
                        // 解析 devices 输出，找 "device" 状态的序列号
                        string firstDev = "";
                        foreach (string line in so.Split('\n'))
                        {
                            string t = line.Trim();
                            if (t.EndsWith("\tdevice") || t.EndsWith(" device"))
                            {
                                int sp = t.IndexOf('\t');
                                if (sp < 0) sp = t.IndexOf(' ');
                                if (sp > 0) { firstDev = t.Substring(0, sp).Trim(); break; }
                            }
                        }
                        if (firstDev.Length > 0)
                        {
                            FinishInvoke(delegate
                            {
                                PushStatusEarly(firstDev);
                            });
                        }
                        else
                        {
                            // T4（2026-11-19）：无设备时原来一条 status 都不推，
                            // 前端只能干等 hideSplash 的兜底定时器（8 秒→5 秒也太久）。
                            // 这里立刻推一条 offline，前端 setStatus 会走 hideSplash，
                            // 实测 <1.5 秒进界面。
                            // 注意：_online=false 会把指令按钮置灰 —— 这是**正确行为**，
                            // 无设备本来就不该能操作，不是功能回退。
                            FinishInvoke(delegate
                            {
                                try
                                {
                                    // 就绪判断：BootDevice 可能早于 WebView2 初始化跑完，
                                    // 此时 _web/CoreWebView2 还是 null —— 直接 Post 会抛 NRE
                                    // （窗口冒烟的"无新增错误日志"就是这么抓到的）。
                                    // 没就绪就跳过：前端还有 5 秒兜底定时器，不会卡住。
                                    if (_web == null || _web.CoreWebView2 == null) return;
                                    PushOnUi(
                                        "{\"kind\":\"status\",\"dev\":\"\",\"online\":false,"
                                        + "\"soc\":\"\",\"res\":\"\",\"dir\":\"\",\"rooted\":null,"
                                        + "\"msg\":\"未检测到设备\"}");
                                }
                                catch (Exception ex) { GuiEntry.Dump("PushStatusEmpty", ex); }
                            });
                        }
                    }
                }
                catch { }

                // ---- 第二层：完整初始化（慢，后台跑完再补全 SOC/目录） ----
                bool ok = false;
                try { ok = App.InitEnv(); }
                catch (Exception ex) { GuiEntry.Dump("InitEnv", ex); ok = false; }

                if (!ok) App.OFFLINE = true;

                // 问题3：连上设备后先探一次 root 状态，让顶栏按钮一次就显示正确颜色。
                // 放在 InitEnv 之后（要有 CUR/OFFLINE 才判得准），后台线程里做，
                // 最坏 3 次 shell 往返（~0.5s），用户看不到卡顿。
                if (ok)
                {
                    try { App.RootProbe(); }
                    catch (Exception ex) { GuiEntry.Dump("RootProbe", ex); }
                }

                FinishInvoke(delegate { PushStatus(ok, 0, null); });

                // adb root 会让 adbd 重启，设备会消失 1~3 秒。如果 RootProbe 正好
                // 落在这个窗口里，会拿到"不是 root"，徽标就一直是红的，而实际
                // 后台已经提权成功 —— 用户必须手动点一下才变绿，这就是"已连上
                // 且已 root，顶部还显示未连接/未 root"的来源。
                // 所以再补一次"等设备回来 → 重新探测 → 推状态"的收尾。
                if (ok) SettleRootState();

                // 需求4：启动时的九项车机信息**不需要**在这里再推一次。
                // InitEnv 内部已经打印过（见 Adb.InitEnv 末尾的 _carPrinted 分支），
                // 而 InstallSink() 在构造时就把 Console 接到了 GuiSink 上，
                // 所以那批行会进队列、由 _tick 在页面就绪后自动推到前台。
                // 早先这里多调了一次 PushCarInfo()，结果是界面上九项出现两遍
                // （真窗口截图一眼就能看到 "车型 181" 上下各一份）。

                // 【需求6】启动事件监听：设备上线后自动重连，不再靠轮询。
                // 放在 InitEnv 之后启动，避免和首次初始化抢 adb。
                StartDeviceWatch();
            }));
            th.IsBackground = true;
            th.Start();
        }

        // 【需求6】启动 track-devices 监听：设备上线 -> 后台自动重连。
        //
        // 与"用户手动输入 r"走完全同一条路径（RetrySoft），
        // 所以结果、输出、状态刷新都一致，不存在两套逻辑分叉。
        private void StartDeviceWatch()
        {
            try
            {
                App.DeviceWatcher.Start(
                    // 重连实现：直接调 RetrySoft。它内部会 AutoRoot + RootProbe +
                    // 重取车机信息，所以徽标和九项信息都会自动更新。
                    (App.DeviceWatcher.ReconnectFn)delegate()
                    {
                        // 自动重连的输出归槽位 0（指令输入页）。
                        // CUR_SLOT 是全局的，可能残留着上一次快捷指令的槽位号，
                        // 不重置的话自动重连的输出会跑到快捷指令的反馈窗口里去。
                        App.CUR_SLOT = 0;
                        try { App.RetrySoftForWatch(); }
                        catch { return false; }

                        // 判成功只看两件事：拿到设备号、且不在离线态。
                        // 不用 CMD_OK —— 那个值是全局的，容易被别的命令改写。
                        return (App.DEVN > 0) && !App.OFFLINE;
                    },
                    // 成功后的输出：走 Console 转发到 GUI 输出区
                    delegate(string devs)
                    {
                        try
                        {
                            Console.WriteLine();
                            Console.WriteLine("  √ 检测到设备上线，已自动重连：" + devs);
                        }
                        catch { }
                        // 重连成功后必须重推状态：离线时我们把设备号清空、root 置灰了，
                        // 这里不推的话，界面会一直停在"未连接"。
                        FinishInvoke(delegate { PushStatus(App.DEVN > 0, 0, "已重连"); });

                        // 【2026-11-13】重连成功后还要把 root 状态重新探一次。
                        // 原因：onGone 把 ROOTED 清成了 false，而重连时 AutoRoot 往往
                        // 跑在 adbd 刚重启、还没就绪的窗口里，`adb root` 会失败，
                        // 于是 PushStatus 一直推 rooted:false —— 界面就出现
                        // "已自动重连，但 root 还是红的"。
                        // SettleRootState 会等 get-state 回到 device 再探，探完推 rootdone。
                        App.Trace("watcher: 重连后复核 root（当前 ROOTED=" + App.ROOTED + "）");
                        SettleRootState();
                    },
                    // 设备全部下线：立刻把界面切回离线态（root 胶囊置灰、设备号清掉）
                    delegate()
                    {
                        // 无线调试切 tcpip 时 adbd 会重启，USB 必然瞬断一次。
                        // 那不是真断开 —— 抑制窗口内忽略，否则 root 会闪灰、
                        // 输出区还会打一行唬人的"设备已断开"。
                        if (App.WadbSuppressed())
                        {
                            try { Console.WriteLine("  · 无线调试切换中，忽略一次设备瞬断"); }
                            catch { }
                            return;
                        }
                        App.DEVN = 0;
                        App.DEVID = "";
                        App.OFFLINE = true;
                        App.ROOTED = false;
                        App.ROOT_PROBED = false;
                        App.Trace("watcher: 设备全部下线 -> 界面切离线");
                        try
                        {
                            Console.WriteLine();
                            Console.WriteLine("  ! 设备已断开，等待重新连接 …");
                        }
                        catch { }
                        FinishInvoke(delegate { PushStatus(false, 0, "设备已断开"); });
                    });
            }
            catch (Exception ex)
            {
                GuiEntry.Dump("StartDeviceWatch", ex);
            }
        }

        // 跨线程回 UI 的兜底封装（窗口可能已关闭）
        private void FinishInvoke(MethodInvoker fn)
        {
            try
            {
                if (IsHandleCreated && !IsDisposed) BeginInvoke(fn);
            }
            catch { }
        }

        // 当前是否有槽位在执行（后台任务用它避让，避免抢 RUNNING_SLOTS）
        private bool AnyBusy()
        {
            for (int i = 0; i < MAX_SLOT; i++) { if (_busy[i]) return true; }
            return false;
        }

        // 启动收尾：等 adbd 回来后再确认一次 root 状态。
        // 只在"当前判定不是 root"时才有必要 —— 已经是 root 就直接返回，
        // 避免每次启动都多跑几次 shell。
        private void SettleRootState()
        {
            Thread th = new Thread(new ThreadStart(delegate()
            {
                try
                {
                    if (App.ROOTED) return;

                    // 用户正在跑命令时不要插一脚：AdbCall 会登记 RUNNING_SLOTS[slot]，
                    // 后台探测和用户命令撞在一起会让"停止"杀错进程。
                    // 先等空闲，再逐轮探测；期间一有命令开始就整个让位。
                    for (int w = 0; w < 20 && AnyBusy(); w++) Thread.Sleep(300);
                    if (AnyBusy()) return;

                    // 最多等 ~6 秒让设备重新出现在 adb 列表里
                    for (int i = 0; i < 12; i++)
                    {
                        if (AnyBusy()) return;
                        string so = "", se = "";
                        int rc = App.AdbCall(new List<string> { "get-state" }, out so, out se);
                        if (rc == 0 && so.Trim().ToLowerInvariant().StartsWith("device")) break;
                        if (i < 11) Thread.Sleep(500);
                    }
                    if (AnyBusy()) return;

                    bool rooted = false;
                    try { rooted = App.RootProbe(); }
                    catch (Exception ex) { GuiEntry.Dump("SettleRootProbe", ex); }
                    App.Trace("settle-root: RootProbe -> " + rooted);

                    FinishInvoke(delegate
                    {
                        // 明确回一条 rootdone，页面据此把徽标切成绿/红；
                        // 再推一次完整状态，保证设备号、分辨率等也是最新的。
                        try
                        {
                            PushOnUi(
                                "{\"kind\":\"rootdone\",\"elevate\":false,\"rooted\":"
                                + (rooted ? "true" : "false") + "}");
                        }
                        catch { }
                        PushStatus(App.DEVN > 0, 0, null);
                    });
                }
                catch { }
            }));
            th.IsBackground = true;
            th.Name = "settle-root";
            th.Start();
        }

        // 早期状态：只推设备号（SOC/目录等还在加载，留空）
        private void PushStatusEarly(string devId)
        {
            try
            {
                PushOnUi(
                    "{\"kind\":\"status\",\"dev\":" + Json(devId)
                    + ",\"online\":true,\"soc\":\"\",\"res\":\"\",\"dir\":\"\",\"rooted\":null,\"msg\":\"连接中…\"}");
            }
            catch { }
        }

        // 需求4：启动连上设备后，九项车机信息由 Adb.InitEnv 直接打印，
        // 经已挂好的 GuiSink 自动流到界面 —— 这里不再额外渲染一份。
        // （曾有 PushCarInfo 在此重复推送，导致九项显示两遍，已移除。）

        // ---------------- 命令执行 ----------------

        private void SubmitCmd(string raw, int source, int slot)
        {
            if (slot < 0) slot = 0;
            if (slot >= MAX_SLOT) slot = MAX_SLOT - 1;

            /* 2026-11-24：长驻命令（monkey / logcat -f / scrcpy）走独立通道：
               不参与 0/1/2 槽的 busy 互斥，用户可以在其它槽继续发命令。 */
            bool persistCmd = IsPersistentCmd(raw);
            if (persistCmd) { slot = 0; }      // 槽位仅用于输出路由
            if (!persistCmd && _busy[slot])
            {
                // 需求9·兜底：前端已有互斥，正常到不了这里；但若竞态漏网
                // 绝不能静默丢弃，否则前端占位行会永久"执行中"、互斥锁永不释放。
                try
                {
                    PushOnUi(
                        "{\"kind\":\"end\",\"ok\":false,\"ms\":0,\"feed\":null,\"busy\":true,\"slot\":" + slot + "}");
                }
                catch { }
                return;
            }

            string cmd = App.NormalizeLead(raw.Trim());
            if (cmd.Length == 0) return;

            // 2026-11-20：无设备快判。
            //
            // 痛点：卡片不再置灰之后，无设备点下去要等 adb 自己报错；涉及初始化/
            // 重连链路的命令还会等 12~20 秒（WaitDevice 的预算），观感是"点了没反应"。
            //
            // 这里在**下发之前**用 1.2 秒问一次设备在不在，不在就直接回执失败。
            // 为什么不会影响持久化指令：持久化指令（logcat / 录制 / scrcpy 窗口）本来
            // 就要求设备在线，快判会直接放行；而 :url / :h 这些走离线白名单，压根不进
            // 这段代码。所以它只会拦"无设备 + 必须设备"的组合。
            // 注意：OfflineAllowed 只认「第一个 token」（CLI 那边是 SplitLine 后传进来的），
            // 这里传整行会把 ":url https://..." 当成未知命令，于是 :url/:cfg 全被误拦。
            string headTok = cmd;
            int spTok = cmd.IndexOf(' ');
            if (spTok > 0) headTok = cmd.Substring(0, spTok);
            if (!App.OfflineAllowed(headTok.ToLowerInvariant()) && App.DEVN == 0)
            {
                bool alive = false;
                /* 2026-11-25：缓存快判优先 —— 设备已被判定离线时立刻失败，0 毫秒。
                   原来无论状态如何都先探测 1.2 秒，设备明明不在线也要白等。 */
                if (App.DEVN == 0)
                {
                    _cmdSource[slot] = source;
                    _lastCmd[slot] = cmd;
                    PushEcho(cmd, slot);
                    PushBegin(slot);
                    App.Fail("设备不在线，命令未执行");
                    PushEnd(false, 0, slot);
                    return;
                }
                /* 2026-11-26（性能）：3 秒内刚有 adb 成功返回，就跳过 1.2 秒探测。
                   原来每条命令都白等 1.2 秒，跑 50 条就是 60 秒。
                   缓存依据是"真实成功过"，比单纯的 DEVN 计数更可靠。 */
                bool fresh = (DateTime.Now - App.LAST_OK_TS).TotalSeconds < 3.0;
                alive = fresh ? true : SafeProbe();
                if (!alive || App.DEVN == 0)
                {
                    _cmdSource[slot] = source;
                    _lastCmd[slot] = cmd;
                    PushEcho(cmd, slot);
                    PushBegin(slot);
                    App.Warn("设备未连接，命令未执行（快判 1.2 秒）");
                    App.Hint("输入 :r 重连，或 :devices 看端口");
                    PushEnd(false, 0, slot);
                    return;
                }
            }

            // 写历史（复用命令行逻辑）
            App.Hist.Add(cmd);
            if (App.Hist.Count > 500) App.Hist.RemoveAt(0);
            App.AppendHistory(cmd);

            _cmdSource[slot] = source;   // 0=指令输入页 1=快捷指令页
            _lastCmd[slot] = cmd;        // 记录命令原文，供反馈窗口展示

            // 重置"展开命令"记录，本次执行若走自定义命令会重新填上（需求4）
            App.LAST_EXPANDED = "";

            // 每次新命令都清掉"用户主动停止"标记（需求2）
            _stopRequested[slot] = false;
            App.GUISTOP = false;

            // 回显给页面
            PushEcho(cmd, slot);
            PushBegin(slot);

            if (!persistCmd) _busy[slot] = true;
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();

            _worker[slot] = new Thread(new ThreadStart(delegate()
            {
                // 需求1：标记当前 worker 线程的槽位，GuiSink 据此给输出行打槽位标记
                App.CUR_SLOT = slot;
                App.PERSIST_CHANNEL = persistCmd;   // 长驻命令只记独立引用，不占槽位表

                bool ok = true;
                try
                {
                    App.OK_N = 0; App.FAIL_N = 0;
                    App.DispatchChecked(cmd);
                    ok = App.CMD_OK;
                    // 语义优先：有 √ 且无 × 就是成功，不受最后一条子命令退出码影响
                    if (!ok && App.FAIL_N == 0 && App.OK_N > 0) ok = true;
                }
                catch (Exception ex)
                {
                    ok = false;
                    try { Console.WriteLine("  \u00D7 内部错误：" + ex.Message); } catch { }
                }

                sw.Stop();
                long ms = sw.ElapsedMilliseconds;

                try
                {
                    BeginInvoke((MethodInvoker)delegate { PushEnd(ok, ms, slot); });
                }
                catch
                {
                    _busy[slot] = false;
                }
            }));
            _worker[slot].IsBackground = true;
            _worker[slot].SetApartmentState(ApartmentState.STA);
            _worker[slot].Start();
        }

        private void StopWorker(int slot)
        {
            if (slot < 0) slot = 0;
            if (slot >= MAX_SLOT) slot = MAX_SLOT - 1;
            _stopRequested[slot] = true;
            // 长等待命令（如 :sxlog 等设备重启 60s）靠这个标志提前退出，
            // kill adb 进程对纯 sleep 轮询没有用。
            App.GUISTOP = true;
            // 截帧录屏：置停止标志（不是 kill 进程），循环退出后自动编码。
            // 必须按槽位判断 —— 全局标志会把别的槽正在录的也一起停掉。
            if (App.REC_GRAB_RUNNING[slot])
            {
                App.StopRecGrab(slot);
                return;
            }
            // 只杀本槽的 adb 进程。原来杀 App.RUNNING（全局单例），
            // 结果点 A 槽的停止可能杀掉 B 槽正在跑的命令。
            /* 2026-11-27（D16）：长驻命令（monkey / logcat -f / scrcpy-server）走
               PERSIST_CHANNEL，不在槽位表里；KillRunning 已补槽位兜底，
               这里再杀一次全局单例，覆盖"没登记到槽位"的老路径。 */
            try
            {
                if (App.PERSIST_RUNNING != null && !App.PERSIST_RUNNING.HasExited)
                    App.PERSIST_RUNNING.Kill();
            }
            catch { }

            if (!App.KillRunning(slot))
            {
                // 兜底：个别路径（如后台探测）没登记到槽位表，仍按全局引用收尾
                try
                {
                    if (App.RUNNING != null && !App.RUNNING.HasExited) App.RUNNING.Kill();
                }
                catch { }
            }
        }

        private void PushEcho(string cmd, int slot)
        {
            try
            {
                PushOnUi(
                    "{\"kind\":\"echo\",\"src\":" + _cmdSource[slot]
                    + ",\"slot\":" + slot
                    + ",\"data\":" + Json(cmd) + "}");
            }
            catch { }
        }

        private void PushBegin(int slot)
        {
            try { PushOnUi("{\"kind\":\"begin\",\"slot\":" + slot + "}"); }
            catch { }
        }

        /* 2026-11-25：清掉设备侧的长驻进程。
           根因确认：monkey 是以 `app_process ... &` 拉起的后台进程，
           PC 端 adb 客户端退出不会让它结束 —— 于是"界面停了、车机还在点".
           停止按钮必须同时管住两端，否则用户以为停了、实际在跑。 */
        private void KillDeviceSidePersistent()
        {
            Thread th = new Thread(new ThreadStart(delegate()
            {
                try
                {
                    string o = "", e = "", cnt = "", e2 = "";
                    App.AdbCallQuiet(new List<string> { "shell",
                        "pkill -f com.android.commands.monkey; pkill -f 'logcat -f'; "
                      + "pkill -f scrcpy-server; pkill -f app_process" },
                        out o, out e);
                    // 复查一次，把真实结果告诉用户（不猜）
                    App.AdbCallQuiet(new List<string> { "shell",
                        "ps -A -o PID,NAME | grep -c 'commands.monkey'" },
                        out cnt, out e2);
                    int n = 0; int.TryParse((cnt ?? "").Trim(), out n);
                    if (n > 0) { App.Warn("设备侧仍有 " + n + " 个 monkey 进程未退出（可能无权限杀）"); }
                    else { App.Ok("设备侧长驻进程已清理"); }
                }
                catch (Exception ex) { GuiEntry.Dump("KillDeviceSidePersistent", ex); }
            }));
            th.IsBackground = true;
            th.Start();
        }

        /// <summary>是否为长驻命令（会持续运行到用户停止）。</summary>
        private static bool IsPersistentCmd(string raw)
        {
            string t = (raw ?? "").ToLowerInvariant();
            if (t.Length == 0) return false;
            return t.Contains("com.android.commands.monkey")
                || t.Contains("monkey ")
                || t.Contains("logcat -f")
                || t.Contains("scrcpy-server")
                || t.Contains("app_process");
        }

        private void PushEnd(bool ok, long ms, int slot)
        {
            _busy[slot] = false;

            // 输出可能还没刷完
            PumpOutput();

            try
            {
                string feed = "null";
                if (_cmdSource[slot] == 1)
                {
                    // 展示"实际执行的命令"：优先用展开后的完整命令（需求4）
                    string shown = string.IsNullOrEmpty(App.LAST_EXPANDED)
                        ? lastCmd(slot) : App.LAST_EXPANDED;
                    feed = "{\"time\":\"" + DateTime.Now.ToString("HH:mm:ss")
                         + "\",\"cmd\":" + Json(shown)
                         + ",\"ok\":" + (ok ? "true" : "false")
                         + ",\"ms\":" + ms + "}";
                }
                PushOnUi(
                    "{\"kind\":\"end\",\"ok\":" + (ok ? "true" : "false")
                    + ",\"ms\":" + ms + ",\"feed\":" + feed + ",\"slot\":" + slot
                    // ★ 2026-11-22（第 15 批）：end 消息必须带 src。
                    //
                    // 页面的收尾逻辑全是按 src 分派的（case 'end' 里一长串
                    // "if (msg.src === N)"）。之前这里没带 src，导致
                    // msg.src 是 undefined，**所有 src 专用收尾一律不触发**：
                    //   src=20 诊断页连通性 → 永远停在"采集超时"
                    //   src=13 Fastbot 运行结束 → fbEnd 不调用
                    //   src=4  Monkey 结束 → mkEnd 不调用
                    //   src=10/11/14/15 Fastbot 各步收尾
                    // 这些功能看起来"能用"是因为有别的兜底路径；
                    // 但连通性没有兜底，所以直接暴露成"一直空着"。
                    + ",\"src\":" + _cmdSource[slot] + "}");
            }
            catch { }

            PushStatus(true, ms, ok ? "完成" : "失败");
        }

        private string lastCmd(int slot)
        {
            if (slot < 0 || slot >= MAX_SLOT) return "";
            return _lastCmd[slot];
        }

        // ---------------- 状态推送 ----------------

        // 把主题写回 ini（只改 theme= 那一行，其它原样保留）。
        // 没有 ini 文件（单 exe 目录）或没有这个键时什么都不做 —— 不新建、不破坏。
        /* ★ 2026-11-23（第 26 批）：保存 ini 必须和 LoadIni 用**同一个**目录解析。
           原来写的是 AppDomain.BaseDirectory（单文件下可能是临时解压目录），
           而读取走 Program.ExeDir()（真实 exe 目录）—— 写 A 读 B，
           表现就是"设置保存了但重启永远读不到"。 */
        private static string AppGlobalExeDir()
        {
            /* 逻辑与 Program.ExeDir() **保持一致**（这里是独立实现，
               因为 GUI 的编译单元里不包含 Program，直接引用会 CS0234）：
               优先 MainModule.FileName（真实 exe 路径），最后才回退 BaseDirectory。 */
            try
            {
                string mm = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
                if (!string.IsNullOrEmpty(mm)) return Path.GetDirectoryName(mm);
            }
            catch { }
            try
            {
                string d = Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location);
                if (!string.IsNullOrEmpty(d)) return d;
            }
            catch { }
            return AppDomain.CurrentDomain.BaseDirectory;
        }

        private static void SaveThemePreference(string theme)
        {
            try
            {
                string p = Path.Combine(AppGlobalExeDir(), "adb_log_export.ini");
                if (!File.Exists(p)) return;
                string[] lines = File.ReadAllLines(p);
                bool found = false;
                for (int i = 0; i < lines.Length; i++)
                {
                    if (lines[i].TrimStart().StartsWith("theme=", StringComparison.OrdinalIgnoreCase))
                    {
                        lines[i] = "theme=" + theme;
                        found = true;
                        break;
                    }
                }
                if (found) File.WriteAllLines(p, lines, new UTF8Encoding(false));
            }
            catch (Exception ex) { App.Trace("theme: 保存失败 " + ex.Message); }
        }

        // 2026-11-15：强调色写回 ini 的 accent=。旧 ini 没有这个键时追加一行，
        // 不新建文件、不破坏其它键；找不到 ini（单 exe 目录）就静默跳过。
        private static void SaveAccentPreference(string accent)
        {
            try
            {
                string p = Path.Combine(AppGlobalExeDir(), "adb_log_export.ini");
                // A17：原来这里 ini 不存在就直接 return —— 单 exe 目录本来就可能没有
                // 配置文件，于是"选了颜色但没落盘"，重启又是默认色。改成没有就新建。
                string[] lines = File.Exists(p) ? File.ReadAllLines(p) : new string[0];
                bool found = false;
                for (int i = 0; i < lines.Length; i++)
                {
                    if (lines[i].TrimStart().StartsWith("accent=", StringComparison.OrdinalIgnoreCase))
                    {
                        lines[i] = "accent=" + accent;
                        found = true;
                        break;
                    }
                }
                if (!found)
                {
                    List<string> list = new List<string>(lines);
                    list.Add("accent=" + accent);
                    lines = list.ToArray();
                }
                File.WriteAllLines(p, lines, new UTF8Encoding(false));
            }
            catch (Exception ex) { App.Trace("accent: 保存失败 " + ex.Message); }
        }

        // 通用 ini 键写入：只改那一行，其它原样保留；没有这个键就追加。
        // 不新建 ini（单 exe 目录本来就没有配置文件，凭空造一个反而是垃圾）。
        /// <summary>给页面发一条 toast（不打断当前输出）。</summary>
        private void PostToast(bool ok, string text)
        {
            try
            {
                PushOnUi(
                    "{\"kind\":\"toast\",\"ok\":" + (ok ? "true" : "false")
                    + ",\"text\":\"" + (text ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"")
                        .Replace("\r", "").Replace("\n", " ") + "\"}");
            }
            catch { }
        }

        // 2026-11-22：把定时任务状态推给页面。
        // 单独一个方法是因为有 4 个入口要推（启动/暂停/恢复/停止/轮询），
        // 写五遍 JSON 拼接必然有一处漏字段。
        private void PushAutoState(string err)
        {
            try
            {
                string state = "idle";
                if (AutoTask.Running) state = AutoTask.Paused ? "paused" : "running";
                if (err != null && err.Length > 0) state = "error";

                StringBuilder sb = new StringBuilder();
                sb.Append("{\"kind\":\"autostate\"")
                  .Append(",\"state\":").Append(Json(state))
                  .Append(",\"mode\":").Append(AutoTask.CurMode)
                  .Append(",\"minutes\":").Append(AutoTask.IntervalMin)
                  .Append(",\"round\":").Append(AutoTask.Round)
                  .Append(",\"remain\":").Append(AutoTask.RemainSec)
                  .Append(",\"dir\":").Append(Json(AutoTask.LastDir == null ? "" : AutoTask.LastDir));
                if (err != null && err.Length > 0) sb.Append(",\"err\":").Append(Json(err));
                sb.Append('}');

                PushOnUi(sb.ToString());
            }
            catch { }
        }

        // 2026-11-22（第 16 批）：把仪表通道状态推给页面。
        // text/lv 可选：用来在页面日志区追一行说明。
        // detected 可选：自动识别出的芯片 key。
        // 异常摘要：只留首句
        private static string BriefMsg(Exception ex)
        {
            string m = (ex == null || ex.Message == null) ? "未知" : ex.Message;
            int i = m.IndexOf('\n');
            if (i > 0) m = m.Substring(0, i);
            if (m.Length > 80) m = m.Substring(0, 80) + "…";
            return m;
        }

        private void PushClusterState(string text, string lv, string detected)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.Append("{\"kind\":\"clustate\"")
                  .Append(",\"logged\":").Append(App.CLU_LOGGED ? "true" : "false")
                  .Append(",\"chip\":").Append(Json(App.CLU_CHIP == null ? "" : App.CLU_CHIP))
                  .Append(",\"err\":").Append(Json(App.CLU_ERR == null ? "" : App.CLU_ERR))
                  .Append(",\"host\":").Append(Json(App.ReadClusterIni("clu_host", "")))
                  .Append(",\"user\":").Append(Json(App.ReadClusterIni("clu_user", "")))
                  .Append(",\"skip\":").Append(App.CLU_SKIP ? "true" : "false");
                if (!string.IsNullOrEmpty(text))
                {
                    sb.Append(",\"text\":").Append(Json(text));
                    sb.Append(",\"lv\":").Append(Json(lv == null ? "" : lv));
                }
                if (!string.IsNullOrEmpty(detected))
                    sb.Append(",\"detected\":").Append(Json(detected));
                sb.Append('}');
                PushOnUi(sb.ToString());
            }
            catch { }
        }

        // 2026-11-22：Fastbot 部署结果回传。
        // 单独一条 kind=fbdeploydone，而不是复用 toast —— 页面要根据 ok 更新
        // 部署状态徽标和按钮，需要结构化字段，不只是提示文案。
        /// <summary>提示用户并打开文件夹（拉取报告后用）。</summary>
        /// <summary>把 snapshot.log 解析成 CSV + 一个纯 SVG 折线图（离线可看）。</summary>
        private void BuildSnapshotSummary()
        {
            string dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                "logcat", DateTime.Now.ToString("yyyy-MM-dd"));
            string src = System.IO.Path.Combine(dir, "snapshot.log");
            if (!System.IO.File.Exists(src)) { PostToast(false, "还没有快照数据"); return; }

            string[] lines = System.IO.File.ReadAllLines(src, System.Text.Encoding.UTF8);
            var times = new List<string>();
            var memMB = new List<int>();
            var load1 = new List<double>();
            var topName = new List<string>();
            var topCpu = new List<int>();

            int curMem = -1; double curLoad = -1; string curTop = ""; int curCpu = -1; string curT = "";
            for (int i = 0; i < lines.Length; i++)
            {
                string ln = lines[i];
                if (ln.StartsWith("["))
                {
                    // 新的一段开始：先把上一条收掉
                    if (curT.Length > 0) { times.Add(curT); memMB.Add(curMem); load1.Add(curLoad); topName.Add(curTop); topCpu.Add(curCpu); }
                    int rb = ln.IndexOf(']');
                    curT = rb > 1 ? ln.Substring(1, rb - 1) : "";
                    curMem = -1; curLoad = -1; curTop = ""; curCpu = -1;
                    continue;
                }
                string t2 = ln.Trim();
                if (t2.Length == 0 || t2.StartsWith("=====") || t2.StartsWith("---")) continue;
                if (t2.StartsWith("MemAvailable"))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(t2, @"(\d+)");
                    if (m.Success) curMem = (int)(long.Parse(m.Groups[1].Value) / 1024);
                    continue;
                }
                if (System.Text.RegularExpressions.Regex.IsMatch(t2, @"^\d+\.\d+\s+\d+\.\d+"))
                {
                    double lv; if (double.TryParse(t2.Split(' ')[0], out lv)) curLoad = lv;
                    continue;
                }
                var pm = System.Text.RegularExpressions.Regex.Match(t2, @"^(\d+)%\s+(\S+)");
                if (pm.Success && curTop.Length == 0)
                {
                    int cpu; if (int.TryParse(pm.Groups[1].Value, out cpu)) curCpu = cpu;
                    curTop = pm.Groups[2].Value;
                }
            }
            if (curT.Length > 0) { times.Add(curT); memMB.Add(curMem); load1.Add(curLoad); topName.Add(curTop); topCpu.Add(curCpu); }
            if (times.Count == 0) { PostToast(false, "快照里没有可用数据"); return; }

            // CSV
            var csv = new StringBuilder();
            csv.AppendLine("时间,可用内存MB,负载1分钟,CPU最高进程,其占用%");
            for (int i = 0; i < times.Count; i++)
                csv.AppendLine(string.Join(",", new string[] {
                    times[i], memMB[i].ToString(), load1[i].ToString("0.00"),
                    topName[i], topCpu[i].ToString() }));
            string csvPath = System.IO.Path.Combine(dir, "summary.csv");
            System.IO.File.WriteAllText(csvPath, csv.ToString(), System.Text.Encoding.UTF8);

            // 折线图（SVG，纯文本，双击即可看）
            int W = 900, H = 360, pad = 44;
            int maxMem = 1; for (int i = 0; i < memMB.Count; i++) if (memMB[i] > maxMem) maxMem = memMB[i];
            int maxCpu = 1; for (int i = 0; i < topCpu.Count; i++) if (topCpu[i] > maxCpu) maxCpu = topCpu[i];
            var svg = new StringBuilder();
            svg.Append("<html><meta charset='utf-8'><body style='background:#111;color:#ddd;font:13px sans-serif'>");
            svg.Append("<h3>内存 / CPU 快照曲线（" + times.Count + " 个采样点）</h3>");
            svg.Append("<svg width='" + W + "' height='" + H + "' style='background:#1b1b1b;border:1px solid #333'>");
            svg.Append("<text x='8' y='16' fill='#8ab4f8'>可用内存(MB)</text>");
            svg.Append("<text x='" + (W - 120) + "' y='16' fill='#f28b82'>最高进程CPU(%)</text>");
            Func<int, int, int, int> px = delegate(int i, int n, int mx)
            {
                if (n <= 1) return pad;
                return pad + (int)((double)i * (W - pad * 2) / (n - 1));
            };
            Func<int, int, int> pyMem = delegate(int v, int mx) { return H - pad - (int)((double)v * (H - pad * 2) / Math.Max(1, mx)); };
            Func<int, int, int> pyCpu = delegate(int v, int mx) { return H - pad - (int)((double)v * (H - pad * 2) / Math.Max(1, mx)); };
            svg.Append("<polyline fill='none' stroke='#8ab4f8' stroke-width='2' points='");
            for (int i = 0; i < memMB.Count; i++) svg.Append(px(i, memMB.Count, 0) + "," + pyMem(memMB[i], maxMem) + " ");
            svg.Append("'/>");
            svg.Append("<polyline fill='none' stroke='#f28b82' stroke-width='2' points='");
            for (int i = 0; i < topCpu.Count; i++) svg.Append(px(i, topCpu.Count, 0) + "," + pyCpu(topCpu[i], maxCpu) + " ");
            svg.Append("'/></svg>");
            svg.Append("<p>数据文件：" + csvPath + "</p></body></html>");
            string htmlPath = System.IO.Path.Combine(dir, "summary.html");
            System.IO.File.WriteAllText(htmlPath, svg.ToString(), System.Text.Encoding.UTF8);

            PostToast(true, "汇总完成：" + dir);
            try { System.Diagnostics.Process.Start(htmlPath); } catch { }
        }

        private void PortToastAndOpen(bool ok, string msg, string folder)
        {
            try { PostToast(ok, msg); } catch { }
            try
            {
                if (ok && System.IO.Directory.Exists(folder))
                    System.Diagnostics.Process.Start("explorer.exe", "\"" + folder + "\"");
            }
            catch { }
        }

        /// <summary>返回命令的 stdout（RunAdbRawEx 只给 stderr）。</summary>
        private static string RunAdbRawExOut(string adbArgs)
        {
            try
            {
                string adb = App.ADB;
                if (string.IsNullOrEmpty(adb)) adb = "adb";
                string serial = App.SERIAL;
                string full = "\"" + adb + "\"";
                if (!string.IsNullOrEmpty(serial)) full += " -s " + serial;
                full += " " + adbArgs;

                var psi = new ProcessStartInfo();
                psi.FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
                psi.Arguments = "/s /c \"" + full + "\"";
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (var p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    if (!p.WaitForExit(30000)) { try { p.Kill(); } catch { } }
                    return o ?? "";
                }
            }
            catch { return ""; }
        }

        /// <summary>本地文件 MD5（小写十六进制）。</summary>
        private static string Md5Of(string path)
        {
            try
            {
                using (var md5 = System.Security.Cryptography.MD5.Create())
                using (var fs = System.IO.File.OpenRead(path))
                {
                    byte[] h = md5.ComputeHash(fs);
                    var sb = new StringBuilder();
                    for (int i = 0; i < h.Length; i++) sb.Append(h[i].ToString("x2"));
                    return sb.ToString();
                }
            }
            catch { return ""; }
        }

        private void PostDeployResult(bool ok, string text)
        {
            try
            {
                PushOnUi(
                    "{\"kind\":\"fbdeploydone\",\"ok\":" + (ok ? "true" : "false")
                    + ",\"text\":\"" + (text ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"")
                        .Replace("\r", "").Replace("\n", " ") + "\"}");
            }
            catch { }
        }

        // 2026-11-22：执行一条 adb 子命令并返回是否成功。
        // 只给 Fastbot 部署用（push / mkdir），不走上层的输出路由 ——
        // 部署是两个大文件传输，把过程打到终端页反而干扰用户。
        private static bool RunAdbRaw(string adbArgs)
        {
            string err;
            return RunAdbRawEx(adbArgs, out err);
        }

        /// <summary>
        /// 跑一条 adb 命令，返回是否成功，并把 adb 的报错带出来。
        ///
        /// 2026-11-23 重写，修两个真问题：
        ///  1) 原来先 ReadToEnd(StandardError) 再读 StandardOutput —— 两个管道
        ///     都是阻塞读，谁先写满谁就把对方卡死；adb push 的进度条是写 stderr 的，
        ///     大文件时会一直读不完，最后 60 秒超时、表现为"部署失败"。
        ///     现在两个流都异步读，再等退出。
        ///  2) 原来只返回 bool，失败时调用方只能说"推送失败 xxx.jar"，
        ///     用户完全不知道是设备没连、路径没权限还是 adb 找不到。
        ///     现在返回 stderr 文本，失败原因会显示在页面上。
        /// </summary>
        
        /// <summary>按空格切分，支持双引号包裹（引号内的空格不切）。解析异常返回 null → 调用方回退 cmd 路径。</summary>
        private static List<string> SplitArgs(string s)
        {
            if (s == null) return null;
            List<string> outp = new List<string>();
            StringBuilder cur = new StringBuilder();
            bool inQ = false;
            for (int k = 0; k < s.Length; k++)
            {
                char c = s[k];
                if (c == '"') { inQ = !inQ; continue; }
                if (!inQ && (c == ' ' || c == '\t'))
                {
                    if (cur.Length > 0) { outp.Add(cur.ToString()); cur.Length = 0; }
                    continue;
                }
                cur.Append(c);
            }
            if (inQ) return null;                       // 引号不配对
            if (cur.Length > 0) outp.Add(cur.ToString());
            return outp;
        }

// 2026-11-26（W-11-2/R8）：参数用 List 传，不拼字符串。
// 路径里的空格/引号/& 由 CreateProcess 原样传递，避免手工加引号出错。
        /* 2026-11-26：探测封装，异常一律视为不可用（不让探测本身抛出去） */
        private static bool SafeProbe()
        {
            try { return App.Rec.WaitDevice(1200, false, false); }
            catch { return false; }
        }

private static bool RunAdbArgv(List<string> argv, out string errText)
{
    errText = "";
    if (argv == null || argv.Count == 0) { errText = "空命令"; return false; }
    string o = "", e = "";
    int rc = App.AdbCall(argv, out o, out e);
    if (rc == 0) return true;
    errText = ((e ?? "") + (o ?? "")).Trim();
    if (errText.Length == 0) errText = "命令失败（rc=" + rc + "）";
    return false;
}

private static bool RunAdbRawEx(string adbArgs, out string errText)
        {
            errText = "";

            /* 2026-11-25（B5-2）：不含 shell 元字符的命令，直接走 AdbCall（CreateProcess）。
               省掉 cmd.exe 那一层（实测每条约 20~40ms），且参数不需要我们自己拼引号。
               含 > < | & ^ % 的命令仍走 cmd —— 那些是 shell 语义，CreateProcess 表达不了。 */
            /* 2026-11-26（W-11/R9）：只有真正的 shell 语义才进外壳。
               原来把 & ^ % 也算"必须走外壳"，结果是含 & 的路径被当命令拼接执行
               —— 既是注入面，也容易把文件名切坏。
               现在：> < | 走外壳；& ^ % 交给 argv 原样传递（CreateProcess 不做解释）。 */
            bool needShell = false;
            foreach (char ch in (adbArgs ?? ""))
            {
                if (ch == '>' || ch == '<' || ch == '|')
                { needShell = true; break; }
            }
            if (!needShell)
            {
                List<string> argv = SplitArgs(adbArgs);
                if (argv != null && argv.Count > 0 && argv[0].ToLowerInvariant() == "adb")
                    argv.RemoveAt(0);
                if (argv != null && argv.Count > 0 && argv[0] == "-s") { argv = null; }   // 调用方自带 -s，交给老路径
                if (argv != null && argv.Count > 0)
                {
                    string o2 = "", e2 = "";
                    int rc2 = App.AdbCall(argv, out o2, out e2);
                    if (rc2 == 0) return true;
                    errText = ((e2 ?? "") + (o2 ?? "")).Trim();
                    if (errText.Length == 0) errText = "命令失败（rc=" + rc2 + "）";
                    return false;
                }
            }

            errText = "";
            try
            {
                string adb = App.ADB;
                if (string.IsNullOrEmpty(adb)) adb = "adb";

                /* 2026-11-25（B5 第一步）：设备号解析对齐 BuildPsi。
                   原来只认 ini 的 SERIAL：没填就不带 -s（多设备必报错），
                   填了但设备已换（SERIAL_OK=false）则报 not found。 */
                // 2026-11-26（W-03）：改调统一出口，不再本地复制白名单
                string serial = App.PickSerialFor(adbArgs);
                string full = "\"" + adb + "\"";
                if (!string.IsNullOrEmpty(serial))
                    full += " -s " + serial;
                full += " " + adbArgs;

                var psi = new ProcessStartInfo();
                psi.FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
                psi.Arguments = "/s /c \"" + full + "\"";
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;

                using (var p = Process.Start(psi))
                {
                    var outBuf = new StringBuilder();
                    var errBuf = new StringBuilder();
                    p.OutputDataReceived += delegate(object o, DataReceivedEventArgs e)
                    { if (e.Data != null) { lock (outBuf) outBuf.AppendLine(e.Data); } };
                    p.ErrorDataReceived += delegate(object o, DataReceivedEventArgs e)
                    { if (e.Data != null) { lock (errBuf) errBuf.AppendLine(e.Data); } };
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();

                    if (!p.WaitForExit(60000))
                    {
                        try { p.Kill(); } catch { }
                        errText = "超时 60 秒";
                        return false;
                    }
                    p.WaitForExit();      // 确保异步读取收尾
                    string e2 = errBuf.ToString().Trim();
                    if (e2.Length > 0) errText = e2;
                    return p.ExitCode == 0;
                }
            }
            catch (Exception ex)
            {
                errText = ex.Message;
                return false;
            }
        }

        // 2026-11-22：读 ini 的单键值（SaveIniKey 只写不读，这里补读）。
        // 找不到文件/找不到键都返回空串，调用方按"没有配置"处理。
        private static string ReadIniKey(string key)
        {
            try
            {
                string p = Path.Combine(AppGlobalExeDir(), "adb_log_export.ini");
                if (!File.Exists(p)) return "";
                foreach (string line in File.ReadAllLines(p))
                {
                    string t = line.TrimStart();
                    if (t.StartsWith("#") || t.StartsWith(";")) continue;
                    if (t.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase))
                        return t.Substring(key.Length + 1);
                }
            }
            catch { }
            return "";
        }

        // ==================== 2026-11-30：设置里的"路径"三项 ====================
        // 导出根目录 / 日志保留天数 / adb 路径。都存在 ini 里，重启保持。

        private static string EffectiveExportRoot()
        {
            string root = App.EXPORT_ROOT;
            if (!string.IsNullOrEmpty(root) && Directory.Exists(root)) return root;
            return System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "logcat");
        }

        // 注意：PushOnUi 是实例方法，这里不能标 static
        private void PushPathInfo()
        {
            try
            {
                PushOnUi("{\"kind\":\"pathinfo\""
                         + ",\"root\":" + Json(EffectiveExportRoot())
                         + ",\"rootCustom\":" + (string.IsNullOrEmpty(App.EXPORT_ROOT) ? "false" : "true")
                         + ",\"keep\":" + App.LOG_KEEP_DAYS
                         + ",\"adb\":" + Json(App.ADB == null ? "" : App.ADB)
                         + ",\"src\":" + Json(App.ADB_SOURCE == null ? "" : App.ADB_SOURCE)
                         + "}");
            }
            catch (Exception ex) { GuiEntry.Dump("PushPathInfo", ex); }
        }

        private static bool _logCleaned = false;
        private static void CleanOldLogsOnce()
        {
            if (_logCleaned) return;
            _logCleaned = true;
            if (App.LOG_KEEP_DAYS > 0) CleanOldLogs(App.LOG_KEEP_DAYS);
        }

        /// <summary>删掉导出根目录下早于 days 天的日期目录。只认 yyyy-MM-dd 名字，别的东西一律不碰。</summary>
        private static int CleanOldLogs(int days)
        {
            if (days <= 0) return 0;
            int n = 0;
            try
            {
                string root = EffectiveExportRoot();
                if (!Directory.Exists(root)) return 0;
                DateTime today = DateTime.Today;
                foreach (string d in Directory.GetDirectories(root))
                {
                    string name = System.IO.Path.GetFileName(d);
                    if (name.Length != 10) continue;
                    DateTime dt;
                    if (!DateTime.TryParse(name, out dt)) continue;
                    if ((today - dt.Date).TotalDays < days) continue;
                    try { Directory.Delete(d, true); n++; } catch { }
                }
            }
            catch (Exception ex) { GuiEntry.Dump("CleanOldLogs", ex); }
            return n;
        }

        private static void SaveIniKey(string key, string val)
        {
            try
            {
                string p = Path.Combine(AppGlobalExeDir(), "adb_log_export.ini");
                if (!File.Exists(p)) return;
                string[] lines = File.ReadAllLines(p);
                bool found = false;
                for (int i = 0; i < lines.Length; i++)
                {
                    if (lines[i].TrimStart().StartsWith(key + "=", StringComparison.OrdinalIgnoreCase))
                    {
                        lines[i] = key + "=" + val;
                        found = true;
                        break;
                    }
                }
                if (!found)
                {
                    List<string> list = new List<string>(lines);
                    list.Add(key + "=" + val);
                    lines = list.ToArray();
                }
                File.WriteAllLines(p, lines, new UTF8Encoding(false));
            }
            catch (Exception ex) { App.Trace(key + ": 保存失败 " + ex.Message); }
        }

        // ================= 文本编辑器：本地文件读写（2026-11-15） =================
        // 为什么要走 C# 而不是浏览器的 File API：
        //   页面是内嵌的，没有"打开/另存为"的系统对话框；而且编码（GBK）和
        //   换行符（CRLF/LF）必须原样保留 —— 用户拿它改 ini / 脚本，编码一乱
        //   就等于把这个文件改坏了。
        // 版本水印用：把文件时间压成 "MM-dd HH:mm"。
        // 用文件时间而不是编译期常量 —— 现场要判断的是"这个 exe / 这份 ui.html
        // 到底是哪一次产出的"，文件时间最直观，也不需要改两个 bat 去传宏。
        private static string StampOf(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return "";
                return File.GetLastWriteTime(path).ToString("MM-dd HH:mm");
            }
            catch { return ""; }
        }

        private static string B64(string s)
        {            try { return Convert.ToBase64String(Encoding.UTF8.GetBytes(s == null ? "" : s)); }
            catch { return ""; }
        }

        private static string FromB64(string s)
        {
            try { return Encoding.UTF8.GetString(Convert.FromBase64String(s == null ? "" : s)); }
            catch { return ""; }
        }

        private const int TEXT_MAX = 8 * 1024 * 1024;   // 2026-11-26：2MB → 8MB（日志常超 2MB），超出截断并置为只读

        private void RunTextOpen()
        {
            RunTextOpen(null, null, null);
        }

        /* 2026-11-26（对齐 Notepad++「使用 XX 编码重新打开」）：
           forcedEnc 非空 = 只改解码方式，不碰文件字节；path 非空 = 直接重读该文件。 */
        private void RunTextOpen(string forcedEnc, string reopenPath, string reopenName)
        {
            string path = "";
            bool hasPath = !string.IsNullOrEmpty(reopenPath);
            bool forced = hasPath && !string.IsNullOrEmpty(forcedEnc);
            if (hasPath)
            {
                // 2026-11-26（会话恢复）：给了路径就直接读；enc 为空则走自动探测
                path = reopenPath;
                string fe2 = forced ? forcedEnc : null;
                Thread th0 = new Thread(new ThreadStart(delegate { ReadTextFile(path, fe2); }));
                th0.IsBackground = true; th0.Start();
                return;
            }
            try
            {
                /* 2026-11-29（任务4）：两处健壮性
                   ① RestoreDirectory：对话框回到上次打开的目录。
                      之前每次都从默认目录开始，用户以为"打不开上次的文件"。
                   ② 弹窗前先把主窗体提到前台。WebView2 的消息可能到达时窗口
                      不在前台，个别多屏/高 DPI 环境下模态框会出现在主窗**后面**，
                      现象就是"点打开没反应"。 */
                try { Activate(); } catch { }
                using (OpenFileDialog d = new OpenFileDialog())
                {
                    d.Title = "打开文本文件（最大 8 MB）";
                    /* 2026-11-29（用户要求）：支持更多文本格式。
                       按"日常会拿来看的文本"把常见配置/脚本/前端/后端后缀一次列全，
                       免得用户以为"不支持 json / bat"。
                       实在不在列表里的，还有「所有文件」兜底（按文本解码）。 */
                    d.Filter =
                          "文本文件|*.txt;*.log;*.md;*.csv;*.json;*.xml;*.yml;*.yaml;*.toml;"
                        + "*.ini;*.cfg;*.conf;*.properties;*.prop;*.env;*.gitignore;*.editorconfig;"
                        + "*.bat;*.cmd;*.ps1;*.vbs;*.reg;*.sh;*.gradle;"
                        + "*.java;*.kt;*.js;*.ts;*.py;*.cs;*.cpp;*.h;*.go;*.rs;*.sql;*.html;*.css;"
                        + "*.htm;*.vue;*.jsx;*.tsx;*.lua;*.php;*.rb;*.swift;*.m;*.mm"
                        + "|脚本与可执行|*.bat;*.cmd;*.ps1;*.sh;*.vbs"
                        + "|所有文件 (*.*)|*.*";
                    d.CheckFileExists = true;
                    d.CheckPathExists = true;
                    d.RestoreDirectory = true;
                    /* 2026-11-29：把"对话框到底返回了什么"写进 trace。
                       之前点了打开没反应，无法区分"没弹框 / 用户取消 / 选完读失败"，
                       只能靠猜（已经猜错两轮）。 */
                    DialogResult dr = d.ShowDialog(this);
                    GuiEntry.Trace("textopen: 对话框返回 " + dr);
                    if (dr != DialogResult.OK) return;
                    path = d.FileName;
                    GuiEntry.Trace("textopen: 选中 " + path);
                }
            }
            catch (Exception ex)
            {
                GuiEntry.Dump("textopen 对话框", ex);
                PushRaw("{\"kind\":\"texterr\",\"text\":" + Json("打开文件失败：" + ex.Message) + "}");
                return;
            }

            // 读盘放后台：网络盘、大文件都会卡住 UI 线程（连带投屏掉帧）
            string p2 = path;
            GuiEntry.Trace("textopen: 起线程读盘");
            Thread th = new Thread(new ThreadStart(delegate { ReadTextFile(p2); }));
            th.IsBackground = true;
            th.Start();
        }

        private void ReadTextFile(string path)
        {
            ReadTextFile(path, null);
        }

        private void ReadTextFile(string path, string forcedEnc)
        {
            string name = "", enc = "UTF-8", eol = "CRLF", text = "";
            bool trunc = false;
            try
            {
                name = Path.GetFileName(path);
                byte[] all;
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    int len = (int)Math.Min(fs.Length, (long)TEXT_MAX);
                    all = new byte[len];
                    int off = 0;
                    while (off < len)
                    {
                        int r = fs.Read(all, off, len - off);
                        if (r <= 0) break;
                        off += r;
                    }
                    trunc = fs.Length > (long)TEXT_MAX;
                }

                if (!string.IsNullOrEmpty(forcedEnc))
                {
                    // 2026-11-26：用户显式指定编码，跳过自动探测（对齐 Notepad++ 的"使用 XX 编码"）
                    string fe = forcedEnc.Trim().ToUpperInvariant();
                    if (fe.StartsWith("UTF-16"))
                    {
                        enc = "UTF-16 LE";
                        text = Encoding.Unicode.GetString(all);
                    }
                    else if (fe == "GBK")
                    {
                        enc = "GBK";
                        text = Encoding.GetEncoding(936).GetString(all);
                    }
                    else
                    {
                        enc = fe == "UTF-8 BOM" ? "UTF-8 BOM" : "UTF-8";
                        int skip = (all.Length >= 3 && all[0] == 0xEF && all[1] == 0xBB && all[2] == 0xBF) ? 3 : 0;
                        text = new UTF8Encoding(false).GetString(all, skip, all.Length - skip);
                    }
                }
                else if (all.Length >= 3 && all[0] == 0xEF && all[1] == 0xBB && all[2] == 0xBF)
                {
                    enc = "UTF-8 BOM";
                    text = new UTF8Encoding(false).GetString(all, 3, all.Length - 3);
                }
                else if (all.Length >= 2 && all[0] == 0xFF && all[1] == 0xFE)
                {
                    enc = "UTF-16 LE";
                    text = Encoding.Unicode.GetString(all, 2, all.Length - 2);
                }
                else
                {
                    // 先按严格 UTF-8 解，解不动再退 GBK —— 反过来做会把 UTF-8 中文变乱码
                    try
                    {
                        text = new UTF8Encoding(false, true).GetString(all);
                        enc = "UTF-8";
                    }
                    catch
                    {
                        try { text = Encoding.GetEncoding(936).GetString(all); enc = "GBK"; }
                        catch { text = Encoding.Default.GetString(all); enc = "ANSI"; }
                    }
                }

                eol = text.IndexOf("\r\n", StringComparison.Ordinal) >= 0
                    ? "CRLF" : (text.IndexOf('\n') >= 0 ? "LF" : "CRLF");
                // 统一成 \n 交给页面（textarea 只认 \n），保存时按 eol 还原
                text = text.Replace("\r\n", "\n").Replace("\r", "\n");
            }
            catch (Exception ex)
            {
                GuiEntry.Dump("textfile 读取", ex);
                PushRaw("{\"kind\":\"texterr\",\"text\":" + Json("读取失败：" + ex.Message) + "}");
                return;
            }

            // 2026-11-26：一并回传 mtime/size，供保存前做「外部已修改」比对
            long mt = 0, sz = 0;
            try { var fi = new FileInfo(path); mt = fi.LastWriteTimeUtc.Ticks; sz = fi.Length; } catch { }
            GuiEntry.Trace("textfile: 读到 " + text.Length + " 字符 / " + sz + " 字节 / " + enc
                           + (trunc ? " / 已截断" : ""));
            PushRaw("{\"kind\":\"textfile\",\"name\":" + Json(name)
                    + ",\"path\":" + Json(path)
                    + ",\"enc\":" + Json(enc)
                    + ",\"eol\":" + Json(eol)
                    + ",\"trunc\":" + (trunc ? "1" : "0")
                    + ",\"mtime\":" + mt
                    + ",\"size\":" + sz
                    + ",\"data\":" + Json(B64(text)) + "}");
            GuiEntry.Trace("textfile: 已推送");
        }

        private void RunTextSave(string json)
        {
            string path = GetField(json, "path");
            string enc = GetField(json, "enc");
            string eol = GetField(json, "eol");
            string name = GetField(json, "name");
            string text = FromB64(GetField(json, "data"));

            if (path == null || path.Length == 0)
            {
                try
                {
                    using (SaveFileDialog d = new SaveFileDialog())
                    {
                        d.Title = "保存文本文件";
                        d.Filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*";
                        if (name != null && name.Length > 0) d.FileName = name;
                        if (d.ShowDialog(this) != DialogResult.OK) return;
                        path = d.FileName;
                    }
                }
                catch (Exception ex)
                {
                    GuiEntry.Dump("textsave 对话框", ex);
                    PushRaw("{\"kind\":\"texterr\",\"text\":" + Json("保存失败：" + ex.Message) + "}");
                    return;
                }
            }

            try
            {
                /* 2026-11-26：保存前检查文件是否被外部改写（日志被追写是常见场景）。
                   比对 mtime+size；不一致且页面未带 force 时，先问用户，不直接覆盖。 */
                string force = GetField(json, "force");
                string mtRaw = GetField(json, "mtime");
                string szRaw = GetField(json, "size");
                if (force != "1" && !string.IsNullOrEmpty(mtRaw) && File.Exists(path))
                {
                    long mt0 = 0, sz0 = 0, mt1 = 0, sz1 = 0;
                    long.TryParse(mtRaw, out mt0); long.TryParse(szRaw, out sz0);
                    try { var fi2 = new FileInfo(path); mt1 = fi2.LastWriteTimeUtc.Ticks; sz1 = fi2.Length; } catch { }
                    if ((mt0 > 0 && mt1 != mt0) || (sz0 > 0 && sz1 != sz0))
                    {
                        PushRaw("{\"kind\":\"textstale\",\"path\":" + Json(path)
                                + ",\"name\":" + Json(Path.GetFileName(path))
                                + ",\"mtime\":" + mt1 + ",\"size\":" + sz1 + "}");
                        return;
                    }
                }

                string outText = text;
                if (eol == "CRLF") outText = outText.Replace("\r\n", "\n").Replace("\n", "\r\n");

                byte[] bytes;
                if (enc == "UTF-8 BOM")
                {
                    byte[] body = new UTF8Encoding(false).GetBytes(outText);
                    bytes = new byte[body.Length + 3];
                    bytes[0] = 0xEF; bytes[1] = 0xBB; bytes[2] = 0xBF;
                    Array.Copy(body, 0, bytes, 3, body.Length);
                }
                else if (enc == "UTF-16 LE")
                {
                    byte[] body = Encoding.Unicode.GetBytes(outText);
                    bytes = new byte[body.Length + 2];
                    bytes[0] = 0xFF; bytes[1] = 0xFE;
                    Array.Copy(body, 0, bytes, 2, body.Length);
                }
                else if (enc == "GBK")
                {
                    bytes = Encoding.GetEncoding(936).GetBytes(outText);
                }
                else
                {
                    bytes = new UTF8Encoding(false).GetBytes(outText);
                }

                File.WriteAllBytes(path, bytes);
                PushRaw("{\"kind\":\"textsaved\",\"path\":" + Json(path)
                        + ",\"name\":" + Json(Path.GetFileName(path))
                        + ",\"enc\":" + Json(enc == null || enc.Length == 0 ? "UTF-8" : enc)
                        + ",\"eol\":" + Json(eol == null || eol.Length == 0 ? "CRLF" : eol) + "}");
            }
            catch (Exception ex)
            {
                PushRaw("{\"kind\":\"texterr\",\"text\":" + Json("保存失败：" + ex.Message) + "}");
            }
        }

        private void PushStatus(bool online, long ms, string msg)
        {
            try
            {
                string dev = App.DEVN > 0 ? App.DEVID : "";
                string soc = App.DEV_SOC == null ? "" : App.DEV_SOC;
                // 问题7：分辨率随状态一起推。连上设备后指令输入页要显示它。
                string res = App.DEV_RES == null ? "" : App.DEV_RES;
                // 需求7：日志等级（persist.log.tag，V/D/I/W/E）
                string loglevel = App.DEV_LOGLEVEL == null ? "" : App.DEV_LOGLEVEL;
                // 目录：初始在 ROOT（没 cd）时不推目录，cd 到其它目录后才显示。
                // 这样提示符「没 cd 只显示设备号，cd 后显示设备号+目录」。
                string dir = "";
                if (App.CUR != null && !string.Equals(App.CUR, App.ROOT, StringComparison.Ordinal))
                    dir = App.CUR;
                string m = msg == null ? "就绪" : msg;

                PushOnUi(
                    "{\"kind\":\"status\",\"dev\":" + Json(dev)
                    // 只要确实知道一台设备，就不要因为某个调用方传了 false 就显示"未连接"。
                    // adbd 重启窗口里 online 会短暂为 false，界面不该跟着闪成离线态。
                    + ",\"online\":" + ((online || App.DEVN > 0) && dev.Length > 0 ? "true" : "false")
                    + ",\"soc\":" + Json(soc)
                    + ",\"res\":" + Json(res)
                    + ",\"loglevel\":" + Json(loglevel)
                    + ",\"dir\":" + Json(dir)
                    // 没探测过就别断言 false：那会把已经变绿的徽标打回红色。
                    // 只有 RootProbe 真跑过，ROOTED 才有意义。
                    + ",\"rooted\":" + (App.ROOT_PROBED ? (App.ROOTED ? "true" : "false") : "null")
                    + ",\"msg\":" + Json(m) + "}");
            }
            catch { }
        }

        // ---------------- 自定义命令推送（cmds.ini → 快捷指令页） ----------------
        // 页面不再需要为每条自定义命令改 ui.html：启动时推一次，页面把它们
        // 收进「自定义命令」分组（与内置卡片同 cmd 的会跳过，避免重复）。
        private void PushCommands()
        {
            try
            {
                List<App.CmdDef> list = App.CmdList();
                StringBuilder sb = new StringBuilder(1024 + list.Count * 120);
                sb.Append("{\"kind\":\"commands\",\"items\":[");
                bool first = true;
                for (int i = 0; i < list.Count; i++)
                {
                    App.CmdDef d = list[i];
                    if (d == null || string.IsNullOrEmpty(d.Name)) continue;
                    bool hasArg = HasArgPlaceholder(d.Run);
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append("{\"cmd\":").Append(Json(":" + d.Name))
                      .Append(",\"name\":").Append(Json(d.Name))
                      .Append(",\"desc\":").Append(Json(d.Desc))
                      .Append(",\"group\":").Append(Json(string.IsNullOrEmpty(d.Group) ? "其他" : d.Group))
                      .Append(",\"usage\":").Append(Json(d.Usage))
                      .Append(",\"arg\":").Append(hasArg ? "true" : "false")
                      .Append('}');
                }
                sb.Append("]}");
                PushOnUi(sb.ToString());
            }
            catch (Exception ex) { GuiEntry.Dump("PushCommands", ex); }
        }

        // ==================== APK 管理 ====================

        // 整份推：列表只有几十条，做增量同步省下的那点流量，
        // 不值一套 diff 逻辑带来的出错面（漏推一条用户就以为数据丢了）。
        private void PushApkApps()
        {
            try
            {
                List<App.ApkApp> list = App.ApkListSnapshot();
                StringBuilder sb = new StringBuilder(256 + list.Count * 80);
                sb.Append("{\"kind\":\"apkapps\",\"items\":[");
                for (int i = 0; i < list.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"name\":").Append(Json(list[i].Name))
                      .Append(",\"pkg\":").Append(Json(list[i].Pkg))
                      .Append('}');
                }
                sb.Append("]}");
                PushOnUi(sb.ToString());
            }
            catch (Exception ex) { GuiEntry.Dump("PushApkApps", ex); }
        }

        private void PushApkAck(bool ok, string msg, string op)
        {
            try
            {
                PushOnUi(
                    "{\"kind\":\"apkack\",\"ok\":" + (ok ? "true" : "false")
                    + ",\"op\":" + Json(op)
                    + ",\"msg\":" + Json(msg) + "}");
            }
            catch { }
        }

        // 忙时拒绝：和 SubmitCmd 里那段完全同构，前端收到后会立刻收尾占位态
        private void PushBusyReject()
        {
            try
            {
                PushOnUi(
                    "{\"kind\":\"end\",\"ok\":false,\"ms\":0,\"feed\":null,\"busy\":true,\"slot\":0}");
            }
            catch { }
        }

        private delegate bool ApkJob();

        // 把「按包动作」套进和命令一样的 worker + begin/end 协议：
        //   · 输出源标记 3 → 页面把行塞进 APK 面板的结果区，不进反馈区
        //   · 共用 _busy[0] → 不会和快捷卡片同时抢 adb，也不会出现两条并发的 pull
        private void RunApkJob(ApkJob job, string label)
        {
            if (_busy[0]) { PushBusyReject(); return; }

            _cmdSource[0] = 3;             // 3 = APK 管理页
            _lastCmd[0] = label;
            _stopRequested[0] = false;

            PushBegin(0);
            _busy[0] = true;

            Stopwatch sw = Stopwatch.StartNew();
            _worker[0] = new Thread(new ThreadStart(delegate()
            {
                App.CUR_SLOT = 0;
                bool ok = false;
                try { ok = job(); }
                catch (Exception ex)
                {
                    try { Console.WriteLine("  \u00D7 内部错误：" + ex.Message); } catch { }
                    ok = false;
                }
                sw.Stop();
                long ms = sw.ElapsedMilliseconds;
                try
                {
                    BeginInvoke((MethodInvoker)delegate { PushEnd(ok, ms, 0); });
                }
                catch { _busy[0] = false; }
            }));
            _worker[0].IsBackground = true;
            _worker[0].SetApartmentState(ApartmentState.STA);
            _worker[0].Start();
        }

        /* ==================== 系统推包（2026-11-28） ==================== */
        private void RunSysPush(string act, string targets, string optStr)
        {
            string a = (act ?? "").Trim();
            if (a == "pickfile")
            {
                try
                {
                    using (OpenFileDialog d = new OpenFileDialog())
                    {
                        d.Title = "选择要推送的文件";
                        d.Filter = "APK / SO (*.apk;*.so)|*.apk;*.so|所有文件 (*.*)|*.*";
                        d.Multiselect = true;
                        if (d.ShowDialog(this) == DialogResult.OK)
                        {
                            StringBuilder sb = new StringBuilder();
                            for (int i = 0; i < d.FileNames.Length; i++)
                            {
                                if (i > 0) sb.Append('\n');
                                sb.Append(d.FileNames[i]);
                            }
                            PushOnUi("{\"kind\":\"syspushpick\",\"text\":\"" + App.SpEsc(sb.ToString()) + "\"}");
                        }
                    }
                }
                catch (Exception ex) { PushOnUi("{\"kind\":\"syspushack\",\"ok\":0,\"msg\":\"" + App.SpEsc(ex.Message) + "\"}"); }
                return;
            }

            if (a == "restore")
            {
                RunApkJob(delegate
                {
                    App.SysPushSetLog(delegate(string ln) { try { Console.WriteLine("  " + ln); } catch { } });
                    App.SysPushOpt o = ParseSpOpt(optStr);
                    List<string> dirs = App.SysPushListBackups(App.SERIAL, o);
                    if (dirs.Count == 0) { Console.WriteLine("  没有可还原的备份"); return false; }
                    Console.WriteLine("  还原备份：" + dirs[0]);
                    App.SysPushResult r = App.SysPushRestore(dirs[0], o, null);
                    Console.WriteLine(r.Ok ? "  还原完成" : ("  还原失败：" + r.Err));
                    PushOnUi("{\"kind\":\"syspushdone\",\"ok\":" + (r.Ok ? 1 : 0)
                        + ",\"restored\":1,\"msg\":\"" + App.SpEsc(r.Ok ? "已还原" : r.Err) + "\"}");
                    return r.Ok;
                }, "系统推包 · 还原");
                return;
            }

            List<App.SysPushItem> items = ParseSpTargets(targets ?? "");
            App.SysPushOpt opt = ParseSpOpt(optStr);

            if (a == "check")
            {
                RunApkJob(delegate
                {
                    App.SysPushSetLog(delegate(string ln) { try { Console.WriteLine("  " + ln); } catch { } });
                    bool crit;
                    List<App.SysPushCheck> cs = App.SysPushPreflight(opt, out crit);
                    for (int i = 0; i < cs.Count; i++)
                    {
                        App.SysPushCheck c = cs[i];
                        Console.WriteLine((c.Ok ? "  ✓ " : (c.Critical ? "  × " : "  ! "))
                            + c.Name + (c.Detail.Length > 0 ? "：" + c.Detail : "")
                            + (c.Hint.Length > 0 ? "（" + c.Hint + "）" : ""));
                    }
                    if (items.Count > 0)
                    {
                        string err;
                        App.SysPushPlan(items, opt, out err);
                        for (int i = 0; i < items.Count; i++)
                        {
                            App.SysPushItem it = items[i];
                            Console.WriteLine("  " + it.Seq + ". " + it.Kind + " " + it.Local
                                + " → " + it.Remote + " [" + it.Action + "]"
                                + (it.Reason.Length > 0 ? " " + it.Reason : ""));
                        }
                    }
                    PushOnUi("{\"kind\":\"syspushck\",\"crit\":" + (crit ? 1 : 0) + "}");
                    return !crit;
                }, "系统推包 · 体检");
                return;
            }

            if (a == "start")
            {
                if (items.Count == 0) { PushOnUi("{\"kind\":\"syspushack\",\"ok\":0,\"msg\":\"还没有选择要推送的文件\"}"); return; }
                RunApkJob(delegate
                {
                    App.SysPushSetLog(delegate(string ln) { try { Console.WriteLine("  " + ln); } catch { } });
                    App.FS_CANCEL = false;
                    App.SysPushResult r = App.SysPushRun(items, opt, null);
                    Console.WriteLine(r.Ok ? "  推包完成" : ("  推包结束：" + r.Err));
                    PushOnUi("{\"kind\":\"syspushdone\",\"ok\":" + (r.Ok ? 1 : 0)
                        + ",\"pushed\":" + r.Pushed + ",\"skipped\":" + r.Skipped
                        + ",\"failed\":" + r.Failed
                        + ",\"restored\":" + (r.Restored ? 1 : 0)
                        + ",\"msg\":\"" + App.SpEsc(r.Err) + "\"}");
                    return r.Ok;
                }, "系统推包 · 开始");
                return;
            }

            PushOnUi("{\"kind\":\"syspushack\",\"ok\":0,\"msg\":\"未知操作：" + App.SpEsc(a) + "\"}");
        }

        /* targets 用文本传：每行 kind|local|remote|pkg（remote/pkg 可空） */
        private List<App.SysPushItem> ParseSpTargets(string text)
        {
            List<App.SysPushItem> list = new List<App.SysPushItem>();
            if (string.IsNullOrEmpty(text)) return list;
            string[] lines = text.Replace("\r", "").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string ln = lines[i].Trim();
                if (ln.Length == 0) continue;
                string[] f = ln.Split('|');
                App.SysPushItem it = new App.SysPushItem();
                it.Kind = f.Length > 0 ? f[0].Trim() : "apk";
                it.Local = f.Length > 1 ? f[1].Trim() : "";
                it.Remote = f.Length > 2 ? f[2].Trim() : "";
                it.Pkg = f.Length > 3 ? f[3].Trim() : "";
                if (it.Kind.Length == 0) it.Kind = "apk";
                list.Add(it);
            }
            return list;
        }

        /* opt 用 "k=v;k=v" 传，避免再写一层 JSON 解析 */
        private App.SysPushOpt ParseSpOpt(string s)
        {
            App.SysPushOpt o = new App.SysPushOpt();
            if (string.IsNullOrEmpty(s)) return o;
            string[] kv = s.Split(';');
            for (int i = 0; i < kv.Length; i++)
            {
                string[] p = kv[i].Split('=');
                if (p.Length != 2) continue;
                bool on = p[1].Trim() == "1";
                string k = p[0].Trim();
                if (k == "skipbackup") o.SkipBackup = on;
                else if (k == "force") o.Force = on;
                else if (k == "autorestore") o.AutoRestore = on;
                else if (k == "reboot") o.Reboot = on;
                else if (k == "verity") o.AllowVerity = on;
            }
            return o;
        }

        /* Tab 补全：列目录 + 前缀过滤，最多回 60 项（够用且不卡） */
        private void RunTabPath(string dir, string prefix)
        {
            Thread th = new Thread(new ThreadStart(delegate()
            {
                string d = (dir ?? "").Trim();
                string pfx = prefix ?? "";
                try
                {
                    string o = "", e = "";
                    string target = string.IsNullOrEmpty(d) ? "." : d;
                    App.ShellCall(App.CUR, "ls -1p '" + target.Replace("'", "'\\''") + "' 2>/dev/null",
                                   out o, out e);
                    string[] lines = (o + "\n" + e).Replace("\r", "")
                                     .Split(new char[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    StringBuilder sb = new StringBuilder();
                    sb.Append("{\"kind\":\"tabpath\",\"dir\":").Append(Json(d))
                      .Append(",\"prefix\":").Append(Json(pfx)).Append(",\"items\":[");
                    int n = 0;
                    for (int i = 0; i < lines.Length && n < 60; i++)
                    {
                        string name = lines[i].Trim();
                        if (name.Length == 0) continue;
                        if (pfx.Length > 0 && name.IndexOf(pfx, StringComparison.OrdinalIgnoreCase) != 0) continue;
                        if (n > 0) sb.Append(',');
                        sb.Append('"').Append(Json(name).Trim('"')).Append('"');
                        n++;
                    }
                    sb.Append("]}");
                    PushOnUi(sb.ToString());
                }
                catch (Exception ex) { GuiEntry.Dump("RunTabPath", ex); }
            }));
            th.IsBackground = true;
            th.Start();
        }

        /* 2026-11-27：统计日志里"最近 N 分钟内、含关键字"的行数。
           logcat -v time 的行首形如 "11-27 19:59:15.123  1234  1250 E ..."，
           这里只解析前 18 个字符，解析失败就跳过（不猜）。 */
        private static int CountSince(string text, string keyword, DateTime now, DateTime from)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int n = 0;
            string[] lines = text.Replace("\r", "").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string ln = lines[i];
                if (ln.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0) continue;
                DateTime t;
                if (!TryParseLogTime(ln, now, out t)) continue;
                if (t >= from && t <= now.AddMinutes(1)) n++;
            }
            return n;
        }

        private static bool TryParseLogTime(string line, DateTime now, out DateTime t)
        {
            t = DateTime.MinValue;
            if (line == null || line.Length < 15) return false;
            string head = line.Substring(0, 18);                  // "MM-DD HH:MM:SS.mmm"
            string full = now.Year + "-" + head;
            string[] fmts = new string[] { "yyyy-MM-dd HH:mm:ss.fff", "yyyy-MM-dd HH:mm:ss.ff", "yyyy-MM-dd HH:mm:ss.f" };
            if (DateTime.TryParseExact(full, fmts,
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out t)) return true;
            // 跨年：1 月看到 12 月的日志
            if (DateTime.TryParseExact((now.Year - 1) + "-" + head, fmts,
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out t)) return true;
            return false;
        }

        private void RunApkAct(string pkg, string act)
        {
            if (string.IsNullOrEmpty(pkg))
            {
                PushApkAck(false, "没有选择应用", "act");
                return;
            }

            if (act == "clear")
            {
                RunApkJob(delegate { return App.ClearPkg(pkg); }, "清空数据 " + pkg);
            }
            else if (act == "kill")
            {
                RunApkJob(delegate { return App.KillPkg(pkg); }, "关闭进程 " + pkg);
            }
            else if (act == "export")
            {
                RunApkJob(delegate { return App.ExportPkg(pkg); }, "导出APK " + pkg);
            }
            else if (act == "uninstall")
            {
                // T8：不加二次确认弹层（用户明确要求），风险靠正反双判 + 明确提示兜
                RunApkJob(delegate { return App.UninstallPkg(pkg); }, "卸载APK " + pkg);
            }
            else
            {
                PushApkAck(false, "未知动作：" + act, "act");
            }
        }

        // 批量查版本：一次 adb 调用查全部，结果按结构化 JSON 推回，
        // 由页面决定怎么排版（名称/包名/版本/路径，放不下换行）。
        private void RunApkVer()
        {
            if (_busy[0]) { PushBusyReject(); return; }

            _cmdSource[0] = 3;
            _lastCmd[0] = "查询全部版本";
            _stopRequested[0] = false;

            PushBegin(0);
            _busy[0] = true;

            Stopwatch sw = Stopwatch.StartNew();
            _worker[0] = new Thread(new ThreadStart(delegate()
            {
                App.CUR_SLOT = 0;
                List<App.VerRow> rows = null;
                try
                {
                    List<App.ApkApp> apps = App.ApkListSnapshot();
                    List<App.VerPkg> targets = new List<App.VerPkg>();
                    for (int i = 0; i < apps.Count; i++)
                    {
                        App.VerPkg p = new App.VerPkg();
                        p.Pkg = apps[i].Pkg;
                        p.Alias = apps[i].Name;
                        targets.Add(p);
                    }
                    if (targets.Count > 0)
                    {
                        List<string> notes = null;
                        rows = App.QueryVersionRows(targets, out notes);
                    }
                }
                catch (Exception ex) { GuiEntry.Dump("RunApkVer", ex); }
                sw.Stop();
                long ms = sw.ElapsedMilliseconds;
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        PushApkVer(rows, ms);
                        PushEnd(rows != null, ms, 0);
                    });
                }
                catch { _busy[0] = false; }
            }));
            _worker[0].IsBackground = true;
            _worker[0].SetApartmentState(ApartmentState.STA);
            _worker[0].Start();
        }

        // 单点查询：选中应用 → 包名 / Activity / 路径 / 版本 / pid
        // 与 :front 的区别：那个查"当前前台"，这个查"你选中的那个包"，用 adb 直接取。
        private void RunApkQuery(string pkg)
        {
            if (string.IsNullOrEmpty(pkg)) return;
            // T7（2026-11-19）：前端现在允许**直接手输包名**，这条路原来完全没有校验，
            // 会把用户输入原样 ShQuote 塞进 shell。补一道与前端同口径的守卫
            // （≥3 字符、含点、不以点结尾、仅 a-zA-Z0-9._），非法就只提示、不落 shell。
            string perr = "";
            if (!App.ApkPkgValid(pkg, out perr))
            {
                PushApkAck(false, "包名不合法：" + perr + "（收到的值是「" + pkg + "」）", "query");
                return;
            }

            Thread th = new Thread(new ThreadStart(delegate()
            {
                string act = "";
                string ver = "";
                string path = "";
                string pid = "";
                try
                {
                    List<App.VerPkg> one = new List<App.VerPkg>();
                    App.VerPkg t = new App.VerPkg();
                    t.Pkg = pkg;
                    t.Alias = "";
                    one.Add(t);

                    List<string> notes = null;
                    List<App.VerRow> rows = App.QueryVersionRows(one, out notes);
                    if (rows != null && rows.Count > 0)
                    {
                        ver = rows[0].VerName;
                        path = rows[0].Path;
                        pid = rows[0].Pid;
                    }

                    // Activity：cmd package resolve-activity --brief <pkg>
                    string o = "";
                    string e = "";
                    App.ShellCall(App.CUR, "cmd package resolve-activity --brief " + App.ShQuote(pkg) + " 2>/dev/null", out o, out e);
                    string[] al = (o + "\n" + e).Split('\n');
                    for (int i = al.Length - 1; i >= 0; i--)
                    {
                        string l = al[i].Trim();
                        if (l.Length == 0) continue;
                        if (l.IndexOf('/') > 0) { act = l; break; }
                    }
                }
                catch (Exception ex) { GuiEntry.Dump("RunApkQuery", ex); }

                FinishInvoke(delegate
                {
                    try
                    {
                        PushOnUi(
                            "{\"kind\":\"apkdetail\",\"pkg\":" + Json(pkg)
                            + ",\"ver\":" + Json(ver)
                            + ",\"act\":" + Json(act)
                            + ",\"path\":" + Json(path)
                            + ",\"pid\":" + Json(pid) + "}");
                    }
                    catch { }
                });
            }));
            th.IsBackground = true;
            th.Start();
        }

        private void PushApkVer(List<App.VerRow> rows, long ms)
        {
            try
            {
                StringBuilder sb = new StringBuilder(512 + (rows == null ? 0 : rows.Count) * 200);
                sb.Append("{\"kind\":\"apkver\",\"ms\":").Append(ms).Append(",\"rows\":[");
                if (rows != null)
                {
                    for (int i = 0; i < rows.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        App.VerRow r = rows[i];
                        sb.Append("{\"name\":").Append(Json(r.Alias))
                          .Append(",\"pkg\":").Append(Json(r.Pkg))
                          .Append(",\"ver\":").Append(Json(r.VerName))
                          .Append(",\"code\":").Append(Json(r.VerCode))
                          .Append(",\"path\":").Append(Json(r.Path))
                          .Append(",\"pid\":").Append(Json(r.Pid))
                          .Append(",\"ok\":").Append(r.Installed ? "true" : "false")
                          .Append('}');
                    }
                }
                sb.Append("]}");
                PushOnUi(sb.ToString());
            }
            catch (Exception ex) { GuiEntry.Dump("PushApkVer", ex); }
        }

        // ==================== 投屏 ====================
        //
        // 协议：
        //   前端 -> 后端  castlist / caststart{slot,id} / caststop{slot} / caststat{slot} / castrec{slot,id,on}
        //   后端 -> 前端  castdisplays{port,items[]} / caststat{slot,on,frames,lastMs,id,err} / castrec{ok,file,msg}
        //
        // 帧不走 JSON：浏览器直接连 127.0.0.1:<port>/live/<slot> 拿 multipart 流，
        // 后端只推状态。否则 5 路 × 3fps 的 base64 会把 UI 线程打满。

        private void RunFfmpegJob(int mode, string arg)
        {
            string picked = arg == null ? "" : arg;
            int orig = mode;    // 选择框内部会把 mode 改成 2，req 仍要标成 pick

            // 选择框必须在 UI 线程弹 —— 这里正好是 UI 线程（WebMessage 回调）
            if (mode == 3)
            {
                try
                {
                    using (OpenFileDialog d = new OpenFileDialog())
                    {
                        d.Title = "选择 ffmpeg.exe（截帧录屏用它合成 mp4）";
                        d.Filter = "ffmpeg (ffmpeg.exe)|ffmpeg.exe|可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*";
                        d.CheckFileExists = true;
                        d.CheckPathExists = true;

                        bool okNow;
                        string p0;
                        string s0;
                        string v0;
                        string line = Ffmpeg.StatusLine(out okNow, out p0, out s0, out v0);
                        try
                        {
                            d.InitialDirectory = okNow
                                ? Path.GetDirectoryName(p0)
                                : Path.Combine(Embed.DataDir(), "");
                        }
                        catch { }

                        if (d.ShowDialog(this) != DialogResult.OK) return;   // 取消：不推消息
                        picked = d.FileName;
                    }
                    mode = 2;
                }
                catch (Exception ex)
                {
                    GuiEntry.Dump("ffmpeg 选择框", ex);
                    PushFfmpegResult(false, "", "", "", "打开文件选择框失败：" + ex.Message, "pick");
                    return;
                }
            }

            string reqName = (orig == 3) ? "pick" : (orig == 2 ? "set" : (orig == 1 ? "auto" : "stat"));
            int m = mode;
            string target = picked;

            Thread th = new Thread(new ThreadStart(delegate()
            {
                if (m == 1) Ffmpeg.ClearCache();

                if (m == 2)
                {
                    string ver = "";
                    string err = "";
                    bool ok = Ffmpeg.Use(target, out ver, out err);
                    FinishInvoke(delegate
                    {
                        PushFfmpegResult(ok, ok ? target : "", "手动指定", ver, ok ? "" : err, reqName);
                    });
                    return;
                }

                bool okc;
                string path = "";
                string src = "";
                string ver2 = "";
                string line2 = "";
                try { line2 = Ffmpeg.StatusLine(out okc, out path, out src, out ver2); }
                catch (Exception ex) { okc = false; line2 = ex.Message; }

                string e2 = okc ? "" : line2;
                FinishInvoke(delegate { PushFfmpegResult(okc, path, src, ver2, e2, reqName); });
            }));
            th.IsBackground = true;
            th.Start();
        }

        private void PushFfmpegResult(bool ok, string path, string source, string version, string err, string req)
        {
            try
            {
                PushOnUi(
                    "{\"kind\":\"ffmpegstat\",\"ok\":" + (ok ? "true" : "false")
                    + ",\"path\":" + Json(path)
                    + ",\"source\":" + Json(source)
                    + ",\"version\":" + Json(version)
                    + ",\"req\":" + Json(req == null ? "" : req)
                    + ",\"err\":" + Json(err == null ? "" : err) + "}");
            }
            catch { }
        }

        // ==================== 外挂 scrcpy（R10） ====================
        //
        // 协议：
        //   前端 -> 后端  scrcpystat / scrcpyauto / scrcpypick / scrcpyset{path} / scrcpyopen{id,slot}
        //   后端 -> 前端  scrcpystat{ok,path,version,err,req} / scrcpyres{ok,msg,slot,id}
        //
        // mode: 0=查缓存 1=强制重扫 2=指定路径 3=弹选择框 4=开一个 scrcpy 窗口
        private void RunScrcpyJob(int mode, int displayId, int slot)
        {
            RunScrcpyJob(mode, displayId, slot, "");
        }

        private void RunScrcpyJob(int mode, int displayId, int slot, string arg)
        {
            string picked = arg == null ? "" : arg;
            int orig = mode;

            if (mode == 3)
            {
                try
                {
                    using (OpenFileDialog d = new OpenFileDialog())
                    {
                        d.Title = "选择 scrcpy.exe（可选：流畅投屏通道）";
                        d.Filter = "scrcpy (scrcpy.exe)|scrcpy.exe|可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*";
                        d.CheckFileExists = true;
                        d.CheckPathExists = true;
                        try
                        {
                            string ver = "";
                            string le = "";
                            string cur = Scrcpy.Locate(out ver, out le);
                            d.InitialDirectory = cur.Length > 0
                                ? Path.GetDirectoryName(cur)
                                : Embed.DataDir();
                        }
                        catch { }
                        if (d.ShowDialog(this) != DialogResult.OK) return;
                        picked = d.FileName;
                    }
                    mode = 2;
                }
                catch (Exception ex)
                {
                    GuiEntry.Dump("scrcpy 选择框", ex);
                    PushScrcpyStat(false, "", "", "打开文件选择框失败：" + ex.Message, "pick");
                    return;
                }
            }

            string reqName = (orig == 3) ? "pick" : (orig == 2 ? "set" : (orig == 1 ? "auto" : "stat"));
            int m = mode;
            string target = picked;

            Thread th = new Thread(new ThreadStart(delegate()
            {
                if (m == 1) Scrcpy.ClearCache();

                if (m == 4)
                {
                    string err = "";
                    bool ok = false;
                    try { ok = Scrcpy.Launch(displayId, out err); }
                    catch (Exception ex) { err = "启动异常：" + ex.Message; }
                    string msg = ok
                        ? ("已用 scrcpy 打开屏 " + displayId + "（独立窗口，流畅；内置通道保持运行）")
                        : ("scrcpy 不可用，继续用内置截帧通道：" + err);
                    FinishInvoke(delegate { PushScrcpyRes(ok, msg, slot, displayId); });
                    return;
                }

                if (m == 2)
                {
                    string ver = "";
                    string err = "";
                    bool ok = Scrcpy.Use(target, out ver, out err);
                    FinishInvoke(delegate { PushScrcpyStat(ok, ok ? target : "", ver, ok ? "" : err, reqName); });
                    return;
                }

                bool okc;
                string path = "";
                string ver2 = "";
                string line = "";
                try { line = Scrcpy.StatusLine(out okc, out path, out ver2); }
                catch (Exception ex) { okc = false; line = ex.Message; }
                string e2 = okc ? "" : line;
                FinishInvoke(delegate { PushScrcpyStat(okc, path, ver2, e2, reqName); });
            }));
            th.IsBackground = true;
            th.Start();
        }

        private void PushScrcpyStat(bool ok, string path, string version, string err, string req)
        {
            try
            {
                PushOnUi(
                    "{\"kind\":\"scrcpystat\",\"ok\":" + (ok ? "true" : "false")
                    + ",\"path\":" + Json(path)
                    + ",\"version\":" + Json(version)
                    + ",\"req\":" + Json(req == null ? "" : req)
                    + ",\"err\":" + Json(err == null ? "" : err) + "}");
            }
            catch { }
        }

        private void PushScrcpyRes(bool ok, string msg, int slot, int id)
        {
            try
            {
                PushOnUi(
                    "{\"kind\":\"scrcpyres\",\"ok\":" + (ok ? "true" : "false")
                    + ",\"slot\":" + slot + ",\"id\":" + id
                    + ",\"msg\":" + Json(msg == null ? "" : msg) + "}");
            }
            catch { }
        }

        // ==================== A15：日志等级 / 设备管理 ====================
        //
        // 两个都是"顶栏徽章 → hover 看 / 点击管"的同一套交互，
        // 和无线 adb（wadb-pop）保持一致：点外面收起、不抢焦点。

        private void PushLogTag(string val)
        {
            try
            {
                PushOnUi(
                    "{\"kind\":\"logtag\",\"data\":" + Json(val == null ? "" : val) + "}");
            }
            catch { }
        }

        /// <summary>
        /// 读 / 写 persist.log.tag。setTo 为 null 时只读。
        /// 写完一定要回读：这个属性在部分车机上被 SELinux 拦住，
        /// setprop 返回成功不表示真的写进去了。
        /// </summary>
        private void RunLogTagJob(string setTo)
        {
            Thread th = new Thread(new ThreadStart(delegate
            {
                string val = "";
                try
                {
                    if (!string.IsNullOrEmpty(setTo))
                    {
                        string so, se;
                        App.ShellCall(App.CUR, "setprop persist.log.tag " + setTo, out so, out se);
                    }
                    string o = "", e = "";
                    App.ShellCall(App.CUR, "getprop persist.log.tag", out o, out e);
                    val = (o ?? "").Trim();
                    if (val.Length == 0) val = (e ?? "").Trim();
                }
                catch (Exception ex)
                {
                    val = "";
                    App.Trace("logtag 失败：" + ex.Message);
                }
                string v = val;
                FinishInvoke(delegate { PushLogTag(v); });
            }));
            th.IsBackground = true;
            th.Start();
        }

        private void PushDeviceList(string payload)
        {
            try
            {
                PushOnUi(
                    "{\"kind\":\"devlist\",\"data\":" + Json(payload == null ? "" : payload) + "}");
            }
            catch { }
        }

        /// <summary>
        /// 列设备：serial|model|state|是否当前，一行一台。
        /// 用文本行而不是 JSON —— 这里只有四个字段，C# 拼字符串比序列化省事，
        /// 前端 split('|') 也不会踩转义。
        /// </summary>
        private void RunDeviceListJob()
        {
            Thread th = new Thread(new ThreadStart(delegate
            {
                StringBuilder sb = new StringBuilder();
                try
                {
                    string o = "", e = "";
                    bool to = false;
                    List<string> argv = new List<string>();
                    argv.Add("devices");
                    argv.Add("-l");
                    App.RunRaw(argv, 8000, out o, out e, out to, true);
                    string all = (o ?? "") + "\n" + (e ?? "");
                    string cur = (!string.IsNullOrEmpty(App.SERIAL)) ? App.SERIAL : App.DEVID;

                    string[] lines = all.Replace("\r", "").Split('\n');
                    for (int i = 0; i < lines.Length; i++)
                    {
                        string ln = lines[i].Trim();
                        if (ln.Length == 0) continue;
                        if (ln.StartsWith("List of devices")) continue;
                        if (ln.StartsWith("*")) continue;          // daemon 提示
                        string[] tok = ln.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        if (tok.Length < 2) continue;
                        string s0 = tok[0];
                        string st = tok[1];
                        string model = "";
                        for (int k = 2; k < tok.Length; k++)
                        {
                            if (tok[k].StartsWith("model:"))
                            {
                                model = tok[k].Substring(6).Replace('_', ' ');
                                break;
                            }
                        }
                        bool isCur = (s0 == cur);
                        sb.Append(s0).Append('|').Append(model).Append('|')
                          .Append(st).Append('|').Append(isCur ? "1" : "0").Append('\n');
                    }
                }
                catch (Exception ex)
                {
                    App.Trace("devlist 失败：" + ex.Message);
                }
                string payload = sb.ToString();
                FinishInvoke(delegate { PushDeviceList(payload); });
            }));
            th.IsBackground = true;
            th.Start();
        }

        /// <summary>
        /// 切换当前设备。
        /// 除了改 SERIAL，还必须把按设备缓存的东西全部作废 —— 车机信息、
        /// 屏位、APK 列表都是上次那台设备的，不刷新会出现"换了设备还显示旧型号"。
        /// </summary>
        private void DoDeviceSwitch(string serial)
        {
            string s = (serial ?? "").Trim();
            if (s.Length == 0) return;

            /* 2026-11-27（终端第 1 批）：切换设备必须重置"路径类"状态。
               否则提示符会停在旧设备的目录上，后续命令全部在失效目录里执行 ——
               就是「车机信息整体错位 / cd .. 报错 / ls 报断连」的根源。 */
            string oldSerial = App.SERIAL ?? "";
            if (!string.Equals(oldSerial, s, StringComparison.Ordinal))
            {
                /* 2026-11-27（第 3 批）：切设备 → **三个槽**的路径一起作废。
                   以前 App.CUR 是全局单值，赋值一次等于全清；槽位化之后
                   必须显式调 ResetSlotPaths()，否则只清到"界面线程那一份"，
                   另外两个槽的提示符会继续指着旧设备的目录。 */
                App.ResetSlotPaths();        // 三个槽回 ROOT + cd - 记录清空
                App.PEND_K = "";             // 挂起的重试动作作废
                App.PEND_R = "";
            }

            App.SERIAL = s;
            /* 切设备是**全局决定**：写默认值，保证后台线程 / 诊断 / APK / 投屏
               这些不认槽位的老代码立刻跟着走（只靠"槽 0 同步默认值"在
               万一 DoDeviceSwitch 换了线程调用时会漏）。 */
            App.SERIAL_DEFAULT = s;
            App.SERIAL_OK = true;
            try { SaveIniKey("serial", s); } catch { }

            Thread th = new Thread(new ThreadStart(delegate
            {
                try { App.LoadCarInfo(); } catch { }
                FinishInvoke(delegate
                {
                    PushStatus(App.DEVN > 0, 0, null);
                    RunDeviceListJob();
                });
            }));
            th.IsBackground = true;
            th.Start();
        }

        /// <summary>
        /// 断开设备。USB 连接软件断不了（不存在 adb disconnect 的 USB 语义），
        /// 只对 TCP 序列号（含 ":"）执行；否则明确告诉用户去拔线，别假装成功。
        /// </summary>
        private void DoDeviceDisconnect(string serial)
        {
            string s = (serial ?? "").Trim();
            if (s.Length == 0) s = App.SERIAL;
            if (s.Length == 0) s = App.DEVID;

            Thread th = new Thread(new ThreadStart(delegate
            {
                string msg;
                try
                {
                    if (s.IndexOf(':') > 0)
                    {
                        string o = "", e = "";
                        bool to = false;
                        List<string> argv = new List<string>();
                        argv.Add("disconnect");
                        argv.Add(s);
                        App.RunRaw(argv, 8000, out o, out e, out to, true);
                        msg = "已断开无线设备 " + s;
                        App.SERIAL_OK = false;
                    }
                    else
                    {
                        msg = "USB 连接无法软件断开，请直接拔线（" + s + "）";
                    }
                }
                catch (Exception ex) { msg = "断开失败：" + ex.Message; }
                string m = msg;
                FinishInvoke(delegate
                {
                    PushStatus(App.DEVN > 0, 0, m);
                    RunDeviceListJob();
                });
            }));
            th.IsBackground = true;
            th.Start();
        }

        // ==================== 文件管理 ====================
        //
        // 协议：
        //   前端 -> 后端  fslist{side,path} / fscopy{dir,dst,src(换行分隔)} / fscancel / fsop{op,side,path,name}
        //   后端 -> 前端  fslist{side,path,parent,items[],err} / fsprog{done,total,name} / fsdone{...} / fsack{ok,msg}
        //
        // 为什么进度用单独消息而不是 console 行：文件页没有日志区，
        // 进度条要的是 done/total 两个数字，塞进文本行还得回头解析。

        // ==================== 网络模拟（PC 端代理） ====================
        // 设备端 tc 不可用的实测结论：这台车机内核没编 sch_netem，
        // 连 `tc qdisc add dev lo root netem` 都报 No such file or directory。
        // 所以改走参考工具同款思路：PC 起代理，车机 http_proxy 指向 PC。
        private Thread _netStatThread;

        private void PushNetSimLog(string text)
        {
            try
            {
                PushOnUi(
                    "{\"kind\":\"netsimlog\",\"text\":" + Json(text) + "}");
            }
            catch { }
        }

        /* 2026-12-01（实测）：前端点"开始"时是**乐观**状态 —— 消息刚发出去就把
           标签置成"运行中"。而 C# 侧只要 NetSim.Start 失败、reverse 失败且局域网
           也不可达、或本机端口探活不过，都是直接 return，只留一条日志。
           结果：日志写着"已取消配置"，面板却一直亮着"弱网代理运行中"。
           现在失败必须回推 netsimstate(false)，让面板说实话。 */
        private void PushNetSimState(bool on)
        {
            try
            {
                PushOnUi("{\"kind\":\"netsimstate\",\"on\":" + (on ? "true" : "false") + "}");
            }
            catch { }
        }

        private void RunNetSimStart(int port, int upRate, int downRate,
                                    int upDelay, int downDelay, int upLoss, int downLoss)
        {
            NetSim.OnLog = delegate(string t) { PushNetSimLog(t); };
            bool ok = NetSim.Start(port, upRate, downRate, upDelay, downDelay, upLoss, downLoss);
            if (!ok) { PushNetSimState(false); return; }

            /* 2026-11-28：实测发现 USB 连接时 PC(10.41.x) 与车机(172.16/192.168.8)
               不同网段、ping 100% 丢包 —— 把代理指向本机 IP 等于把车机网络配断。
               所以优先用 adb reverse 打通 127.0.0.1；只有 reverse 失败才退回局域网 IP，
               且必须先探测可达，不可达就不写代理（宁可报错，也不要静默失败）。 */
            string ip = NetSim.LocalIp();
            bool revOk = false;
            try
            {
                string ro = "", re = "";
                /* 2026-12-01（实测 P0）：这里必须是**静默**调用。
                   App.AdbCall 会把自己登记到 RUNNING_SLOTS[slot]，而同一槽位
                   的后台巡检（RunDeviceListJob 的 `adb devices`）起来时会把槽里
                   那条进程直接 Kill —— reverse 正好在那一刻被杀掉，返回非 0
                   但 stdout/stderr 全空。日志只剩一句"adb reverse 失败："，
                   后面就退回局域网 IP、判定不可达、整条弱网直接放弃。
                   静默调用不进槽位表，谁也杀不到它。 */
                int rc = App.AdbCallQuiet(new List<string> {
                    "reverse", "tcp:" + NetSim.Port, "tcp:" + NetSim.Port }, out ro, out re);
                revOk = (rc == 0);
                PushNetSimLog(revOk
                    ? ("已建立 adb reverse：车机 127.0.0.1:" + NetSim.Port + " → 本机")
                    : ("adb reverse 失败(rc=" + rc + ")：" + ((ro ?? "") + (re ?? "")).Trim()));
            }
            catch (Exception ex) { PushNetSimLog("adb reverse 异常：" + ex.Message); }

            if (!revOk)
            {
                bool reach = false;
                try
                {
                    string po = "", pe = "";
                    App.ShellCall(App.CUR, "ping -c 1 -W 2 " + ip + " 2>&1", out po, out pe);
                    reach = ((po ?? "").IndexOf("1 received") >= 0)
                         || ((po ?? "").IndexOf("1 packets received") >= 0);
                }
                catch { }
                if (!reach)
                {
                    PushNetSimLog("本机 IP " + ip + " 从车机不可达（不同网段 / 防火墙）");
                    PushNetSimLog("已停止弱网模拟，避免把车机网络配断。"
                                + "请检查 USB 连接是否正常（本工具会自动建 reverse 隧道）");
                    try { NetSim.Stop(); } catch { }
                    PushNetSimState(false);
                    return;
                }
            }

            /* 2026-11-30：写代理前先自连一次，确认 PC 侧代理真的在监听。
               连不上还写代理 = 把车机所有 HTTP 怼进一个死端口，
               连接会堆在 adbd 上把 adb 通道拖死（实测）。 */
            bool probe = false;
            try
            {
                using (System.Net.Sockets.TcpClient tc = new System.Net.Sockets.TcpClient())
                {
                    System.IAsyncResult ar = tc.BeginConnect("127.0.0.1", NetSim.Port, null, null);
                    probe = ar.AsyncWaitHandle.WaitOne(1200, false) && tc.Connected;
                    try { tc.EndConnect(ar); } catch { probe = false; }
                }
            }
            catch { probe = false; }
            if (!probe)
            {
                PushNetSimLog("本机代理端口 " + NetSim.Port + " 连不上（代理未启动或已崩溃），已取消配置");
                PushNetSimLog("车机代理未写入，网络保持原状");
                try { NetSim.Stop(); } catch { }
                PushNetSimState(false);
                return;
            }
            PushNetSimLog("代理端口探活通过：" + NetSim.Port);

            string proxyHost = revOk ? "127.0.0.1" : ip;
            PushNetSimLog("代理将指向 " + proxyHost + ":" + NetSim.Port
                          + (revOk ? "（USB 反向隧道）" : "（局域网）"));

            // 把车机代理指向本机（settings put 不需要 root）
            Thread th = new Thread(new ThreadStart(delegate()
            {
                string o = "", e = "";
                try
                {
                    /* 2026-11-27：三个键一起写。
                       很多 ROM 的 App 读的是 global_http_proxy_host/port，
                       只写 http_proxy 会出现"配置完不生效" —— 正是用户反馈的现象。 */
                    /* 三次 settings put 合成一条命令执行，一旦被中途打断，
                       后面的键就丢了（实测：只写进 http_proxy，另外两个还是 null）。
                       分开调用还有一个好处：哪一条失败，日志里能精确指出来。 */
                    string[] keys = new string[] {
                        "settings put global http_proxy " + proxyHost + ":" + NetSim.Port,
                        "settings put global global_http_proxy_host " + proxyHost,
                        "settings put global global_http_proxy_port " + NetSim.Port
                    };
                    int rcW = 0;
                    string eW = "";
                    for (int k = 0; k < keys.Length; k++)
                    {
                        string ko = "", ke = "";
                        int r1 = App.ShellCallQuiet(App.CUR, keys[k], out ko, out ke);
                        if (r1 != 0)
                        {
                            rcW = r1;
                            eW = (ke ?? "").Trim();
                            PushNetSimLog("第 " + (k + 1) + " 个代理键写入失败(rc=" + r1 + " " + eW + ")：" + keys[k]);
                        }
                    }

                    string back = "";
                    string eR = "";
                    int rcR = App.ShellCallQuiet(App.CUR,
                        "settings get global http_proxy; settings get global global_http_proxy_host; "
                        + "settings get global global_http_proxy_port", out back, out eR);
                    /* 2026-12-01（实测）：回读必须校验"三个值都在、且就是刚写的那三个"。
                       原来只把回读结果打出来，写失败时日志显示 "null / null /"，
                       用户和我们都不知道配没配上，只能靠后面 curl 失败去猜。 */
                    string got = (back ?? "").Replace("\r\n", "\n").Trim();
                    string[] lines = got.Split('\n');
                    bool wrote = rcW == 0 && lines.Length >= 3
                                 && lines[0].Trim() == proxyHost + ":" + NetSim.Port
                                 && lines[1].Trim() == proxyHost
                                 && lines[2].Trim() == NetSim.Port.ToString();
                    PushNetSimLog((wrote ? "已写代理三键：" : "代理三键**没写成功**：")
                                  + got.Replace("\n", " / ")
                                  + (rcW == 0 ? "" : "（写入 rc=" + rcW + " " + eW + "）")
                                  + (rcR == 0 ? "" : "（回读 rc=" + rcR + " " + ((eR ?? "").Trim()) + "）"));
                    if (!wrote)
                    {
                        PushNetSimLog("车机代理没配上，弱网不会生效 —— 已自动回滚，避免留下半套配置");
                        try
                        {
                            App.ShellCallQuiet(App.CUR,
                                "settings delete global http_proxy; settings delete global global_http_proxy_host; "
                                + "settings delete global global_http_proxy_port", out o, out e);
                            AdbCallTimeout(6000, new string[] { "reverse", "--remove", "tcp:" + NetSim.Port });
                        }
                        catch { }
                        try { NetSim.Stop(); } catch { }
                        PushNetSimState(false);
                        return;
                    }

                    /* 关键提示：改代理不会影响已经在跑的 App（它们只在启动时读一次）。 */
                    PushNetSimLog("提示：需重启目标应用（或重新发起请求）才生效；"
                                  + "不走系统代理的 App（原生 socket / UDP）不受本工具影响。");
                }
                catch (Exception ex) { PushNetSimLog("设置代理失败：" + ex.Message); }
            }));
            th.IsBackground = true;
            th.Start();

            if (_netStatThread == null)
            {
                _netStatThread = new Thread(new ThreadStart(delegate()
                {
                    while (true)
                    {
                        Thread.Sleep(800);
                        if (!NetSim.Running) { _netStatThread = null; break; }
                        try
                        {
                            PushOnUi(
                                "{\"kind\":\"netsimstat\",\"up\":" + NetSim.UpBytes
                                + ",\"down\":" + NetSim.DownBytes
                                + ",\"conns\":" + NetSim.ConnTotal
                                + ",\"active\":" + NetSim.ConnActive + "}");
                        }
                        catch { }
                    }
                }));
                _netStatThread.IsBackground = true;
                _netStatThread.Start();
            }
        }

        // 带硬超时的 adb 调用（弱网停止链路专用）。
        // 不能用 App.AdbCall 的 30 秒默认值：通道一旦拥塞，停止流程会自己卡死，
        // 用户看到的是"点了停止，整个工具没反应"。
        private int _lastAdbRc = -999;
        private bool AdbCallTimeout(int timeoutMs, string[] args)
        {
            try
            {
                List<string> argv = new List<string>();
                for (int i = 0; i < args.Length; i++) argv.Add(args[i]);
                string o = "", e = "";
                bool to = false;
                int rc = App.RunRaw(argv, timeoutMs, out o, out e, out to, true);
                _lastAdbRc = to ? 124 : rc;
                _lastAdbErr = (e ?? "").Trim();
                return !to && rc == 0;
            }
            catch (Exception ex) { _lastAdbRc = -1; _lastAdbErr = ex.Message; return false; }
        }
        private string _lastAdbErr = "";

        private void RunNetSimStop()
        {
            /* 2026-11-30（实测 P0）：顺序错了会把 adb 拖死。
               原来先 NetSim.Stop() 再清代理再撤 reverse —— 代理端口一关，
               车机上还指着 127.0.0.1:P 的连接全部堆积在 adbd 的转发通道里，
               结果是 adb shell / adb devices 一起超时（实测复现）。

               2026-12-01（再次实测，仍未彻底）：改成"清键 → 等 1.5 秒 → 关代理 →
               撤 reverse"后，停止仍然会留尾巴。现场复现：三键已清、8888 已关，
               但 `adb reverse --list` 还挂着 UsbFfs tcp:8888；紧接着
               `adb reverse --remove-all` 卡死，`adb devices` 也一起超时。
               原因：撤 reverse 排在最后，且用的是 30 秒默认超时 —— 此时设备侧
               还在疯狂重连，adb 的控制通道被占满，remove 根本排不上队。

               现在的顺序：清键（不再新增代理请求）→ 关 PC 监听（设备侧重连立即失败）
               → 撤 reverse（6 秒硬超时，绝不拖住流程）→ 等连接退场 → 彻底收尾。 */
            Thread th = new Thread(new ThreadStart(delegate()
            {
                string o = "", e = "";
                try
                {
                    App.ShellCallQuiet(App.CUR,
                        "settings delete global http_proxy; settings delete global global_http_proxy_host; "
                        + "settings delete global global_http_proxy_port", out o, out e);
                    /* 2026-12-01（实测）："已清除"这句话必须回读确认后才敢说。
                       用户验收的就是"取消配置之后环境干净"，只发一条 delete 就宣布成功，
                       一旦那条命令被杀/被 ROM 忽略，车机还挂着死代理，谁也看不出来。 */
                    string chk = "", dummy = "";
                    App.ShellCallQuiet(App.CUR,
                        "settings get global http_proxy; settings get global global_http_proxy_host; "
                        + "settings get global global_http_proxy_port", out chk, out dummy);
                    string chkClean = (chk ?? "").Replace("\r\n", "\n").Trim();
                    bool clean = chkClean.Replace("\n", "|").Replace("null", "").Replace("|", "").Trim().Length == 0;
                    PushNetSimLog(clean
                        ? "已清除车机代理（三个键已回读确认为 null）"
                        : ("清除后仍有残留：" + chkClean.Replace("\n", " / ") + "（请重启车机或手工 settings delete）"));

                    // 先关 PC 端监听：adb server 转发过来的 OPEN 立刻失败，
                    // 设备侧的重连会快速结束，控制通道才腾得出来。
                    try { NetSim.StopListening(); } catch { }

                    bool revGone = AdbCallTimeout(6000,
                        new string[] { "reverse", "--remove", "tcp:" + NetSim.Port });
                    PushNetSimLog(revGone
                        ? "已撤销 adb reverse 隧道"
                        : ("撤销 reverse 失败（rc=" + _lastAdbRc + " " + _lastAdbErr + "）"
                           + " —— 已跳过，避免拖死 adb（可稍后按 :rr 清理）"));

                    // 给已有连接一点时间退场，再关掉剩余连接
                    Thread.Sleep(600);
                    try { NetSim.Stop(); } catch { }
                    PushNetSimState(false);
                }
                catch (Exception ex)
                {
                    PushNetSimLog("停止失败：" + ex.Message);
                    try { NetSim.Stop(); } catch { }
                    PushNetSimState(false);
                }
            }));
            th.IsBackground = true;
            th.Start();
        }

        private void PushFsList(string side, string path, string parent,
                               List<App.FsEntry> items, string err, int seq)
        {
            try
            {
                StringBuilder sb = new StringBuilder(512 + items.Count * 120);
                // T14a：seq 原样回传，前端用它丢掉乱序到达的旧响应
                sb.Append("{\"kind\":\"fslist\",\"seq\":").Append(seq)
                  .Append(",\"side\":").Append(Json(side))
                  .Append(",\"path\":").Append(Json(path))
                  .Append(",\"parent\":").Append(Json(parent == null ? "" : parent))
                  .Append(",\"err\":").Append(Json(err))
                  .Append(",\"items\":[");
                for (int i = 0; i < items.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    App.FsEntry e = items[i];
                    sb.Append("{\"name\":").Append(Json(e.Name))
                      .Append(",\"path\":").Append(Json(e.Path))
                      .Append(",\"dir\":").Append(e.IsDir ? "true" : "false")
                      .Append(",\"link\":").Append(e.IsLink ? "true" : "false")
                      .Append(",\"size\":").Append(e.Size)
                      .Append(",\"time\":").Append(Json(e.Time))
                      .Append(",\"perm\":").Append(Json(e.Perm))
                      .Append(",\"sizeText\":").Append(Json(App.FsSizeText(e)))
                      .Append('}');
                }
                sb.Append("]}");
                PushOnUi(sb.ToString());
            }
            catch (Exception ex) { GuiEntry.Dump("PushFsList", ex); }
        }

        // 搜索：走后台线程，结果一次性回包（本地万级目录也就几百毫秒）
        // seq 由前端递增，用于丢弃"旧搜索"的迟到回包（用户改了关键词又敲了一次）
        private void RunFsSearch(string side, string root, string q, int seq)
        {
            Thread th = new Thread(new ThreadStart(delegate()
            {
                string err = "";
                List<App.FsEntry> items = new List<App.FsEntry>();
                bool truncated = false;
                long ms = 0;
                System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                App.FS_SEARCH_CANCEL = false;   // 每次新搜索先清标志
                try
                {
                    if (side == "dev")
                    {
                        // 设备：默认只在 /sdcard 下搜（/ 下 permission denied 太多且极慢）
                        items = App.FsDeviceSearch(root, q, 500, 6, out truncated, out err);
                    }
                    else
                    {
                        items = App.FsLocalSearch(root, q, 500, 8, out truncated, out err);
                    }
                }
                catch (Exception ex)
                {
                    err = ex.Message;
                    items = new List<App.FsEntry>();
                }
                sw.Stop();
                ms = sw.ElapsedMilliseconds;
                if (items == null) items = new List<App.FsEntry>();

                FinishInvoke(delegate { PushFsSearch(side, root, q, seq, items, truncated, err, ms); });
            }));
            th.IsBackground = true;
            th.Start();
        }

        private void PushFsSearch(string side, string root, string q, int seq,
                                  List<App.FsEntry> items, bool truncated, string err, long ms)
        {
            try
            {
                StringBuilder sb = new StringBuilder(512 + items.Count * 120);
                sb.Append("{\"kind\":\"fssearchdone\",\"side\":").Append(Json(side))
                  .Append(",\"root\":").Append(Json(root))
                  .Append(",\"q\":").Append(Json(q))
                  .Append(",\"seq\":").Append(seq)
                  .Append(",\"truncated\":").Append(truncated ? "true" : "false")
                  .Append(",\"ms\":").Append(ms)
                  .Append(",\"err\":").Append(Json(err))
                  .Append(",\"items\":[");
                for (int i = 0; i < items.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    App.FsEntry e = items[i];
                    sb.Append("{\"name\":").Append(Json(e.Name))
                      .Append(",\"path\":").Append(Json(e.Path))
                      .Append(",\"dir\":").Append(e.IsDir ? "true" : "false")
                      .Append(",\"link\":").Append(e.IsLink ? "true" : "false")
                      .Append(",\"size\":").Append(e.Size)
                      .Append(",\"time\":").Append(Json(e.Time))
                      .Append(",\"perm\":").Append(Json(e.Perm))
                      .Append(",\"sizeText\":").Append(Json(App.FsSizeText(e)))
                      .Append('}');
                }
                sb.Append("]}");
                PushOnUi(sb.ToString());
            }
            catch (Exception ex) { GuiEntry.Dump("PushFsSearch", ex); }
        }

        private void RunFsList(string side, string path, int seq)
        {
            /* 2026-11-27（D6）：设备侧没连设备时直接返回"未连接"，
               不要发 adb 命令 —— 空结果会被前端翻译成"目录不存在"，
               把"没插线"误导成"路径错了"。 */
            if (string.Equals(side, "dev", StringComparison.OrdinalIgnoreCase)
                && (App.OFFLINE || App.DEVN == 0))
            {
                PushOnUi("{\"kind\":\"fslist\",\"seq\":" + seq
                       + ",\"side\":\"dev\",\"path\":" + Json(path)
                       + ",\"parent\":" + Json("")
                       + ",\"err\":" + Json("未连接设备：请插线或点右上角设备徽章刷新后重试")
                       + ",\"items\":[]}");
                return;
            }

            Thread th = new Thread(new ThreadStart(delegate()
            {
                string err = "";
                string parent = "";
                List<App.FsEntry> items = null;
                // T14a-2：超时自动重试一次。设备上 /sdcard/Android/data 这类大目录
                // 首次 ls 常顶到 30s 上限（遍历 + FUSE），第二次往往命中页缓存。
                // 只对"超时"重试 —— 权限不足/目录不存在重试没有意义。
                for (int attempt = 1; attempt <= 2; attempt++)
                {
                    err = "";
                    try
                    {
                        if (side == "dev")
                        {
                            items = App.FsDeviceList(path, out err);
                            parent = App.FsDeviceParent(path);
                        }
                        else
                        {
                            items = App.FsLocalList(path, out err);
                            parent = App.FsLocalParent(path);
                        }
                    }
                    catch (Exception ex)
                    {
                        err = ex.Message;
                        items = new List<App.FsEntry>();
                    }
                    bool timedOut = (err != null && err.IndexOf("超时") >= 0);
                    if (!timedOut || attempt == 2) break;
                }
                if (items == null) items = new List<App.FsEntry>();

                FinishInvoke(delegate { PushFsList(side, path, parent, items, err, seq); });
            }));
            th.IsBackground = true;
            th.Start();
        }

        private void PushFsProgBytes(long sent, long total, string name)
        {
            try
            {
                PushOnUi(
                    "{\"kind\":\"fsprog\",\"done\":0,\"total\":1,\"name\":" + Json(name)
                    + ",\"bytes\":" + sent + ",\"bytesTotal\":" + total + "}");
            }
            catch { }
        }

        private void PushFsProg(int done, int total, string name)
        {
            try
            {
                PushOnUi(
                    "{\"kind\":\"fsprog\",\"done\":" + done + ",\"total\":" + total
                    + ",\"name\":" + Json(name) + "}");
            }
            catch { }
        }

        private void RunFsCopy(string dir, string dst, string srcJoined)
        {
            // src 用换行分隔（Windows 文件名不允许换行，设备侧极端情况忽略）
            List<string> src = new List<string>();
            if (!string.IsNullOrEmpty(srcJoined))
            {
                string[] parts = srcJoined.Split('\n');
                for (int i = 0; i < parts.Length; i++)
                {
                    string t = parts[i].Trim();
                    if (t.Length > 0) src.Add(t);
                }
            }
            if (src.Count == 0 || string.IsNullOrEmpty(dst))
            {
                try { PushOnUi("{\"kind\":\"fsack\",\"ok\":false,\"msg\":\"没有选择文件\"}"); }
                catch { }
                return;
            }

            Thread th = new Thread(new ThreadStart(delegate()
            {
                App.FS_CANCEL = false;
                List<string> failed = new List<string>();
                int okCount = 0;
                try
                {
                    List<string> errs = new List<string>();

                    // 单文件走"流式 + 字节进度"；目录仍交给 adb push/pull（按文件计数）
                    if (dir == "down" && src.Count == 1 && !App.FsDevIsDir(src[0]))
                    {
                        string name = App.LastSeg(src[0]);
                        long total = App.FsDevFileSize(src[0]);
                        try { Directory.CreateDirectory(dst); } catch { }
                        string target = Path.Combine(dst, name);
                        if (File.Exists(target) || Directory.Exists(target))
                            target = Path.Combine(dst, App.FsTimeStampName(name));

                        string e1 = "";
                        bool okOne = App.FsCopyDownStream(src[0], target, total,
                            delegate(long sent, long tot)
                            {
                                FinishInvoke(delegate { PushFsProgBytes(sent, tot, name); });
                            }, out e1);
                        if (okOne) okCount++;
                        else failed.Add(name + "：" + e1);
                    }
                    else if (dir != "down" && src.Count == 1 && File.Exists(src[0]))
                    {
                        string name = Path.GetFileName(src[0]);
                        long total = new FileInfo(src[0]).Length;
                        string target = App.JoinDev(dst, name);
                        if (App.FsDeviceExists(target)) target = App.JoinDev(dst, App.FsTimeStampName(name));

                        string e2 = "";
                        bool okOne = App.FsCopyUpStream(src[0], target, total,
                            delegate(long sent, long tot)
                            {
                                FinishInvoke(delegate { PushFsProgBytes(sent, tot, name); });
                            }, out e2);
                        if (okOne) okCount++;
                        else failed.Add(name + "：" + e2);
                    }
                    else if (dir == "down")
                    {
                        okCount = App.FsPull(src, dst, delegate(int d, int t, string n)
                        {
                            FinishInvoke(delegate { PushFsProg(d, t, n); });
                        }, out failed);
                    }
                    else
                    {
                        okCount = App.FsPush(src, dst, delegate(int d, int t, string n)
                        {
                            FinishInvoke(delegate { PushFsProg(d, t, n); });
                        }, out failed);
                    }
                }
                catch (Exception ex)
                {
                    failed.Add(ex.Message);
                    GuiEntry.Dump("RunFsCopy", ex);
                }

                bool cancel = App.FS_CANCEL;
                App.FS_CANCEL = false;

                FinishInvoke(delegate
                {
                    try
                    {
                        StringBuilder sb = new StringBuilder();
                        sb.Append("{\"kind\":\"fsdone\",\"dir\":").Append(Json(dir))
                          .Append(",\"dst\":").Append(Json(dst))
                          .Append(",\"count\":").Append(okCount)
                          .Append(",\"cancel\":").Append(cancel ? "true" : "false")
                          .Append(",\"failed\":[");
                        for (int i = 0; i < failed.Count && i < 5; i++)
                        {
                            if (i > 0) sb.Append(',');
                            sb.Append(Json(failed[i]));
                        }
                        sb.Append("]}");
                        PushOnUi(sb.ToString());
                    }
                    catch { }
                });
            }));
            th.IsBackground = true;
            th.Start();
        }

        private void RunFsOp(string op, string side, string path, string name)
        {
            Thread th = new Thread(new ThreadStart(delegate()
            {
                bool ok = false;
                string err = "";
                try
                {
                    bool dev = (side == "dev");
                    if (op == "mkdir")
                    {
                        string dir = path;
                        ok = dev ? App.FsDeviceMkdir(dir, name, out err) : App.FsLocalMkdir(dir, name, out err);
                    }
                    else if (op == "del")
                    {
                        List<string> one = new List<string>();
                        one.Add(path);
                        ok = dev ? App.FsDeviceDelete(one, out err) : App.FsLocalDelete(one, out err);
                    }
                    else if (op == "rename")
                    {
                        ok = dev ? App.FsDeviceRename(path, name, out err) : App.FsLocalRename(path, name, out err);
                    }
                    else
                    {
                        err = "未知操作：" + op;
                    }
                }
                catch (Exception ex) { err = ex.Message; }

                FinishInvoke(delegate
                {
                    try
                    {
                        PushOnUi(
                            "{\"kind\":\"fsack\",\"ok\":" + (ok ? "true" : "false")
                            + ",\"op\":" + Json(op) + ",\"side\":" + Json(side)
                            + ",\"msg\":" + Json(err) + "}");
                    }
                    catch { }
                });
            }));
            th.IsBackground = true;
            th.Start();
        }

        // 跑「原来的前台指令」：走和命令行完全相同的 Dispatch，
        // 所以 :pkg now / :front / :fstop / :apk 的行为、判定、提示一个字都不变，
        // 只是输出源标成 3（进 APK 面板，而不是反馈区）。
        private void RunApkCmd(string cmd)
        {
            string c = App.NormalizeLead(((cmd == null) ? "" : cmd).Trim());
            if (c.Length == 0)
            {
                PushApkAck(false, "没有指定命令", "cmd");
                return;
            }
            RunApkJob(delegate
            {
                App.Dispatch(c);
                return App.CMD_OK;
            }, c);
        }

        // 查当前前台：APK 面板里当"加入列表"的来源，等价于原来的 :pkg now
        private void RunApkFront()
        {
            RunApkJob(delegate
            {
                string pkg = App.QueryForegroundPkg();
                if (pkg.Length == 0)
                {
                    try { Console.WriteLine("  \u00D7 没有识别出前台应用（可能停在锁屏或系统界面）"); }
                    catch { }
                    return false;
                }
                /* 2026-11-28：合并「查询前台包名」——一并解析前台 Activity，
                   原来那两条命令（apkfront / :front）能力重复，现在一个按钮给全。 */
                /* 2026-11-28 实测修正：`cmd package resolve-activity --brief <pkg>`
                   在车机 Launcher 这类没有 LAUNCHER intent 的应用上返回 "No activity found"。
                   改成三路兜底：
                     ① dumpsys window 的 mCurrentFocus（最准，前台就是它）
                     ② cmd package resolve-activity（普通应用可用）
                     ③ dumpsys activity top 的第一条 ACTIVITY（兜底） */
                string act = "";
                try
                {
                    string[] cmds = new string[] {
                        "dumpsys window 2>/dev/null | grep -m1 mCurrentFocus",
                        "cmd package resolve-activity --brief -a android.intent.action.MAIN -c android.intent.category.LAUNCHER " + pkg,
                        "dumpsys activity top 2>/dev/null | grep -m1 ACTIVITY"
                    };
                    for (int ci = 0; ci < cmds.Length && act.Length == 0; ci++)
                    {
                        string o = "", e = "";
                        try { App.ShellCall(App.CUR, cmds[ci], out o, out e); } catch { }
                        string txt = (o ?? "").Replace("\r", "");
                        string[] ls = txt.Split('\n');
                        for (int i = 0; i < ls.Length; i++)
                        {
                            string t = ls[i].Trim();
                            int u = t.IndexOf('/');
                            if (u <= 0) continue;
                            // 从 "mCurrentFocus=Window{... u0 pkg/act}" 这种格式里抽出组件名
                            int sp = t.LastIndexOf(' ', u);
                            string cand = sp >= 0 ? t.Substring(sp + 1) : t;
                            cand = cand.Trim('}', ' ', '"');
                            int sp2 = cand.IndexOf(' ');      // 后面还有 " 4ae2a5 pid=..." 之类的尾巴
                            if (sp2 > 0) cand = cand.Substring(0, sp2);
                            if (cand.IndexOf('/') > 0 && cand.IndexOf('.') > 0
                                && cand.StartsWith(pkg, StringComparison.OrdinalIgnoreCase))
                            { act = cand; break; }
                        }
                    }
                }
                catch { }
                try
                {
                    Console.WriteLine("  前台包名      " + pkg);
                    Console.WriteLine("  前台 Activity  " + (act.Length > 0 ? act : "（未取到）"));
                }
                catch { }
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        try
                        {
                            PushOnUi(
                                "{\"kind\":\"apkfront\",\"pkg\":" + Json(pkg)
                                + ",\"act\":" + Json(act) + "}");
                        }
                        catch { }
                    });
                }
                catch { }
                return true;
            }, "查前台应用");
        }

        // ---------------- 无线 adb ----------------
        // 连接要跑 adb tcpip（会让 adbd 重启）+ 等设备回来 + connect + 校验，
        // 全程可能 10 秒，必须放后台线程 —— 在 UI 线程上做窗口会直接卡住。
        private void RunWadbJob(string act, string host, string code)
        {
            Thread th = new Thread(new ThreadStart(delegate()
            {
                bool ok = false;
                string ip = "";
                string err = "";
                try
                {
                    if (act == "pair")
                    {
                        try { Console.WriteLine(); Console.WriteLine("  无线调试：正在配对（Android 11+）…"); } catch { }
                        ok = App.WadbPair(host, code, out err);
                        if (!ok) { try { Console.WriteLine("  × " + err); } catch { } }
                    }
                    else if (act == "disconnect")
                    {
                        try { Console.WriteLine(); Console.WriteLine("  无线调试：正在断开 …"); } catch { }
                        ok = App.WadbDisconnect(host, out err);
                        if (ok)
                        {
                            App.WADB_IP = "";
                            try { Console.WriteLine("  √ 已断开无线连接"); } catch { }
                        }
                        else
                        {
                            try { Console.WriteLine("  × " + err); } catch { }
                        }
                    }
                    else
                    {
                        try
                        {
                            Console.WriteLine();
                            Console.WriteLine("  无线调试：切换到 TCP 模式（adbd 会重启，USB 会瞬断 1~3 秒）…");
                        }
                        catch { }

                        ok = App.WadbConnect(host, out ip, out err);
                        if (ok)
                        {
                            try { Console.WriteLine("  √ 已连接 " + ip + "，可以拔掉 USB 了"); } catch { }
                        }
                        else
                        {
                            try { Console.WriteLine("  × " + err); } catch { }
                        }
                    }
                }
                catch (Exception ex)
                {
                    ok = false;
                    err = ex.Message;
                    GuiEntry.Dump("RunWadbJob", ex);
                }

                FinishInvoke(delegate
                {
                    PushWadb(ok, ip, err);
                    // 连接/断开都会改变设备列表，重推一次状态刷新徽章
                    PushStatus(App.DEVN > 0, 0, ok ? "无线已连接" : null);
                });
            }));
            th.IsBackground = true;
            th.Start();
        }

        private void PushWadb(bool ok, string ip, string msg)
        {
            try
            {
                PushOnUi(
                    "{\"kind\":\"wadb\",\"ok\":" + (ok ? "true" : "false")
                    + ",\"ip\":" + Json(ip)
                    + ",\"msg\":" + Json(msg) + "}");
            }
            catch { }
        }

        // run 里出现 $1..$9 / $* 就说明这条命令需要参数
        private static bool HasArgPlaceholder(string run)
        {
            if (string.IsNullOrEmpty(run)) return false;
            if (run.IndexOf("$*") >= 0) return true;
            for (int i = 1; i <= 9; i++)
            {
                if (run.IndexOf("$" + i) >= 0) return true;
            }
            return false;
        }

        // ---------------- 极简 JSON 辅助（避免引第三方库） ----------------

        // 数字字段：找不到 / 解析失败一律给 -1，让调用方自己判非法
        private static int GetInt(string json, string name)
        {
            string v = GetField(json, name);
            int n = 0;
            if (int.TryParse(v, out n)) return n;
            return -1;
        }

        // T1（2026-11-18）：原实现是"极简扫描"——跳过开头引号后一直取到下一个
        // `"` / `,` / `}`，**原样返回、不解转义**。后果不只是回显难看：
        //   ① 含双引号的命令被截断：`shell "settings delete global http_proxy"`
        //      到 C# 只剩 `shell \`（扫描器遇到 `\"` 里的 `"` 就停）；
        //   ② UNC 路径 `\\server\share` 变成 `\\\\server\share`，Windows 不一定纠得回来；
        //   ③ 回显（PushEcho 经 Json 再转义）与实际执行的字符串不是同一个来源。
        // 现在按 JSON 规则扫描 + 解码：遇 `\` 跳过一个字符（这样 `\"` 不会当成结束引号），
        // 取值后解 `\\ \" \/ \b \f \n \r \t \uXXXX`。
        // 注意：**调用点不许再自己解一次** —— 会二次解码（`C:\temp` 变 TAB）。
        internal static string GetField(string json, string name)
        {
            if (json == null) return "";
            string key = "\"" + name + "\":";
            int i = json.IndexOf(key, StringComparison.Ordinal);
            if (i < 0) return "";
            i += key.Length;
            while (i < json.Length && (json[i] == ' ' || json[i] == '\t'
                                       || json[i] == '\r' || json[i] == '\n')) i++;
            if (i >= json.Length) return "";

            // 非字符串值（数字 / true / false / null）：原样取到 , 或 }
            if (json[i] != '"')
            {
                int k = i;
                while (k < json.Length && json[k] != ',' && json[k] != '}') k++;
                return json.Substring(i, k - i).Trim();
            }

            i++;                                  // 跳过开引号
            StringBuilder sb = new StringBuilder();
            while (i < json.Length)
            {
                char c = json[i];
                if (c == '"') break;              // 未转义的引号 = 值结束
                if (c != '\\') { sb.Append(c); i++; continue; }
                i++;
                if (i >= json.Length) break;
                char e = json[i];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (i + 4 < json.Length)
                        {
                            try
                            {
                                sb.Append((char)Convert.ToInt32(json.Substring(i + 1, 4), 16));
                            }
                            catch { /* 非法 \u —— 保守丢弃这四个字符 */ }
                            i += 4;
                        }
                        break;
                    default:
                        // 非法转义：按字面保留（宁可多一个反斜杠，也不要吞掉用户输入）
                        sb.Append(e);
                        break;
                }
                i++;
            }
            return sb.ToString();
        }

        private static string Json(string s)
        {
            if (s == null) return "\"\"";
            StringBuilder sb = new StringBuilder(s.Length + 2);
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        // ==================== A17：内嵌 scrcpy（投屏画在应用里，可点击） ====================
        //
        // 为什么这么做：内置抓帧通道是 screencap 轮询，单帧受"设备编码 / 链路带宽"限制，
        // 无线 adb 上只有 1~2fps，这是协议上限，怎么调都到不了 30fps。scrcpy 走的是
        // h264 视频流 + 客户端解码，30~60fps 且输入事件直连设备 —— 所以"高帧率 + 跟手"
        // 只能靠它。剩下的问题只是"别弹到应用外面去"，也就是把它的 SDL 窗口 SetParent
        // 到我们自己的一个 Panel 上。
        //
        // 层级关系：WebView2 和 Panel 都是 Form 的子窗口，按 z-order 排。
        // Panel 后创建 + BringToFront 就压在 WebView2 上方；页面只需要告诉我们
        // "那块区域在窗口里占多少比例"，剩下的定位由这里算。
        //
        // 为什么用比例而不是像素：页面受 ZoomFactor（字号设置 0.90/1.00/1.15）和
        // 系统 DPI 双重缩放，CSS px 换成客户区像素要乘两个系数，任一处不同步就错位；
        // 传 0~1 的比例则与缩放无关。

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool MoveWindow(IntPtr hWnd, int x, int y, int w, int h, bool repaint);

        private void ExecJs(string js)
        {
            try
            {
                if (_web != null && _web.CoreWebView2 != null)
                    _web.CoreWebView2.ExecuteScriptAsync(js);
            }
            catch { }
        }


        // ---------------- 关闭清理 ----------------

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            _closing = true;          // A17：任何关闭路径都置位，避免重复进清理
            try { _tick.Stop(); } catch { }

            // 【需求6】停掉 track-devices 监听线程。
            // IsBackground=true 保证进程能退出，但显式 Stop 能让 socket
            // 尽快释放，避免关窗瞬间还在跑的重连把状态写脏。
            try { App.DeviceWatcher.Stop(); } catch { }
            // 2026-11-17 O7：这里原来调 _worker[i].Abort()，换成协作式取消。
            //
            // 为什么必须换：ThreadAbortException 会被注入到**任意指令点**，
            // 可能正好在持锁、写文件、或 adb 的同步读中间 —— 现场表现是
            // 偶发 gui_error.log 里出现半截堆栈、或 ini 被写坏半行。
            // 而且 Abort 在 .NET Framework 上并不保证线程真的退出，
            // 真要停得住还得靠 Join / 看门狗，等于多背一层不确定性。
            //
            // 现在的顺序（和 StopWorker 完全一致，不另造机制）：
            //   ① 置本槽停止标记 + 杀掉本槽 adb 子进程（阻塞在 ReadLine 上的
            //      线程会立刻拿到 EOF 返回，这是能真正"叫醒"它的东西）
            //   ② 置 GUISTOP（纯 sleep 轮询的长等待命令靠它退出）
            //   ③ 给全部 worker 一个总预算 1.2s 体面退出（Join）
            //   ④ 超预算的不再硬杀 —— 它们都是 IsBackground=true，
            //      进程退出时随 CLR 一起收掉；winclose 路径另有 2.5s 看门狗兜底
            try
            {
                for (int i = 0; i < MAX_SLOT; i++)
                {
                    _stopRequested[i] = true;
                    try { App.KillRunning(i); } catch { }
                }
                App.GUISTOP = true;

                int budget = 1200;
                for (int i = 0; i < MAX_SLOT && budget > 0; i++)
                {
                    Thread th = _worker[i];
                    if (th == null || !th.IsAlive) continue;
                    long t0 = Environment.TickCount;
                    try { th.Join(budget); } catch { }
                    budget -= (int)(Environment.TickCount - t0);
                }
            }
            catch { }

            try
            {
                using (System.IO.StreamWriter so = new System.IO.StreamWriter(Console.OpenStandardOutput(), Encoding.UTF8))
                {
                    so.AutoFlush = true;
                    Console.SetOut(so);
                }
                App.GUI_COLOR_HOOK = null;
            }
            catch { }

            base.OnFormClosing(e);
        }
    }
}
