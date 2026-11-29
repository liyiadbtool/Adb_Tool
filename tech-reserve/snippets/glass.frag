// ============================================================================
// glass.frag · 液态玻璃片元着色器（WebGL1 / GLSL ES 1.0）
// 来源：x21 LiquidGlass-Pack v2.0（画心人 simot0etf，MIT）
// 特点：圆角矩形 SDF（可平滑融合）→ 边缘折射 → RGB 分通道色散
//       → 5 点约 1px 模糊 → 细白边 + 边缘光。无阴影。
//
// 坐标：像素，原点左上
//   uR[i] = (中心x, 中心y, 半宽, 半高)
//   uS[i] = (圆角, 磨砂0~1, 放大倍数, 折射倍数)
//   uT[i] = (图层 0/1, 着色 0~1, -, -)
//   uP    = (strength 折射, chroma 色散, blur 模糊px, band 折射带宽px)
//   uE    = (edgeWidth 白边px, edgeOpacity, 光源角度rad, 边缘光强度)
//   uM    = (融合半径px, 全局着色)
// ============================================================================
precision highp float;

uniform sampler2D uTex;   // 背景贴图（或离屏 2D 画布）
uniform vec2  uRes;       // 画布像素尺寸
uniform int   uN;         // 玻璃块数（≤ 8）
uniform vec4  uR[8];
uniform vec4  uS[8];
uniform vec4  uT[8];
uniform vec4  uP;
uniform vec4  uE;
uniform vec2  uM;
varying vec2  vUv;

// 圆角矩形 SDF：里面为负
float sdRB(vec2 p, vec2 b, float r) {
  r = min(r, min(b.x, b.y));
  vec2 q = abs(p) - b + r;
  return min(max(q.x, q.y), 0.) + length(max(q, 0.)) - r;
}

// 平滑最小值：k 越大，融合越早开始
float smin(float a, float b, float k) {
  if (k <= .01) return min(a, b);
  float h = clamp(.5 + .5 * (b - a) / k, 0., 1.);
  return mix(b, a, h) - k * h * (1. - h);
}

// 场景：所有同层玻璃的距离场合并
float scene(vec2 p, float L) {
  float d = 1e5;
  for (int i = 0; i < 8; i++) {
    if (i >= uN) break;
    if (abs(uT[i].x - L) > .5) continue;
    d = smin(d, sdRB(p - uR[i].xy, uR[i].zw, uS[i].x), uM.x);
  }
  return d;
}

// 三通道色散取色
vec3 tap(vec2 px, vec2 ca) {
  vec2 u = px / uRes;
  vec2 c = ca / uRes;
  return vec3(
    texture2D(uTex, clamp(u + c, .001, .999)).r,
    texture2D(uTex, clamp(u,     .001, .999)).g,
    texture2D(uTex, clamp(u - c, .001, .999)).b
  );
}

vec4 glass(vec2 p, float L) {
  float d = scene(p, L);
  if (d > 3.) return vec4(0.);

  // 法线（中心差分）
  float e = 1.5;
  vec2 g = normalize(vec2(
    scene(p + vec2(e, 0.), L) - scene(p - vec2(e, 0.), L),
    scene(p + vec2(0., e), L) - scene(p - vec2(0., e), L)
  ) + 1e-6);

  // 找最近的那块玻璃，取它的参数
  float best = 1e5;
  vec4 R = uR[0], S = uS[0], Tt = uT[0];
  for (int i = 0; i < 8; i++) {
    if (i >= uN) break;
    if (abs(uT[i].x - L) > .5) continue;
    float di = sdRB(p - uR[i].xy, uR[i].zw, uS[i].x);
    if (di < best) { best = di; R = uR[i]; S = uS[i]; Tt = uT[i]; }
  }

  // ★ 衰减：注意是 pow(t, .30)，不是 t
  //    t^0.3 先快速升到接近 1，再被外层平方压出"极窄一圈" → 中间完全平
  float t = clamp(-d / max(uP.w, 1.), 0., 1.);
  float k = pow(1. - pow(t, .30), 2.);

  // 放大（滑块/放大镜用）
  vec2 q = p;
  if (S.z > 1.001) q = R.xy + (p - R.xy) / S.z;

  vec2 refr = -g * k * uP.x * S.w;    // 折射位移
  vec2 ca   = -g * k * uP.y * S.w;    // 色散位移
  vec2 bp   = q + refr;

  // 5-tap 模糊（比高斯便宜）
  float bs = uP.z;
  vec3 s = tap(bp, ca)
         + tap(bp + vec2(bs, 0.), ca)
         + tap(bp - vec2(bs, 0.), ca)
         + tap(bp + vec2(0., bs), ca)
         + tap(bp - vec2(0., bs), ca);
  s /= 5.;

  // 提亮 + 冷色调（"隔着玻璃看"的错觉）
  vec3 col = s * 1.06 + vec3(.015, .025, .048);

  // 上淡下深的垂直渐变
  col += smoothstep(R.w * .35, -R.w * 1.1, p.y - R.y) * vec3(.055, .075, .105);

  // 磨砂（frost）
  col = mix(col, vec3(.97, .98, 1.), S.y * .85);
  // 全局着色 / 单块着色
  col = mix(col, vec3(.88, .94, 1.), max(uM.y, Tt.y));

  // 边缘光：主光 + 迎面弱光（反光）
  vec2 Ld = vec2(cos(uE.z), sin(uE.z));
  float rim = 1. - smoothstep(0., 7., -d);
  col += uE.w * rim * pow(max(dot(g,  Ld), 0.), 2.);
  col += uE.w * .45 * rim * pow(max(dot(g, -Ld), 0.), 3.);

  // 1px 白边：正好在 d≈0 那一圈
  float line = 1. - smoothstep(0., uE.x, abs(d));
  col = mix(col, vec3(1.), line * uE.y);

  float inside = 1. - smoothstep(-.8, .8, d);
  return vec4(col, max(inside, line * uE.y));
}

void main() {
  vec2 p = vUv * uRes;
  vec3 c = texture2D(uTex, vUv).rgb;
  vec4 a = glass(p, 0.);          // 第 0 层
  c = mix(c, a.rgb, a.a);
  vec4 b = glass(p, 1.);          // 第 1 层（叠在 0 层上，如标签栏指示器）
  c = mix(c, b.rgb, b.a);
  gl_FragColor = vec4(c, 1.);
}

// ============================================================================
// 配套顶点着色器（全屏四边形）
// ----------------------------------------------------------------------------
// attribute vec2 a;
// varying vec2 vUv;
// void main() {
//   vUv = vec2(a.x * .5 + .5, .5 - a.y * .5);
//   gl_Position = vec4(a, 0., 1.);
// }
//
// 调用方注意：
//   · 所有像素参数自动 × min(devicePixelRatio, 2)
//   · 同屏玻璃 ≤ 5 块（uN 上限 8，但性能上别超 5）
//   · 背景要先画进离屏 2D 画布，再 texImage2D 传进来
// ============================================================================
