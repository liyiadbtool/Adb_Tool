# 01 · 液态玻璃（Liquid Glass）完整技术规格

> 来源：x01 x02 x07 x08 x09 x10 x11 x21（作者 画心人 simot0etf，MIT）
> 本文是**唯一规格**：原理、三种实现路线、全部参数、调参规律、踩坑清单。

---

## 一、最反直觉的一条：玻璃感不在"模糊"，在"边缘位移"

**真玻璃中间是平的，几乎不糊。** 糊的是磨砂玻璃。

代码里的铁证（x02）：

```js
const bl = L.blur * (6 - 5.6 * L.refr);
// 折射关：6px（磨砂）  折射开：0.4px（清透）
```

所以做"液态玻璃"时，**模糊必须几乎为零**，全靠边缘一圈位移 + 高光。
把它做成一整块毛玻璃，就是"苹果 2013 年的 iOS 7"，不是 iOS 26。

---

## 二、六层拆解（可逐层开关验证）

| 层 | 做法 | 关键数值 | 关掉会怎样 |
|---|---|---|---|
| ① 背景副本 | 玻璃里放一份**和页面完全对齐**的背景，再模糊 | `left = -rect.left`、`top = -rect.top`、`width = 100vw` | 没有"隔着东西看" |
| ② **边缘折射** | canvas 画位移图：**R=横推、G=纵推、128=不推**，只在边缘 | `bezel = min(64, h*0.34)` | **像贴纸，没有厚度** |
| ③ 高光暗边 | 只画几道细线：外沿白线、左上更亮、右下次高光、10% 暗描边 | 见 §4.2 | 玻璃发"平" |
| ④ **色散彩边** | RGB 三次位移再合成 | 见下方"四套值" | 边缘没彩虹，像塑料 |
| ⑤ **彩色焦散影** | 影子**用玻璃内容的颜色**，下偏半个身位 | `blur 28px + saturate(2)` | 影子变灰 → 玻璃不透明 |
| ⑥ 场景 | 方向光墙 + 亚克力底板 + 螺丝 | — | 像网页不像照片 |

### 为什么"对齐的背景副本"能骗过眼睛

玻璃里放的不是"当前页面截图"，而是**整页背景按玻璃位置偏移后裁出来的一块**：

```js
function alignLens(el) {
  const r = el.getBoundingClientRect(), i = el.querySelector('.lens > i');
  i.style.left = -r.left + 'px';   // ← 负的玻璃左上角
  i.style.top  = -r.top  + 'px';
  i.style.width  = innerWidth  + 'px';
  i.style.height = innerHeight + 'px';
}
```

看起来就是"透明的"。然后只对这一块做位移 → 边缘弯了，中间没动。

---

## 三、核心算法：位移图（Displacement Map）

**这是整套技术的心脏。** 一张图，R 通道存横向位移量、G 通道存纵向位移量，128 = 不动。

### 3.1 算一张位移图（x07，最清晰的版本）

```js
function makeMap(w, h, r, bezel, curve, res = 1) {
  const W = Math.max(2, Math.round(w * res)), H = Math.max(2, Math.round(h * res));
  const c = document.createElement('canvas'); c.width = W; c.height = H;
  const ctx = c.getContext('2d'), img = ctx.createImageData(W, H), d = img.data;
  const hx = w/2, hy = h/2, rr = Math.min(r, hx, hy);

  for (let j = 0; j < H; j++) for (let i = 0; i < W; i++) {
    const px = (i + .5)/res - hx, py = (j + .5)/res - hy;
    const qx = Math.abs(px) - (hx - rr), qy = Math.abs(py) - (hy - rr);

    // 到边缘的距离（里面为正）+ 边缘法线（朝外）
    let dist, nx, ny;
    if (qx > 0 && qy > 0) {            // 圆角区：径向法线
      const l = Math.hypot(qx, qy);
      dist = rr - l;
      nx = qx / l * Math.sign(px); ny = qy / l * Math.sign(py);
    } else if (qx > qy) { dist = rr - qx; nx = Math.sign(px); ny = 0; }   // 左右直边
    else               { dist = rr - qy; nx = 0; ny = Math.sign(py); }    // 上下直边

    // t: 0 = 正好在边上，1 = 进入 bezel 像素以后（平的部分）
    const t = Math.min(Math.max(dist / bezel, 0), 1);
    // m: 推力。curve 越大，只弯最外侧一小圈
    const m = dist < 0 ? 0 : Math.pow(1 - t, curve);

    const k = (j * W + i) * 4;
    d[k]     = 128 - nx * m * 127;   // R：横向
    d[k + 1] = 128 - ny * m * 127;   // G：竖向
    d[k + 2] = 128; d[k + 3] = 255;
  }
  ctx.putImageData(img, 0, 0);
  return c;
}
```

**三个参数的分工**：

| 参数 | 作用 | 默认 | 范围 |
|---|---|---|---|
| `bezel` | 折射带宽（多厚的一圈在弯） | 26 | 4~80 |
| `curve` | 弧度指数。**越大越只在最边上弯**（Clear 款用 3~6，普通款用 2~2.4） | 3 | 1~6 |
| `scale` | 位移像素量（feDisplacementMap 的 scale） | 70 | 0~160 |

### 3.2 三种 `curve` 的实测差异

同一个 `(1-t)^p`，`p` 不同、观感完全不同：

| p | 出处 | 观感 |
|---|---|---|
| `2.0` | x01 小程序 / x04 Canvas | 过渡平缓，像厚玻璃透镜 |
| `2.4` | x03 歌词播放器 | 稍陡 |
| `3.0` | x07 Clear 款 | 只有边缘一圈在弯，中间完全平 |

> ⚠️ **GLSL 版用的是 `pow(1 - pow(t, .30), 2)`**，不是 `(1-t)^p`。
> `t^0.30` 会先快速升到接近 1，再靠外层的平方压出"极窄的一圈"。
> 效果比 `(1-t)^3` 更极端——这就是公式原文，别自作主张改。

### 3.3 为什么"边缘的字会倒过来"

x04 讲得最清楚：

```js
const B = hh * 0.5;            // 边缘弯曲的宽度
const K = B * 0.85 * bend;     // 往里推的距离
const mag = 1 - 0.25 * bend;   // 中间整体放大
```

**推的距离超过边宽的一半，取色就跑到玻璃外面去了 → 画面反转。**
水珠、放大镜边缘的字为什么是倒的？就是这个。这是"真玻璃"的标志性特征。

### 3.4 位移图一定要缓存

- x07：`refreshGrid()` 只在 resize / 拖滑块时重算
- x07 动画中**降到半分辨率**：`refreshBig(.5)` → 再补一次 `refreshBig(1)`
- C#：`if (mapW == W && mapH == H && mapScale == scale) return;`

一张 400×150 的图就是 6 万次循环，每帧重算必卡。

---

## 四、三种实现路线（按平台选）

| 路线 | 出处 | 适用 | 能否做真折射 |
|---|---|---|---|
| **SVG 位移滤镜** | x02 x03 x07 | **WebView2 / Chromium 首选** | ✅ |
| **WebGL 着色器** | x01 x21 | 多块玻璃、要 60fps、要 smin 融合 | ✅ |
| **Canvas2D 逐像素** | x04 | 单块大玻璃、要完全控制 | ✅ |
| **C# 逐像素自绘** | x01 WinForms | 原生窗口（本项目同栈） | ✅ |
| **纯 CSS `backdrop-filter`** | 各处 | 只要磨砂，不要折射 | ❌ |

### 4.0 最省力的一步：五行磨砂（先有玻璃观感，再谈折射）

**这是全资料里性价比最高的一段**（x01 `tier1.wxss`）。不需要位移图、不需要滤镜：

```css
.glass-basic {
  background: rgba(255, 255, 255, .28);
  backdrop-filter: blur(20px) saturate(180%);
  -webkit-backdrop-filter: blur(20px) saturate(180%);
  box-shadow:
    inset 0 1px 0 rgba(255, 255, 255, .9),   /* 上沿高光 */
    inset 0 -1px 0 rgba(255, 255, 255, .3),  /* 下沿反光 */
    inset 0 0 0 .5px rgba(255, 255, 255, .5),/* 一圈细边 */
    0 10px 30px rgba(0, 0, 0, .12);          /* 外阴影 */
}
```

四层阴影各干一件事：**上沿亮、下沿反、细边、外投影**。
少任何一层都会"发平"——尤其第 2、3 层最容易被忽略，而它们廉价且效果明显。

> 这一段的两个细节：`saturate(180%)` 让背后的颜色变饱满（玻璃会"提色"）；
> `rgba(255,255,255,.28)` 的 28% 是经验值 —— 低于 20% 看不出，高于 40% 变成白块。

### 4.1 SVG 滤镜（最省力，Chromium 支持最好）

```js
// 一次建好，多次复用；三个通道各推不同距离 → 彩边
const M = [
  '1 0 0 0 0  0 0 0 0 0  0 0 0 0 0  0 0 0 1 0',  // 只留 R
  '0 0 0 0 0  0 1 0 0 0  0 0 0 0 0  0 0 0 1 0',  // 只留 G
  '0 0 0 0 0  0 0 0 0 0  0 0 1 0 0  0 0 0 1 0',  // 只留 B
];
svg.innerHTML = `
<filter id="${id}" x="0" y="0" width="${w}" height="${h}"
        filterUnits="userSpaceOnUse" primitiveUnits="userSpaceOnUse"
        color-interpolation-filters="sRGB">
  <feImage href="${mapURL}" x="0" y="0" width="${w}" height="${h}" preserveAspectRatio="none" result="map"/>
  ${['r','g','b'].map((c, i) => `
    <feDisplacementMap in="SourceGraphic" in2="map"
      scale="${refr * k[i]}" xChannelSelector="R" yChannelSelector="G" result="d${c}"/>
    <feColorMatrix in="d${c}" type="matrix" values="${M[i]}" result="c${c}"/>`).join('')}
  <feComposite in="cr" in2="cg" operator="arithmetic" k2="1" k3="1" result="rg"/>
  <feComposite in="rg" in2="cb" operator="arithmetic" k2="1" k3="1"/>
</filter>`;
// k = [1 + .26*disp, 1, 1 - .22*disp]  → 1.26 / 1.00 / 0.78
```

**挂载方式两种**：

```css
/* a) 内嵌背景副本（自包含，推荐）*/
.lens { filter: url(#lg-card); }
/* b) 直接折射身后内容（更省内存，需 Chromium）*/
.glass { backdrop-filter: url(#lg-card) blur(.4px); }
```

> `backdrop-filter: url()` 只有 Chrome / Edge 支持，其他浏览器会**静默退回普通玻璃**。
> 一定要写降级：`backdrop-filter: blur(8px)` 打底，再叠 `url()`。
>
> ⚠ **这条路有两个致命细节**，不知道会浪费一整天：
> ① `filterUnits="userSpaceOnUse"` 必须显式写，且 `width/height` 用元素实际尺寸；
> ② 玻璃上的子元素**不能带 `opacity` / `filter` / `mix-blend-mode`**，
> 否则 Chrome 会出现一条**横向彩色条纹**。
> 完整做法与规避见 [`06-advanced-techniques.md`](06-advanced-techniques.md) §7。

### 4.2 高光暗边（纯 CSS，零滤镜）

六层里**唯一可以不加任何滤镜就做出来**的一层，也是性价比最高的一层。三件事：

```css
/* 1) 外沿亮线 + 内沿暗晕 */
box-shadow:
  inset 0 0 0 1px rgba(255,255,255,.95),
  inset 0 0 calc(bezel * .18) rgba(40,52,76,.10),
  inset 0 0 2px rgba(255,255,255,.9);

/* 2) 往里缩 30% 再画一圈（制造"厚度"的错觉）*/
/*    element inset by k = bezel*0.3，再给 */
box-shadow: 0 0 0 1px rgba(255,255,255,.85),
            0 0 0 2.5px rgba(40,52,76,.06),
            inset 0 1px 1px rgba(255,255,255,.6);

/* 3) 左上角一道"弯的"高光 —— 这个技巧很少人知道 */
/*    只给 border-top + border-left，再用径向蒙版裁掉直线部分 */
.arc {
  border-top: 4px solid #fff;
  border-left: 4px solid #fff;
  border-radius: 26px 0 0 0;            /* 只有左上角是圆的 */
  -webkit-mask-image: radial-gradient(100% 100% at 0 0, #000 30%, transparent 75%);
          mask-image: radial-gradient(100% 100% at 0 0, #000 30%, transparent 75%);
  filter: blur(.6px);
}
```

第 3 条是关键：**直角边框 + 径向蒙版 = 只留下拐角那一段弧**，不用画曲线。

### 4.3 彩虹折射边（纯 CSS，不用着色器）

x02 的另一个杀招——`conic-gradient` + 只留边框的蒙版：

```css
.rainbow-edge {
  position: absolute; inset: -1px;
  border-radius: inherit;
  padding: 2.5px;                       /* ← 边框宽度 */
  background: conic-gradient(from -30deg,
    rgba(255,255,255,.95),
    rgba(150,225,255,.85) 12%,
    rgba(255,255,255,.2)  25%,
    rgba(255,214,150,.8)  40%,
    rgba(255,255,255,.9)  50%,
    rgba(255,170,215,.8)  62%,
    rgba(255,255,255,.15) 75%,
    rgba(150,240,220,.85) 88%,
    rgba(255,255,255,.95));
  /* 只保留 padding 那一圈的通用写法 */
  -webkit-mask: linear-gradient(#000 0 0) content-box, linear-gradient(#000 0 0);
          mask: linear-gradient(#000 0 0) content-box, linear-gradient(#000 0 0);
  -webkit-mask-composite: xor;
          mask-composite: exclude;
  opacity: .75;
}
```

> **"只留边框"的蒙版技巧值得单记**：`padding` + 双 `linear-gradient` 蒙版 + `xor`。
> 比 `border-image` 灵活得多，任何渐变都能变成描边。

### 4.4 彩色焦散影（x02 实测值）

普通投影会让玻璃"发灰"，真玻璃的影子是**被它滤过的光的颜色**。

```js
// 灰影：offset +16 / +30，blur 26，opacity 被焦散压掉一半
plate.append(box(x + 16, y + 30, g.w, g.h, {
  borderRadius: g.r + 'px',
  background: 'rgba(40,46,60,.26)',
  filter: 'blur(26px)',
  opacity: 1 - .5 * L.caustic
}));

// 彩色焦散：同一形状，offset +26，落在下方 50%~82%
plate.append(box(x + 26, y + g.h * (g.h < 200 ? .82 : .5),
                 g.w * .96, g.h * (g.h < 200 ? .9 : .72), {
  borderRadius: g.r + 'px',
  background: g.cau,                                   // 内容的主色
  filter: `blur(${strong ? 28 : 22}px) saturate(2)`,    // ← saturate(2) 是关键
  opacity: L.caustic * (strong ? .95 : .7)
}));
```

**规律**：
- 光从左上来 → 焦散落在**右下方**
- 大半在玻璃**外面**，只有下沿透过玻璃看得到
- `saturate(2)` 让颜色"烧"起来；不加就是一团脏色

### 4.5 C# 逐像素（同栈参考）

`LiquidGlass.cs` 的流程，直接可搬：

```csharp
// 1) 截取按钮下面的背景
g.DrawImage(host.Bg, new Rectangle(0,0,W,H), new Rectangle(Left,Top,W,H), GraphicsUnit.Pixel);

// 2) 位移图（缓存）
float bend = (1 - t) * (1 - t) * strength;   // t = -sd / bezel

// 3) 逐像素：RGB 三通道错开取色（双线性）
float rr = Sample(src, stride, W, H, x + dx * 1.06f, y + dy * 1.06f, 2);
float gg = Sample(src, stride, W, H, x + dx,        y + dy,        1);
float bb = Sample(src, stride, W, H, x + dx * 0.94f, y + dy * 0.94f, 0);
rr = rr * 1.03f + 5; gg = gg * 1.03f + 5; bb = bb * 1.03f + 5;   // 微微提亮

// 4) 高光：左上亮、右下反光（光方向 (-0.447, -0.894) ≈ 左上 27°）
float lt = Math.Max(0, nx * -0.447f + ny * -0.894f);
float rb = Math.Max(0, nx *  0.447f + ny *  0.894f);
float m  = rim * (0.25f + 0.65f * lt + 0.3f * rb);
rr += (255 - rr) * m;  // 往白色拉

// 5) 阴影只画在玻璃外面
float sds = SdRoundRect(x - cx, y - cy - 7, hw, hh, r);   // ← 下偏 7px
float sh  = 0.18f * (1 - Smooth(-6, 22, sds));
```

**签名（可直接用）**：

```csharp
new GlassButton(窗体, "标题", 副标题或null, x, y, w, h, 圆角, 厚度, 折射强度)
// 窗体必须提供 Bg（窗口背景位图）
```

**一个细节值得单记**：文字用**深色 + 4px 白色描边**，在任何背景上都看得清。

```csharp
using (var pen = new Pen(Color.FromArgb(190,255,255,255), 4) { LineJoin = LineJoin.Round })
    g.DrawPath(pen, path);
using (var br = new SolidBrush(Color.FromArgb(28,28,30)))
    g.FillPath(br, path);
```

玻璃上的字不能用纯白（背景一白就看不见），也不能用纯黑。**描边法**是唯一稳的。

### 4.6 WebGL 着色器的关键几行

完整版见 [`snippets/glass.frag`](snippets/glass.frag)。只记这几句：

```glsl
// 衰减：注意是 pow(t,.30) 不是 t
float t = clamp(-d / max(uP.w, 1.), 0., 1.);
float k = pow(1. - pow(t, .30), 2.);

// 色散：三个通道各取一次
vec3 tap(vec2 px, vec2 ca){
  vec2 u = px/uRes, c = ca/uRes;
  return vec3(texture2D(uTex, clamp(u+c,.001,.999)).r,
              texture2D(uTex, clamp(u  ,.001,.999)).g,
              texture2D(uTex, clamp(u-c,.001,.999)).b);
}

// 5-tap 模糊（比高斯便宜，够用）
vec3 s = tap(bp,ca) + tap(bp+vec2(bs,0.),ca) + tap(bp-vec2(bs,0.),ca)
       + tap(bp+vec2(0.,bs),ca) + tap(bp-vec2(0.,bs),ca);
s /= 5.;

// 提亮 + 冷色调
vec3 col = s*1.06 + vec3(.015,.025,.048);

// 边缘光：主光 + 迎面弱光（"反光"）
vec2 Ld = vec2(cos(uE.z), sin(uE.z));
float rim = 1. - smoothstep(0., 7., -d);
col += uE.w * rim * pow(max(dot(g,  Ld), 0.), 2.);   // 主
col += uE.w * .45 * rim * pow(max(dot(g, -Ld), 0.), 3.);  // 反

// 1px 白边：正好在 d≈0 那一圈
float line = 1. - smoothstep(0., uE.x, abs(d));
col = mix(col, vec3(1.), line * uE.y);
```

---

## 五、完整参数表（x21 官方默认值）

### 玻璃参数

| 参数 | 默认 | 范围 | 调大的后果 |
|---|---|---|---|
| `strength` 折射强度 | 48 | 0~120 | 像更厚的透镜 |
| `chroma` 色散 | 12 | 0~30 | **>20 开始显假** |
| `band` 折射带宽 | 60 | 10~140 | 小 = 只有边缘一圈在弯 |
| `blur` 内部模糊 | 1.2 | 0~4 | **>3 就变回毛玻璃** |
| `edgeW` 白边宽 | 1.5 | 0~4 | 液态玻璃要细，1~2px |
| `edgeOp` 白边透明度 | 0.85 | 0~1 | — |
| `lightAng` 光角度 | -2.2 rad | — | ≈ 左上 |
| `light` 边缘光强度 | 0.35 | 0~1 | >0.6 开始发亮片 |
| `merge` 融合半径 | 0 | 0~40 | 多块玻璃粘在一起 |
| **阴影** | 无 | — | **不要加，加了显脏** |

### 尺寸（x21）

标签栏 `72` 高 `r36` · 卡片 `300×190 r44` · 搜索框 `400×44 r22` · 弹窗 `400×500 r32`

### 调参规律（背下来就不用来回试）

```
想更"厚"        → strength ↑ + bezel ↑
想更"清透"      → blur → 0.4 + cur** 折射开
想"彩边更明显"  → chroma ↑ （但 >20 就假）
想"只边上弯"    → curve ↑（或 GLSL 的 t^.30）
玻璃发脏        → 关掉灰影、换成彩色焦散
玻璃发平        → 加 ③ 高光暗边（最便宜的一层）
```

---

## 六、踩坑清单

| # | 坑 | 原因 | 规避 |
|---|---|---|---|
| 1 | **纯色背景看不出折射** | 每个像素都一样，挪到哪都一样 | 背后要有线条/文字/图案；否则只做高光+阴影 |
| 2 | 同屏玻璃太多掉帧 | `backdrop-filter` / `feDisplacementMap` 吃 GPU | ≤ 5~6 块；动画只动 transform/opacity |
| 3 | 折射图每帧重算 | 上万次循环 × 60fps | 缓存；动画中降半分辨率 |
| 4 | 彩边太艳像塑料 | `chroma > 20` 或用了 1.26 那套 | 工具类界面用 1.06/1.00/0.94 |
| 5 | 边缘锯齿 | 位移图分辨率不足 / 没做双线性 | 位移图 ≥ 1x；取色用双线性 |
| 6 | 玻璃里内容错位 | 背景副本没跟着滚动 | 每次滚动/尺寸变化都要 `alignLens()` |
| 7 | 阴影发灰 | 用了 `rgba(0,0,0,.x)` | 改用内容色 + `saturate(2)` |
| 8 | `backdrop-filter: url()` 无效 | 只有 Chromium 支持 | 必须写 `blur()` 降级 |
| 9 | 文字看不清 | 玻璃是透的 | 深色字 + 白色描边（C# 的做法） |
| 10 | **玻璃上出现横向彩条** | 子元素带 `opacity`/`filter` 叠在 `backdrop-filter` 上，Chrome 合成层坐标偏移 | 玻璃内只用纯色/文字；淡出用 `rgba()` 或 `visibility` |
| 11 | 位移图和元素对不上 | `feImage` 没设 `filterUnits="userSpaceOnUse"` | 显式设，且 `width/height` 用元素实际像素 |

---

## 六·补 · 色散值有四套，按场景选（别再记成两套）

| 出处 | RGB 比例 | 观感 | 适用 |
|---|---|---|---|
| C# `LiquidGlass.cs` | `1.06 / 1.00 / 0.94` | 极轻微（1px 内几乎看不出） | 工具类、长时间注视 |
| x01 GLSL | `1.06 / 1.00 / 0.94` | 同上 | 同上 |
| x03 SVG | `1.22 / 1.00 / 0.80` | 中等（约 3~4px 可见） | 展示类、有较大白边 |
| x02 SVG | `1.26 / 1.00 / 0.78` | 明显 | 演示、短视频、大尺寸 |

**规律**：偏移量差值决定彩边宽度。`0.06` 的差在细边上量不出来，`0.26` 的差一眼就能看到。
**调参口诀**：界面越小、看得越久 → 取小值；画面越大、停留越短 → 取大值。

---

## 七、各包独有的技巧（别处没有的）

| 包 | 独有技巧 |
|---|---|
| **x01 小程序** | `under` 变量实现**玻璃叠玻璃**：上层玻璃能折射出下层玻璃的文字，并放大（`px - cc) * 0.8`）→ 放大镜效果 |
| **x04 Canvas** | 边缘文字**翻转**的数学：推力 > 边宽一半就反转；完全用 Canvas2D，不依赖滤镜 |
| **x07 Clear 款** | `curve` 参数化；`refreshBig(.5)` 动画中降分辨率；`alignLens()` 对齐法 |
| **x08 / x09** | Web Component 封装：`<liquid-glass-search wallpaper="...">` + shadow DOM + `MODE_MAP` 八种控件 |
| **x10 形变菜单** | goo 滤镜：`blur(9)` + `feColorMatrix` 的 `0 0 0 22 -10`（alpha ×22 −10 = 硬阈值） |
| **x21 v2** | 双图层 `uT[i].x`（0/1），一层玻璃叠在另一层上；`uN` 最多 8 块；全部参数自动 × `min(dpr,2)` |
