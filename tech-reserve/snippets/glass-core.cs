// ============================================================================
// glass-core.cs · 液态玻璃核心算法（C# / WinForms 版）
// 来源：x01 LiquidGlass.cs（画心人 simot0etf，MIT）
// 这是唯一与本项目同技术栈（.NET Framework）的实现，可直接搬
// ============================================================================

using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

static class GlassCore
{
    // --------------------------------------------------------------------
    // 1) 圆角矩形距离场：里面是负数，越靠边越接近 0
    // --------------------------------------------------------------------
    public static float SdRoundRect(float px, float py, float hw, float hh, float r)
    {
        float qx = Math.Abs(px) - hw + r, qy = Math.Abs(py) - hh + r;
        float ox = Math.Max(qx, 0), oy = Math.Max(qy, 0);
        return (float)Math.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0) - r;
    }

    static float Smooth(float a, float b, float x)
    {
        float t = Math.Max(0, Math.Min(1, (x - a) / (b - a)));
        return t * t * (3 - 2 * t);
    }

    // --------------------------------------------------------------------
    // 2) 位移图：每个像素"离边多远 / 往哪偏 / 偏多少"
    //    调用方要缓存：尺寸和 scale 不变就不要重算（一次 6 万次循环）
    // --------------------------------------------------------------------
    public sealed class DisplaceMap
    {
        public int W, H;
        public float Scale = -1;
        public float[] Dx, Dy, Sd, Nx, Ny;   // 横移 / 纵移 / 距离 / 法线

        public bool Valid(int w, int h, float scale) =>
            W == w && H == h && Math.Abs(Scale - scale) < 1e-4f;
    }

    public static void BuildMap(DisplaceMap m, int W, int H, int pad,
                                float radius, float bezel, float strength, float scale)
    {
        m.W = W; m.H = H; m.Scale = scale;
        int n = W * H;
        m.Dx = new float[n]; m.Dy = new float[n]; m.Sd = new float[n];
        m.Nx = new float[n]; m.Ny = new float[n];

        float hw = (W - pad * 2) * 0.5f * scale;
        float hh = (H - pad * 2) * 0.5f * scale;
        float r  = Math.Min(radius * scale, Math.Min(hw, hh));
        float cx = W * 0.5f, cy = H * 0.5f;

        for (int y = 0; y < H; y++)
        for (int x = 0; x < W; x++)
        {
            int i = y * W + x;
            float px = x + 0.5f - cx, py = y + 0.5f - cy;
            float sd = SdRoundRect(px, py, hw, hh, r);
            m.Sd[i] = sd;
            if (sd >= 0.5f) continue;               // 玻璃外面，不处理

            // 法线：用中心差分
            float nx = SdRoundRect(px + 0.5f, py, hw, hh, r) - SdRoundRect(px - 0.5f, py, hw, hh, r);
            float ny = SdRoundRect(px, py + 0.5f, hw, hh, r) - SdRoundRect(px, py - 0.5f, hw, hh, r);
            float len = (float)Math.Sqrt(nx * nx + ny * ny) + 1e-6f;
            nx /= len; ny /= len;

            float t = Math.Max(0, Math.Min(1, -sd / bezel));
            float bend = (1 - t) * (1 - t) * strength;   // ← 离边越近，弯得越厉害

            m.Dx[i] = -nx * bend;
            m.Dy[i] = -ny * bend;
            m.Nx[i] = nx; m.Ny[i] = ny;
        }
    }

    // --------------------------------------------------------------------
    // 3) 双线性取色（BGRA 字节数组）
    // c = 0(B) / 1(G) / 2(R)
    // 不做双线性，边缘会出现一格一格的锯齿
    // --------------------------------------------------------------------
    public static float Sample(byte[] p, int stride, int w, int h, float x, float y, int c)
    {
        if (x < 0) x = 0;
        if (y < 0) y = 0;
        if (x > w - 1.001f) x = w - 1.001f;
        if (y > h - 1.001f) y = h - 1.001f;

        int x0 = (int)x, y0 = (int)y;
        float fx = x - x0, fy = y - y0;
        int i = y0 * stride + x0 * 4 + c;

        return (p[i] * (1 - fx) + p[i + 4] * fx) * (1 - fy)
             + (p[i + stride] * (1 - fx) + p[i + stride + 4] * fx) * fy;
    }

    // --------------------------------------------------------------------
    // 4) 主渲染：把"背景位图"画成"玻璃"
    //    bg   = 窗口背景（玻璃要折射的就是它）
    //    rect = 玻璃在窗口里的位置
    //    返回一张已经画好玻璃的位图
    // --------------------------------------------------------------------
    public static Bitmap Render(Bitmap bg, Rectangle rect, int pad,
                                float radius, float bezel, float strength,
                                DisplaceMap cache)
    {
        int W = rect.Width, H = rect.Height;
        if (W <= 0 || H <= 0) return null;

        var under = new Bitmap(W, H, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(under))
            g.DrawImage(bg, new Rectangle(0, 0, W, H), rect, GraphicsUnit.Pixel);

        float scale = 1f;
        if (!cache.Valid(W, H, scale))
            BuildMap(cache, W, H, pad, radius, bezel, strength, scale);

        var bd = under.LockBits(new Rectangle(0, 0, W, H),
                                ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        int stride = bd.Stride;
        var src = new byte[stride * H];
        Marshal.Copy(bd.Scan0, src, 0, src.Length);
        var dst = (byte[])src.Clone();

        float hw = (W - pad * 2) * 0.5f * scale;
        float hh = (H - pad * 2) * 0.5f * scale;
        float r  = Math.Min(radius * scale, Math.Min(hw, hh));
        float cx = W * 0.5f, cy = H * 0.5f;

        for (int y = 0; y < H; y++)
        for (int x = 0; x < W; x++)
        {
            int i = y * W + x, o = y * stride + x * 4;

            // 阴影：只画在玻璃外面，向下偏 7px
            float sds = SdRoundRect(x + 0.5f - cx, y + 0.5f - cy - 7, hw, hh, r);
            float sh = 0.18f * (1 - Smooth(-6, 22, sds));
            float b0 = src[o] * (1 - sh);
            float g0 = src[o + 1] * (1 - sh);
            float r0 = src[o + 2] * (1 - sh);

            if (cache.Sd[i] < 0.5f)
            {
                // ② 折射 + ④ 彩边：RGB 偏移量错开
                float dx = cache.Dx[i], dy = cache.Dy[i];
                float rr = Sample(src, stride, W, H, x + dx * 1.06f, y + dy * 1.06f, 2);
                float gg = Sample(src, stride, W, H, x + dx,        y + dy,        1);
                float bb = Sample(src, stride, W, H, x + dx * 0.94f, y + dy * 0.94f, 0);
                rr = rr * 1.03f + 5; gg = gg * 1.03f + 5; bb = bb * 1.03f + 5;

                // ③ 高光：左上亮、右下反光（光方向 ≈ 左上 27°）
                float rim = 1 - Smooth(0, 1.5f, -cache.Sd[i]);
                float nx = cache.Nx[i], ny = cache.Ny[i];
                float lt = Math.Max(0, nx * -0.447f + ny * -0.894f);
                float rb = Math.Max(0, nx *  0.447f + ny *  0.894f);
                float m  = rim * (0.25f + 0.65f * lt + 0.3f * rb);
                rr += (255 - rr) * m; gg += (255 - gg) * m; bb += (255 - bb) * m;

                // 边缘抗锯齿
                float a = Math.Max(0, Math.Min(1, 0.5f - cache.Sd[i]));
                r0 += (rr - r0) * a; g0 += (gg - g0) * a; b0 += (bb - b0) * a;
            }

            dst[o]     = (byte)Math.Min(255, b0);
            dst[o + 1] = (byte)Math.Min(255, g0);
            dst[o + 2] = (byte)Math.Min(255, r0);
            dst[o + 3] = 255;
        }

        Marshal.Copy(dst, 0, bd.Scan0, dst.Length);
        under.UnlockBits(bd);
        return under;
    }

    // --------------------------------------------------------------------
    // 5) 玻璃上的文字：深色字 + 4px 白色描边
    //    玻璃是透的，纯白/纯黑都会在某些背景上看不清，只有描边法稳
    // --------------------------------------------------------------------
    public static void DrawTextReadable(Graphics g, string s, float size,
                                        FontStyle style, PointF at)
    {
        using (var path = new System.Drawing.Drawing2D.GraphicsPath())
        using (var ff = new FontFamily("Microsoft YaHei"))
        using (var fmt = new StringFormat {
            LineAlignment = StringAlignment.Center,
            Alignment = StringAlignment.Near })
        {
            path.AddString(s, ff, (int)style, size, at, fmt);
            using (var pen = new Pen(Color.FromArgb(190, 255, 255, 255), 4)
                   { LineJoin = System.Drawing.Drawing2D.LineJoin.Round })
                g.DrawPath(pen, path);
            using (var br = new SolidBrush(Color.FromArgb(28, 28, 30)))
                g.FillPath(br, path);
        }
    }

    // --------------------------------------------------------------------
    // 6) 弹簧（计时器版，15ms 一帧）
    //    写法比 JS 版简，但够用；ζ 用 0.7 的近似
    // --------------------------------------------------------------------
    public sealed class SpringScale
    {
        public float Value = 1f, Vel = 0f, Target = 1f;
        public void Step()
        {
            Vel = (Vel + (Target - Value) * 0.2f) * 0.7f;
            Value += Vel;
            if (Math.Abs(Target - Value) < 0.0005f && Math.Abs(Vel) < 0.0005f)
            { Value = Target; Vel = 0; }
        }
        public bool Done => Math.Abs(Target - Value) < 0.0005f && Math.Abs(Vel) < 0.0005f;
    }
}

// ============================================================================
// 用法：整个控件只需要一个"窗口背景位图"
//
//   var glass = GlassCore.Render(host.Bg, new Rectangle(Left, Top, W, H),
//                                pad: 18, radius: 26, bezel: 28, strength: 26,
//                                cache: myCache);
//   e.Graphics.DrawImageUnscaled(glass, 0, 0);
//
// 注意：cache 必须挂在控件实例上，尺寸不变就不要重建
// ============================================================================
