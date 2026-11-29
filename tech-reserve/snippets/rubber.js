/* ============================================================================
 * rubber.js · 橡皮筋 + 跟手
 * 来源：x11（画心人 simot0etf，MIT）
 * 用途：拖拽到边界时"拉得动但拉不远"——iOS 的手感来源
 * ========================================================================== */

/**
 * 超出边界后的位移（橡皮筋）
 * @param x 超出边界的距离（px，带符号）
 * @param d 最多能拉出多远（px）
 * @param c 系数，0.55 是 iOS 逆向值；越小越难拉
 */
export const rubber = (x, d, c = 0.55) =>
  Math.sign(x) * (1 - 1 / ((Math.abs(x) * c) / d + 1)) * d;

/**
 * 手指位置 → 元素位置
 * 范围内 1:1 跟手，超出部分走橡皮筋
 * @param raw   手指相对按下点的位移
 * @param bound 边界（免费行程）
 * @param d     超出后最多再拉多远
 */
export const follow = (raw, bound, d, c = 0.55) => {
  const e = Math.abs(raw) - bound;
  return e <= 0 ? raw : Math.sign(raw) * (bound + rubber(e, d, c));
};

/* ---------------------------------------------------------------------------
 * 完整用法：拖拽 + 接住速度 + 松手回弹
 * ------------------------------------------------------------------------- */

export function makeDraggable(el, { boundX = 40, boundY = 40, maxX = 220, maxY = 160 } = {}) {
  let x = 0, y = 0, vx = 0, vy = 0;
  let down = false, sx = 0, sy = 0, lx = 0, ly = 0, lt = 0;

  el.style.touchAction = 'none';

  el.addEventListener('pointerdown', (e) => {
    down = true;
    el.setPointerCapture(e.pointerId);
    sx = e.clientX - x; sy = e.clientY - y;
    lx = e.clientX; ly = e.clientY; lt = performance.now();
  });

  el.addEventListener('pointermove', (e) => {
    if (!down) return;
    // 速度（px/s），供松手时交给弹簧
    const t = performance.now();
    const dt = Math.max(1, t - lt) / 1000;
    vx = (e.clientX - lx) / dt;
    vy = (e.clientY - ly) / dt;
    lx = e.clientX; ly = e.clientY; lt = t;

    // 跟手 + 橡皮筋
    x = follow(e.clientX - sx, boundX, maxX);
    y = follow(e.clientY - sy, boundY, maxY);
    el.style.transform = `translate(${x}px, ${y}px)`;
  });

  const up = () => { down = false; };
  el.addEventListener('pointerup', up);
  el.addEventListener('pointercancel', up);

  return {
    get velocity() { return { vx, vy }; },
    reset() { x = y = vx = vy = 0; el.style.transform = ''; }
  };
}

/* ---------------------------------------------------------------------------
 * 光标跟随的径向高光（x11 的另一个技巧）
 * CSS：
 *   .card::after {
 *     content:''; position:absolute; inset:0; pointer-events:none;
 *     opacity: var(--g, 0);
 *     background: radial-gradient(160px 110px at var(--x,50%) var(--y,50%),
 *                 rgba(255,245,225,.55), transparent 70%);
 *   }
 * 然后在 pointermove 里改 --x / --y，在 enter/leave 时改 --g（0~1）
 * ------------------------------------------------------------------------- */
export function attachGlow(el, radius = 160) {
  const r = el.getBoundingClientRect();
  el.style.setProperty('--x', (r.width / 2) + 'px');
  el.style.setProperty('--y', (r.height / 2) + 'px');

  el.addEventListener('pointermove', (e) => {
    const b = el.getBoundingClientRect();
    el.style.setProperty('--x', (e.clientX - b.left) + 'px');
    el.style.setProperty('--y', (e.clientY - b.top) + 'px');
  });
  el.addEventListener('pointerenter', () => el.style.setProperty('--g', '1'));
  el.addEventListener('pointerleave', () => el.style.setProperty('--g', '0'));
}
