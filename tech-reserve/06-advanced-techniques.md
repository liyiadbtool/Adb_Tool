# 06 · 进阶技巧（第三遍深挖补回的部分）

> 这一份是**第三轮复查**才挖出来的，前面 01~05 都没有。
> 来源：x01（小程序 tier2）、x03（歌词播放器）、x05（落字成幡）、x16（一千扇窗）、x17（GlassDeck）、x20（新拟态 demo）、x21（React 控件）

---

## 一、惯性滚动（x01）—— 六行代码

最简的"甩一下继续滑"：

```js
// 拖动时：每帧位移就是速度
this.vel = d.last - y;      // d.last 是上一次的 y
d.last = y;
this.setScroll(d.s - dy);

// 松手后：每帧衰减 5%，直到停
if (!this.touch && Math.abs(this.vel) > 0.05) {
  this.vel *= 0.95;
  this.setScroll(this.scroll + this.vel);
}
```

**要点**：
- 速度用**两次 move 之间的位移**近似，不用算时间差
- 衰减系数 `0.95`：约 60 帧衰减到 5%（≈1 秒滑行）
- 阈值 `0.05` 停止，否则永远抖一点
- 拖动中必须 `this.vel = 0`（否则松手时用的是旧速度）

**调参**：`0.92` 更"重"，`0.97` 滑得更远。

---

## 二、Canvas 上的命中测试（x01）

整页是一块 canvas 时，`click` 事件不会告诉你点中了谁，必须自己算：

```js
hit(x, y) {
  // 反向遍历：后画的在上面，先命中
  for (let i = this.els.length - 1; i >= 0; i--) {
    const e = this.els[i];
    if (x >= e.x && x <= e.x + e.w && y >= e.y && y <= e.y + e.h) return i;
  }
  return -1;
}
```

**必须反向遍历** —— 绘制顺序是从底到顶，后画的重叠在上层。

**圆角/旋转元素**要升级成 SDF 判定（复用 `01` 里的 `SdRoundRect`，`sd < 0` 即命中）。

---

## 三、在着色器里画文字：文字图集（x01 / x16）

WebGL 里没有 DOM，文字要预先烘成一张贴图。

### 3.1 做法（x01，竖排图集）

```js
// 1) 所有玻璃的文字竖着排在一张 2D 画布里
const AW = Math.ceil(Math.max(...els.map(e => e.w)) * k);
let AH = 0;
els.forEach(e => { e.ly = AH; AH += Math.ceil(e.h * k) + 4; });   // 记下每块的 y

const oc = wx.createOffscreenCanvas({ type: '2d', width: AW, height: AH });
const ctx = oc.getContext('2d');
els.forEach(e => {
  drawLabel(ctx, e, 0, e.ly, k, tabIdx);       // 画到自己的那一格
  e.lab = [0, e.ly / AH, (e.w * k) / AW, (e.h * k) / AH];  // 归一化 UV 矩形
});
// 2) 传给着色器，每块玻璃用自己的 UV 矩形采样
```

着色器侧：

```glsl
uniform sampler2D uLab;      // 文字图集
uniform vec4 uLabR[12];      // 每块玻璃的 [u0, v0, du, dv]

vec2 local = (px - c) / (hs * 2.0) + 0.5;               // 玻璃内的局部坐标 0~1
vec4 tx = texture2D(uLab, uLabR[i].xy + local * uLabR[i].zw);
g = mix(g, tx.rgb, tx.a);                                // 叠到玻璃上
```

**关键**：`uLabR` 是 `[u0, v0, 宽, 高]` 四元组，采样时是 `u0 + local * 宽`，不是 `u0 + local`。

### 3.2 一千个元素同时"逐字打字"（x16）

用**一张文字图集 + 每个实例一个"已打字数"**：

```glsl
// 中文等宽，第 k 个字的位置就是 30 + k*33 像素
// 每个实例传一个 typed 计数，着色器只显示前 typed 个字，光标跟在后面
```

图集参数（x16 实测）：`10 × 6` 格，每格 `384×538`，字步进 `33px`，起点 `30px`。

一句话：**不要在着色器里排版文字**，先烘成图集，再用 UV 采样。

---

## 四、两组独立弹簧：位置和缩放要分开（x01）

同一块玻璃，**缩放**和**位置**用不同的阻尼：

```js
// 缩放（按下放大、松手回弹）
e.v = (e.v + (e.ts - e.s) * 0.2) * 0.68;
e.s += e.v;

// 位置（玻璃泡滑到目标位置）
e.vx = ((e.vx || 0) + (e.tx - e.x) * 0.16) * 0.72;
e.x += e.vx;
```

| 维度 | 刚度系数 | 阻尼系数 | 手感 |
|---|---|---|---|
| 缩放 | 0.2 | 0.68 | 弹得更明显 |
| 位置 | 0.16 | 0.72 | 稳，但会过冲一点 |

**为什么不共用一个**：缩放是"局部形变"，可以弹；位置是"空间移动"，弹过头会显得失控。
分开之后，按压时"胀一下"很活泼，滑动时"停得住"。

---

## 五、开关的"果冻感"：横纵阻尼不同（x21）

这是"开关按下会变成果冻"的完整配方：

```js
const frac = useSpring(checked ? 1 : 0, 1000, 1);   // 位置：临界阻尼，果断
const pr   = useSpring(down ? 1 : 0, 1000, 1);      // 按下程度 0~1
const sx   = useSpring(down ? 1.12 : 1, 250, 0.6);  // 横向：拉长 12%，阻尼 0.6
const sy   = useSpring(down ? 0.90 : 1, 250, 0.7);  // 纵向：压扁 10%，阻尼 0.7

// 形状
w: ks * sx.x,  h: ks * sy.x
// 按下时从"白色磨砂"变成"透明玻璃珠"
frost: 1 - pr.x
// 同时整体放大 1.25 倍（放大镜）
mag: 1 + 0.25 * pr.x
```

**核心**：`sx` 的 ζ=0.6、`sy` 的 ζ=0.7 —— **不同步**。
如果两个方向用同一个弹簧，"放大"就是等比缩放，很呆；阻尼不同才会有"被捏住"的感觉。

**颜色随位置插值**（不用切 class）：

```js
c.fillStyle = `rgb(${(205 - 153*v)|0}, ${(210 - 11*v)|0}, ${(220 - 131*v)|0})`;
// v=0 灰白 → v=1 蓝
```

---

## 六、滑块拖起来变放大镜（x21）

```js
const pr = useSpring(drag ? 1 : 0, 1000, 1);
const s  = 1 + 0.9 * pr.x;      // 拖动时放大到 1.9 倍
// 同时把折射倍数拉高，滑块就变成一颗"压在轨道上的玻璃珠"
shapes={[{ ..., mag: s, str: 1 + 0.6*pr.x }]}
```

**为什么有效**：放大 + 折射同时增强 = 用户能"看清轨道上的刻度"，同时有物理感。

---

## 七、`backdrop-filter: url()` 的正确挂载法（x03）

这是**不内嵌背景副本**就能做折射的唯一方式（Chromium only）。

### 7.1 按元素生成滤镜

```js
function refract() {
  if (!chromium) return;                          // ① 先检测
  const defs = document.getElementById('defs');
  defs.innerHTML = '';

  document.querySelectorAll('.glass').forEach((el, n) => {
    const w = Math.round(el.offsetWidth), h = Math.round(el.offsetHeight);
    if (!w || !h) return;
    const r = parseFloat(getComputedStyle(el).borderTopLeftRadius) || 20;
    const id = 'lg' + n;

    // ② 每个元素一个独立 filter（尺寸必须和元素一致）
    defs.insertAdjacentHTML('beforeend', `
      <filter id="${id}" x="0" y="0" width="${w}" height="${h}"
              filterUnits="userSpaceOnUse" primitiveUnits="userSpaceOnUse"
              color-interpolation-filters="sRGB">
        <feGaussianBlur in="SourceGraphic" stdDeviation="0.4" result="b"/>
        <feImage href="${dispMap(w,h,r,bezel)}" x="0" y="0" width="${w}" height="${h}"
                 preserveAspectRatio="none" result="m"/>
        <!-- 三通道各弯不同量 -->
        <feDisplacementMap in="b" in2="m" scale="${sc*1.22}" xChannelSelector="R" yChannelSelector="G" result="dr"/>
        <feColorMatrix in="dr" type="matrix" values="1 0 0 0 0  0 0 0 0 0  0 0 0 0 0  0 0 0 1 0" result="cr"/>
        <!-- …green、blue 同理… -->
        <feComposite in="cr" in2="cg" operator="arithmetic" k2="1" k3="1" result="rg"/>
        <feComposite in="rg" in2="cb" operator="arithmetic" k2="1" k3="1"/>
      </filter>`);

    // ③ 用 CSS 变量把滤镜名挂到元素上
    el.style.setProperty('--bf', `url(#${id})`);
  });
}
```

```css
.glass { backdrop-filter: var(--bf); }
```

### 7.2 三个必须知道的坑

| 坑 | 现象 | 规避 |
|---|---|---|
| **只有 Chromium 支持** | Safari/Firefox 完全无效果（不是降级，是不显示） | 必须检测：`!!window.chrome && /Chrom(e|ium)\|Edg\//.test(navigator.userAgent)`，不支持就走纯 `blur()` |
| **`filterUnits` 必须 `userSpaceOnUse`** | 否则滤镜按百分比缩放，位移图对不上 | 显式设 `filterUnits` + `primitiveUnits`，且 `width/height` 用元素实际尺寸 |
| **玻璃上的子元素带 opacity/filter → 横向色差** | 出现一条横向的彩色条纹 | 见下 |

### 7.3 最隐蔽的坑：玻璃上的子元素不能带滤镜/透明度

x03 的源码注释（原文）：

> `backdrop-filter`：Chrome 里**带透明度/滤镜的歌词叠在 backdrop-filter 上会出现一条横向色差**。
> 背景本身已经模糊过，面板只做透明玻璃 + 亮边 + 高光，看起来一样清透。

**原因**：`backdrop-filter` 会创建一个新的"背景根"，子元素一旦自己也有 filter/opacity，
Chrome 会把它们合成到不同的合成层，采样坐标偏移 → 表现为横向彩条。

**规避**：
- 玻璃上的内容**只用纯色/文字**，不要 `opacity`、不要 `filter: blur()`、不要 `mix-blend-mode`
- 需要"内容淡出"时，用 `color: rgba()` 或 `visibility`，不要用 `opacity`
- 需要模糊内容时，把它放到玻璃**外面**（视觉上覆盖）而不是里面

### 7.4 色散值有四套（别再记成"两套"）

| 出处 | RGB 比例 | 观感 | 适用 |
|---|---|---|---|
| C# `LiquidGlass.cs` | `1.06 / 1.00 / 0.94` | 极轻微 | 工具类、长时间看 |
| x01 GLSL | `1.06 / 1.00 / 0.94` | 极轻微 | 同上 |
| x03 SVG | `1.22 / 1.00 / 0.80` | 中等 | 展示类 |
| x02 SVG | `1.26 / 1.00 / 0.78` | 明显 | 演示、短视频 |

> 数值越大 = 彩边越宽。`0.06` 的差在 1px 内看不出来，`0.22` 在 4px 宽的白边上很明显。

---

## 八、WebGL2 实例化：1000 个物体 = 1 次绘制（x16）

### 8.1 属性布局

```js
const vao = gl.createVertexArray(); gl.bindVertexArray(vao);

// ① 四边形顶点（每实例共用）
const quad = gl.createBuffer(); gl.bindBuffer(gl.ARRAY_BUFFER, quad);
gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-.5,-.5, .5,-.5, -.5,.5, .5,.5]), gl.STATIC_DRAW);
gl.enableVertexAttribArray(0);
gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 0, 0);

// ② 每实例矩阵：拆成 4 个 vec4（WebGL2 没有 mat4 属性）
const MAT = new Float32Array(N * 16), A = new Float32Array(N * 4), B = new Float32Array(N * 4);
gl.bindBuffer(gl.ARRAY_BUFFER, bM);
gl.bufferData(gl.ARRAY_BUFFER, MAT.byteLength, gl.DYNAMIC_DRAW);
for (let k = 0; k < 4; k++) {
  gl.enableVertexAttribArray(1 + k);
  gl.vertexAttribPointer(1 + k, 4, gl.FLOAT, false, /*stride*/ 64, /*offset*/ k * 16);
  gl.vertexAttribDivisor(1 + k, 1);      // ← 每实例前进一次，不是每顶点
}

// ③ 每实例自定义数据
gl.bindBuffer(gl.ARRAY_BUFFER, bA);
gl.bufferData(gl.ARRAY_BUFFER, A.byteLength, gl.DYNAMIC_DRAW);
gl.enableVertexAttribArray(5);
gl.vertexAttribPointer(5, 4, gl.FLOAT, false, 0, 0);
gl.vertexAttribDivisor(5, 1);
```

```js
// 每帧只更新数据，然后一次画完
gl.bindBuffer(gl.ARRAY_BUFFER, bM); gl.bufferSubData(gl.ARRAY_BUFFER, 0, MAT);
gl.bindBuffer(gl.ARRAY_BUFFER, bA); gl.bufferSubData(gl.ARRAY_BUFFER, 0, A);
gl.drawArraysInstanced(gl.TRIANGLE_STRIP, 0, 4, N);    // N = 1000
```

**要点**：
- `vertexAttribDivisor(loc, 1)` 是实例化的开关，**忘了就变成"所有实例共用一个值"**
- 矩阵必须拆 4 个 vec4，`stride = 64`（16 float × 4 byte），`offset = k*16`
- `DYNAMIC_DRAW` + `bufferSubData`：数据每帧变，但 buffer 只建一次

### 8.2 主体（1000 个）不是问题，draw call 才是

1000 个 DOM 元素会卡在**布局和绘制**；1000 个实例只卡在**片元着色器**。
所以 x16 连窗户的灯、窗帘、人影都用 SDF 在片元里画 —— **一张贴图都没有**。

---

## 九、确定性伪随机（x16）—— 每次刷新布局不变

```js
const rnd = (i) => { const x = Math.sin(i * 127.1 + 311.7) * 43758.5453; return x - Math.floor(x); };
```

- 同一个 `i` 永远得到同一个 `0~1` 值，**不用存数组**
- 换个偏移量（`i + 4`、`i * 7.1`）就得到另一组不相关的数
- 好处：布局可复现（刷新不乱跳）、零内存、可并行

**这是图形学经典 hash，比自己写 LCG 方便。**

---

## 十、中文自动折行（x16）

英文按空格断，中文要按标点断：

```js
const split = (s) => {
  if (s.length <= 9) return [s, ''];
  const c = s.lastIndexOf('，', 8);                 // 前 9 个字里最后一个逗号
  const k = (c >= 3 && s.length - c - 1 <= 9) ? c + 1 : 9;   // 断在逗号后，或硬断第 9 字
  return [s.slice(0, k), s.slice(k)];
};
```

**两条规则**：
1. 优先断在 `，` 之后（且后半句不超过一行容量）
2. 逗号太靠前（`c < 3`）就不用它，直接硬断

---

## 十一、数字滚动（x17）

```js
const countUp = (el, to, dec = 0, fmt = '{}', ms = 1200) => {
  const t0 = performance.now();
  const step = (t) => {
    const p = Math.min(1, (t - t0) / ms);
    const v = to * (1 - Math.pow(1 - p, 3));        // ease-out cubic
    el.textContent = fmt.replace('{}',
      dec ? v.toFixed(dec) : Math.round(v).toLocaleString('en-US'));
    if (p < 1) requestAnimationFrame(step);
  };
  requestAnimationFrame(step);
};
```

**要点**：
- 缓动是 `1-(1-p)³`（ease-out），不是线性 —— 线性看着像"计数器"
- `toLocaleString('en-US')` 加千分位，比手写正则省事
- 用 `fmt` 模板（`'+{}%'`）让同一个函数能出各种格式

**统计数字还可以用 `tabular-nums`** 防止滚动时宽度抖动：
```css
.count { font-variant-numeric: tabular-nums; }
```

---

## 十二、卡片跟随鼠标倾斜（x17）

```js
el.addEventListener('pointermove', (e) => {
  const b = el.getBoundingClientRect();
  const x = (e.clientX - b.left) / b.width;     // 0~1
  const y = (e.clientY - b.top) / b.height;     // 0~1
  el.style.setProperty('--mx', x * 100 + '%');
  el.style.setProperty('--my', y * 100 + '%');
  el.style.transform =
    `rotateX(${(.5 - y) * 10}deg) rotateY(${(x - .5) * 10}deg) scale(1.03)`;
});
el.addEventListener('pointerleave', () => { el.style.transform = ''; });
```

- **最大 10°**，超过就假
- `rotateX` 用 `(.5 - y)`（鼠标在下 → 卡片上仰），方向要试
- 必须配 `transform-style: preserve-3d` 和父级 `perspective`
- 高光跟手：`radial-gradient(circle at var(--mx) var(--my), ...)`

---

## 十三、旋转的彩色边框（x17）

```css
@property --rim { syntax: "<angle>"; inherits: false; initial-value: 0deg; }
@keyframes rim { to { --rim: 360deg; } }

.rainbow { animation: rim 4s linear infinite; }
/* 然后 conic-gradient(from var(--rim), ...) 就会转 */
```

**只有 `@property` 声明了类型，CSS 才能对自定义属性做动画。**
不加 `@property`，`--rim` 是字符串，`from var(--rim)` 不会动。
（老浏览器不支持 `@property` → 边框不转，其他效果正常，属于优雅降级。）

---

## 十四、帧驱动引擎：可以拖时间轴（x05 / x13）

视频类动效用"帧号"而不是"真实时间"驱动，好处是**可复现、可倒放、可导出**。

```js
// 所有动画都是 f（帧号）的纯函数
export const springAt = (f, start, k = 95, c = 9) => {
  if (f < start) return 0;
  const t = (f - start) / 30;            // 30fps → 秒
  const w0 = Math.sqrt(k), z = c / (2 * w0), wd = w0 * Math.sqrt(1 - z * z);
  return 1 - Math.exp(-z * w0 * t) * (Math.cos(wd * t) + (z * w0 / wd) * Math.sin(wd * t));
};
export const ease = (f, a, b) => clamp01((f - a) / (b - a));
export const mix  = (a, b, t) => a + (b - a) * t;
```

### 飞行轨迹用 sin 弧线（比贝塞尔简单）

```js
// u = 0~1 的飞行进度
y = mix(fromY, toY, u) - 110 * Math.sin(Math.PI * u);
//    线性插值        ↑ 中途抬起 110px 的弧
size = base * (1 - 0.3 * Math.sin(Math.PI * u));   // 中途缩小 30%（透视感）
```

`sin(πu)` 在两端为 0、中间为 1 —— **天然就是"抛物线弧"**，比自己调贝塞尔省事。

### 卡点用"拍"命名，不用"秒"

```js
const bt = (k) => drop + k * (60 / BPM);     // drop 之后第 k 拍的帧号
const OPEN = { word: bt(7), fly: bt(8), poster: bt(9), desk: bt(11) };
```

换 BPM 时**整个时间轴自动重排**，不用改任何一帧。

---

## 十五、新拟态的组件语义表（x20 demo 实测）

"凹的装内容、凸的是能按的"落到具体组件：

| 组件 | 容器 | 内部 | 状态切换 |
|---|---|---|---|
| 数字键盘 | 卡片 `neu-raised` | 键 `neu-raised neu-press` | — |
| 待办勾选 | 行 `neu-raised` | 勾选框 `neu-raised` | `is-on` + `aria-checked` → 凸变凹 |
| 步数圆环 | 槽 `neu-inset` | 中心 `neu-raised` | — |
| 音量 | 轨道 `neu-inset` | 滑块 `neu-raised` | — |
| 分段栏 | 容器 `neu-inset` | 滑块 `neu-raised` | 移动时滑块滑过去 |
| 闹钟开关 | 槽 `neu-inset` | 圆钮 `neu-raised` | 开 → 圆钮滑到右侧 |

**规律**（比规则更好记）：

```
槽 / 轨道 / 容器  → 凹（neu-inset）
里面的东西 / 按钮 → 凸（neu-raised）
勾选 / 开关打开   → 自己从凸变凹（.is-on）
```

**无障碍必须做**：`role="checkbox"` / `role="switch"` + `aria-checked`，
样式用 `[aria-checked="true"]` 驱动 —— 这样视觉和语义同时变。

---

## 十六、这一份里最值得抄的三样

如果只挑三样实现，按这个顺序：

| # | 技巧 | 为什么 |
|---|---|---|
| 1 | **惯性滚动 6 行** | 任何列表都缺，成本极低，手感提升明显 |
| 2 | **`backdrop-filter: url()` + Chromium 检测** | 这是"不内嵌背景副本"做折射的唯一路，而且**7.3 的坑不知道会浪费一天** |
| 3 | **sin 弧线飞行** | 一行代码替掉贝塞尔调参，还自带透视缩小 |
