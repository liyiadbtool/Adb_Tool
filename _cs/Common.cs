// ============================================================================
//  Common.cs — 两个工具共用的纯函数工具（无状态，可被任意入口类复用）
//  日志工具(App) 与 中文发送工具(SendApp) 都会编译进本文件。
//
//  注意：为兼容系统自带 csc.exe（.NET 4.x 的 C# 5.0 编译器），
//        全程只用 C# 5.0 语法：不写 out var / out _ / 局部函数 / => 表达式体。
// ============================================================================
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace AdbLogExport
{
    // Util 是纯静态工具类，不持有跨命令状态（状态各自放在 App / SendApp 里）
    internal static class Util
    {
        // ==================== 控制台 ====================
        // 设置控制台标题。失败（如重定向环境）静默忽略。
        internal static void SetTitle(string title)
        {
            try { Console.Title = title; }
            catch { }
        }

        // 按任意键退出（交互式）；输入被重定向时不阻塞
        internal static void Pause()
        {
            Console.WriteLine();
            Console.Write("  按任意键退出 ...");
            try { Console.ReadKey(true); }
            catch { }
            Console.WriteLine();
        }

        // ==================== JSON ====================
        // 极简 JSON 字符串转义。2026-12-02（P2-16）：原来 GuiWeb.cs 与 Top5.cs 各有一份，
        // 控制字符一个写成 \uXXXX、一个写成空格；统一到这里，两边都转调。
        internal static string JsonStr(string s)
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
                        if (c < (char)0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        // 控制台宽度：取不到返回默认值
        internal static int ConsoleWidth(int def)
        {
            try
            {
                int w = Console.WindowWidth;
                if (w > 0) return w;
            }
            catch { }
            return def;
        }

        // ==================== 文本编码识别 ====================
        // 检测字节流编码：优先 BOM，否则尝试 UTF-8 严格校验，再退回 GBK(936)。
        // 返回：解码后的完整文本。
        internal static string DecodeText(byte[] bytes)
        {
            // 1. BOM 检测
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            {
                // UTF-16 BE：翻转后按 Unicode 解码
                byte[] flipped = new byte[bytes.Length - 2];
                for (int i = 2; i + 1 < bytes.Length; i += 2)
                {
                    flipped[i - 2] = bytes[i + 1];
                    flipped[i - 1] = bytes[i];
                }
                return Encoding.Unicode.GetString(flipped);
            }

            // 2. 无 BOM：尝试严格 UTF-8（失败会抛异常，则退回 GBK）
            try
            {
                Encoding utf8 = new UTF8Encoding(false, true);
                return utf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                return Encoding.GetEncoding(936).GetString(bytes);
            }
        }

        // ==================== URL 编码 ====================
        // 与 bat 版 [uri]::EscapeDataString 等价：空格->%20，中文->UTF-8 百分号编码。
        // 但 .NET 的 Uri.EscapeDataString 不编码 ! * ' ( ) 这五个字符，
        // 与 JavaScript encodeURIComponent 一致，对 scheme URI 而言是安全的。
        internal static string EscapeData(string s)
        {
            if (s == null) return "";
            return Uri.EscapeDataString(s);
        }

        // ==================== 进程调用（adb）====================
        // Windows 命令行参数转义（CommandLineToArgvW 规则）：
        //   含空格/制表符/引号 → 整体包引号；引号写成 \"；引号前的反斜杠翻倍；
        //   若整体被包进引号，结尾的反斜杠也要翻倍（否则 "D:\导出\" 会把收尾引号吃掉）。
        // 2026-12-02（代码规范审查 P1-P2-13）：原来只做 Replace("\"", "\\\"")，
        // 路径以反斜杠结尾时参数错位 —— 导出目录这类值刚好常见。
        internal static string QuoteArg(string a)
        {
            if (a == null) a = "";
            if (a.Length == 0) return "\"\"";
            if (a.IndexOfAny(new char[] { ' ', '\t', '"' }) < 0) return a;

            StringBuilder b = new StringBuilder(a.Length + 4);
            b.Append('"');
            int bs = 0;
            for (int i = 0; i < a.Length; i++)
            {
                char c = a[i];
                if (c == '\\') { bs++; continue; }
                if (c == '"')
                {
                    b.Append('\\', bs * 2 + 1);
                    b.Append('"');
                }
                else
                {
                    b.Append('\\', bs);
                    b.Append(c);
                }
                bs = 0;
            }
            b.Append('\\', bs * 2);
            b.Append('"');
            return b.ToString();
        }


        // 去掉字符串最外层一对引号（"C:\my dir" => C:\my dir）
        internal static string Unquote(string s)
        {
            if (s == null) return "";
            s = s.Trim();
            if (s.Length >= 2 && s[0] == '"' && s[s.Length - 1] == '"')
                return s.Substring(1, s.Length - 2).Trim();
            return s;
        }
    }
}
