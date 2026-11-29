# 03 · 边缘光 / 融球 / 玻璃叠玻璃

> 来源：x06（边缘光）x10 x12（融球）x01（叠玻璃）
> 三个"看起来玄、其实就一个公式"的效果。

---

## 一、边缘光：沿圆角矩形边框流动的彩色光

x06 复刻的是长按 iPhone 电源键呼出 Siri 时那一圈光。
苹果没公开实现，这是按画面反推的一种做法。

### 1.1 核心难点：算"边框上的位置"

普通做法是"沿边框画一圈渐变"，但圆角矩形没有参数化方程，**渐变会错位**。

解法：**周长坐标（arc-length coordinate）**。给每个像素算出"它对应的边框点离起点有多远"。

```glsl
/**
 * 返回边框上的弧长坐标（从顶部中点顺时针量）
 * q = 像素相对中心的坐标，b = 半宽高，r = 圆角
 */
float perim(vec2 q, vec2 b, float r, out float L) {
  vec2 c = b - r;
  float qa = PI * .5 * r;
  L = 4. * c.x + 4. * c.y + 4. * qa;      // 总周长（4 条直边 + 4 个四分圆）

  vec2 k = clamp(q, -c, c);               // 夹到"直边区域"内
  vec2 d = q - k;                          // 到直边的向量
  // 正好在角平分线上时，法线方向不定，手工挑一个
  if (length(d) < 1e-3) {
    vec2 m = c - abs(q);
    if (m.x < m.y) d = vec2(sign(q.x), 0.); else d = vec2(0., sign(q.y));
    k = q;
    if (m.x < m.y) k.x = sign(q.x) * c.x; else k.y = sign(q.y) * c.y;
  }
  float a = atan(d.y, d.x);

  bool L_ = k.x <= -c.x + .01, R_ = k.x >= c.x - .01;
  bool T_ = k.y <= -c.y + .01, B_ = k.y >= c.y - .01;

  // 四个圆角区
  if (T_ && R_ && d.x > 0. && d.y < 0.) return c.x + r * (a + PI * .5);
  if (B_ && R_ && d.x > 0. && d.y > 0.) return c.x + qa + 2.*c.y + r * a;
  if (B_ && L_ && d.x < 0. && d.y > 0.) return 3.*c.x + 2.*qa + 2.*c.y + r * (a - PI * .5);
  if (T_ && L_ && d.x < 0. && d.y < 0.) return 3.*c.x + 3.*qa + 4.*c.y + r * (a + PI);

  // 四条直边
  if (abs(d.y) >= abs(d.x)) {
    if (d.y < 0.) return k.x < 0. ? L + k.x : k.x;
    return c.x + 2.*qa + 2.*c.y + (c.x - k.x);
  }
  if (d.x > 0.) return c.x + qa + (k.y + c.y);
  return 3.*c.x + 3.*qa + 2.*c.y + (c.y - k.y);
}
```

有了 `u = s / L`（0~1 的周长比例），颜色就能沿边框铺了：

```glsl
// 颜色在走、形状不动 = 跑马灯
vec3 col = pal(u - t * speed);
```

### 1.2 发光要叠 4 层

只画一条线是"描边"，不是"发光"。四层高斯叠加才像光：

| 层 | σ（半径） | 权重 | 作用 |
|---|---|---|---|
| 细线 | ~2px | 1.0 | 负责轮廓 |
| 光晕 1 | ~9px | 0.6 | 贴身光 |
| 光晕 2 | ~26px | 0.3 | 中间光 |
| 光晕 3 | ~70px | 0.15 | 大范围氛围 |

```glsl
float core = exp(-pow(max(e, 0.) / (uSig.x * grow), 2.)) * step(-1.5, e);
float h1   = exp(-pow(max(e, 0.) / (uSig.y * grow), 2.));
float I = uW.x*core + uW.y*h1 + uW.z*h2 + uW.w*h3;
```

### 1.3 出场：从某点向两边扩散

```glsl
float ds = abs(s - uA.w);           // 到起点的距离
ds = min(ds, L - ds);               // 绕圈的最短距离（两边同时跑）
float mask = 1. - smoothstep(R - 90., R, ds);   // R = 波前半径，随时间增大
float front = exp(-pow((R - ds) / 70., 2.)) * step(ds, R + 30.);
```

跑到 `L/2` 在对侧会合 —— 苹果大约 **0.4 秒**绕到对面。

### 1.4 呼吸起伏（防止机械感）

```glsl
// 三条不同频率的正弦，频率取整数保证首尾接得上
float n = .5*sin(2.*PI*(3.*u) + 1.7*t)
        + .35*sin(2.*PI*(5.*u) - 1.1*t + 1.3)
        + .25*sin(2.*PI*(8.*u) + 2.3*t + 4.);
float nz   = 1. + uB.w * .45 * n;              // 亮度起伏
float grow = (1. + .9*lv) * (1. + uB.w*.25*n); // 粗细起伏
```

> **整数倍频率**是关键：`3u / 5u / 8u` 在 `u=0` 和 `u=1` 处相位相同，接缝看不出来。

### 1.5 怎么用到网页里

```
1. 只需要 edge-glow.frag + 一个全屏四边形顶点着色器
2. 画布盖在内容上面，pointer-events: none
3. WebGL 上下文开 premultipliedAlpha: true（输出预乘 alpha）
4. 每帧更新 uA.x（时间）和 uA.z（波前半径）
5. 屏幕尺寸/圆角变了，只改 uRect / uRad
```

### 1.6 适合用在什么地方

| ✅ 适合 | ❌ 不适合 |
|---|---|
| 长按/持续操作的**进行中**指示 | 常驻装饰（会很吵） |
| 一次性的"动作完成"确认 | 数据密集页面（抢注意力） |
| 品牌色的庆祝/强调时刻 | 需要读文字的区域 |

---

## 二、融球（Metaball）：三种实现

两个圆靠近时自动"粘"在一起，分开时拉丝断开。

### 2.1 最省力：两行 CSS

```css
.stage { filter: contrast(30); background: #fff; }  /* ← 父层必须有纯色背景 */
.balls { filter: blur(24px); }                       /* ← 子层 */
.ball  { width: 180px; height: 180px; border-radius: 50%; background: #000; }
```

**原理**：`blur` 把边缘糊成渐变 → `contrast(30)` 把渐变拉成硬边 →
两个模糊的圆在中间重叠的区域先"变黑"，于是看起来粘住了。

**限制**：父层**必须**纯色背景（contrast 会把背景也拉爆），所以只能做局部装饰。

### 2.2 通用：SVG goo 滤镜（能与真实内容重叠）

```html
<filter id="goo">
  <feGaussianBlur in="SourceGraphic" stdDeviation="9" result="b"/>
  <feColorMatrix in="b"
    values="1 0 0 0 0
            0 1 0 0 0
            0 0 1 0 0
            0 0 0 22 -10"/>
</filter>
```

关键在 alpha 那一行 `0 0 0 22 -10`：**alpha × 22 − 10**。
模糊后的 alpha 在 0.45 以上就被推到 1，以下推到 0 → **硬阈值** → 融合。
（`22` 越大边缘越硬，`-10` 是阈值位置。）

```css
.goo { filter: url(#goo); }
```

比 CSS 版强在：**可以在彩色背景上工作**，也能和真实元素（按钮、图片）混合。

### 2.3 精确控制：SDF + 平滑最小值（着色器）

```glsl
// 平滑最小值：k = 融合范围，k 越大越早开始融合
float smin(float a, float b, float k) {
  if (k <= .01) return min(a, b);
  float h = clamp(.5 + .5 * (b - a) / k, 0., 1.);
  return mix(b, a, h) - k * h * (1. - h);
}

// 多个形状合成一个距离场
float scene(vec2 p) {
  float d = 1e5;
  for (int i = 0; i < N; i++)
    d = smin(d, length(p - B[i].xy) - B[i].z, k);
  return d;   // d < 0 表示在形状内
}
```

**另一种写法：场求和（经典 Metaball）**

```glsl
float sumField(vec2 p) {
  float s = 0.0;
  for (int i = 0; i < N; i++) {
    vec2 d = p - B[i].xy;
    s += B[i].z * B[i].z / (dot(d, d) + 1.0);
  }
  return s;   // > 1.0 就涂色
}
```

| 写法 | 优点 | 缺点 |
|---|---|---|
| CSS contrast | 两行，零 JS | 必须纯色底，不可控 |
| SVG goo | 能在彩色底上，能混合真实元素 | 阈值难精调 |
| SDF + smin | 完全可控，能算法线（做折射/高光） | 要写着色器 |

**做液态玻璃用第三种** —— 因为它同时给出距离场和法线，折射、高光全都能接上。

---

## 三、玻璃叠玻璃（x01 的独有技巧）

场景：一个玻璃泡浮在玻璃标签栏上面。**上层应该能看到下层被放大、被弯过的文字。**

x01 的循环里用 `under` 记住"下面那块"：

```glsl
for (int i = 0; i < 12; i++) {
  if (float(i) >= uCount) break;
  float di = sdRoundRect(px - c, hs, r);
  if (di < 0.5) {
    // 已经有一块在里面了 → 把旧的降级为 "under"
    if (inside > 0.0 && di < 0.0) {
      under = 1.0; uc = cc; uhs = chs; ulab = lab;
    }
    cc = c; chs = hs; inside = 1.0; d = di;
    lab = uLabR[i];
    // …算法线
  }
}
```

然后画两次文字：

```glsl
// 先画下层的（被放大 + 被弯）
if (under > 0.0) {
  vec2 q  = cc + (px - cc) * 0.8 + off * 1.2;   // ← 0.8 = 放大 1.25 倍；1.2 = 弯得更狠
  vec2 ul = (q - uc) / (uhs * 2.0) + 0.5;
  vec4 ut = texture2D(uLab, ulab.xy + clamp(ul, 0., 1.) * ulab.zw);
  g = mix(g, ut.rgb, ut.a);
}
// 再画自己的
vec4 tx = texture2D(uLab, lab.xy + local * lab.zw);
g = mix(g, tx.rgb, tx.a);
```

**这就是 iOS 26 那个"标签栏文字进到泡泡里会被放大"的效果。**

三个可调量：`0.8`（放大倍数倒数）、`1.2`（折射倍数）、`uLabR`（文字在贴图里的位置）。

---

## 四、性能与降级

| 效果 | 成本 | 降级方案 |
|---|---|---|
| CSS `contrast + blur` | 低 | 直接删掉 |
| SVG `goo` | 中 | 用 `border-radius` 假融合 |
| SVG `feDisplacementMap` | 中高 | 退回 `blur()` |
| WebGL 全屏着色器 | 高（每帧） | 只在交互时渲染，静止时停 |
| 边缘光 4 层高斯 | 中（每像素 4 次 exp） | 减到 2 层 |

**通用降级写法**：

```css
/* 默认给磨砂，能升级才加折射 */
.glass { backdrop-filter: blur(8px) saturate(1.4); }
@supports (backdrop-filter: url(#x)) {
  .glass { backdrop-filter: url(#lg) blur(.4px); }
}
```
