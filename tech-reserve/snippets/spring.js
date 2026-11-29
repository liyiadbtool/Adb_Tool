/* ============================================================================
 * spring.js · 弹簧动画三种写法
 * 来源：x10 / x11 / x21（画心人 simot0etf，MIT）
 * 用途：替换单调的 cubic-bezier，让动效"有物理"
 * ========================================================================== */

/* ---------------------------------------------------------------------------
 * ① 解析解：给定时刻直接算值（不逐帧）
 * 用在：CSS 动画、按帧渲染的视频、需要"跳到最后一帧"的场景
 * k 越大越快；c 越小越弹（c ≈ 2ζ√k）
 * ------------------------------------------------------------------------- */
export function spring(t, k = 190, c = 15) {
  if (t <= 0) return 0;
  const w0 = Math.sqrt(k);
  const z = c / (2 * w0);
  if (z < 1) {                                     // 欠阻尼：会过冲
    const wd = w0 * Math.sqrt(1 - z * z);
    return 1 - Math.exp(-z * w0 * t) *
           (Math.cos(wd * t) + (z * w0 / wd) * Math.sin(wd * t));
  }
  return 1 - Math.exp(-w0 * t) * (1 + w0 * t);      // 临界/过阻尼：不过冲
}

/* ---------------------------------------------------------------------------
 * ② 逐帧积分：参数是 SwiftUI 那套（duration + bounce）
 * 用在：绝大多数交互。sub=8 不能省，否则 dt 大时数值会炸
 * ------------------------------------------------------------------------- */
export function springStep(s, dt, duration = 0.5, bounce = 0.3, sub = 8) {
  const w0 = (2 * Math.PI) / duration;
  const z = 1 - bounce;                             // bounce .3 → ζ .7
  const h = dt / sub;
  for (let i = 0; i < sub; i++) {
    s.v += (-w0 * w0 * s.x - 2 * z * w0 * s.v) * h;
    s.x += s.v * h;
  }
  return s;
}

/* ---------------------------------------------------------------------------
 * ③ 可复用 Spring 类（x19 的写法，最省事）
 * 用在：列表让位、卡片落座、多个元素各自独立动画
 * ------------------------------------------------------------------------- */
export class Spring {
  constructor(value, k = 320, c = 26) {
    this.x = value; this.v = 0; this.target = value;
    this.k = k; this.c = c;
  }
  to(target, v0) {
    this.target = target;
    if (v0 != null) this.v = v0;    // 松手时把手指速度交给它 → "接住力气"
  }
  step(dt) {
    const acc = -this.k * (this.x - this.target) - this.c * this.v;
    this.v += acc * dt;
    this.x += this.v * dt;
    return this.x;
  }
  get done() {
    return Math.abs(this.x - this.target) < 1e-3 && Math.abs(this.v) < 1e-3;
  }
}

/* ---------------------------------------------------------------------------
 * ④ 逐帧驱动循环（配合 ② ③ 用）
 * ------------------------------------------------------------------------- */
export function animate(fn) {
  let raf = 0, last = performance.now();
  const tick = (now) => {
    const dt = Math.min(0.033, (now - last) / 1000);   // 上限 33ms，防切后台炸
    last = now;
    if (fn(dt) === false) return;                       // 返回 false 则停
    raf = requestAnimationFrame(tick);
  };
  raf = requestAnimationFrame(tick);
  return () => cancelAnimationFrame(raf);
}

/* ---------------------------------------------------------------------------
 * 参数速查（实测）
 *   按钮按压 / 指示器位置    k=300  ζ=0.5   → c≈17
 *   开关滑块缩放            k=250  ζ=0.6~0.7
 *   状态值切换              k=1000 ζ=1.0   （不过冲，干脆）
 *   卡片落座                k=200  c=15
 *   拖拽让位                k=320  c=26
 *   共享元素转场            k=240  c=27   （可中断）
 *   卡片展开                k=170  c=22
 *   歌词追行                k=150  c=19
 *   字下落                  k=95   c=9    （很弹）
 * ------------------------------------------------------------------------- */

/* ---------------------------------------------------------------------------
 * ⑤ 内容透明化：形变/重排期间用模糊盖住，形状稳定后再清晰
 * 这条也能救"切页时布局跳一下"——用户看到的是过场，不是抽了一下
 * ------------------------------------------------------------------------- */
export function contentStyle(shapeDone, maxBlur = 12) {
  const k = Math.min(1, Math.max(0, (shapeDone - 0.7) / 0.3));  // 最后 30% 才清晰
  return {
    filter: `blur(${(1 - k) * maxBlur}px)`,
    opacity: Math.min(1, shapeDone * 2)
  };
}

/* ---------------------------------------------------------------------------
 * ⑥ 形变：宽/高/圆角/位置共用同一个进度
 * ------------------------------------------------------------------------- */
export function morphRect(a, b, s) {
  const mix = (x, y) => x + (y - x) * s;
  return {
    x: mix(a.x, b.x), y: mix(a.y, b.y),
    w: mix(a.w, b.w), h: mix(a.h, b.h),
    r: Math.max(8, mix(a.r, b.r))
  };
}

/* ---------------------------------------------------------------------------
 * ⑦ 飞行拉伸：顺着运动方向拉长，面积大致不变
 * ------------------------------------------------------------------------- */
export function flyStretch(w, h, e, amount = 0.25) {
  const s = 1 + amount * Math.sin(Math.PI * e);
  return { w: w / Math.sqrt(s), h: h * s };
}
