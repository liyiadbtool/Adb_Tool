# 04 · 新拟态（Neumorphism）

> 来源：x20（Vol.2 六个组件）x22（Vol.1）
> 一句话：**凸起的 = 能按；凹陷的 = 能装；从凸变成凹 = 状态变了。**

---

## 一、三条规则

### 规则 1：凸起的 = 能按

数字键、滑块、开关圆钮、按钮 —— 一切"可以点"的东西都是凸的。

### 规则 2：凹陷的 = 能装

凹槽、轨道、分段栏底、输入区、时间窗口 —— 一切"装东西"的区域都是凹的。

### 规则 3：从凸变成凹 = 状态变了

**这是新拟态唯一的语义表达方式。** 按下去不弹回来，说明被选中 / 完成了 / 打开了。

> 如果状态只换颜色、不换凹凸，用户就看不出来"已经按过了"。
> 这是新拟态最常见的翻车点（见 §5）。

---

## 二、两道光（核心光学）

```css
/* 左上：亮 */
box-shadow: -12px -12px 24px #FFFFFF;
/* 右下：暗 */
box-shadow:  12px 12px 24px rgba(158, 172, 194, .72);
```

**暗影不能用纯黑**。用带蓝的灰 `#9EACC2` 一类，否则像脏污不像阴影。

---

## 三、完整令牌（可直接用）

```css
:root {
  --neu-bg:    #E3E8EF;                  /* 底色：组件和背景必须同色 */
  --neu-hi:    rgba(255,255,255,.95);    /* 左上亮光 */
  --neu-lo:    rgba(158,172,194,.72);    /* 右下暗影 */
  --neu-sheen: linear-gradient(145deg, #EDF1F6, #DAE0E8);  /* 凸面微光 */
  --neu-well:  linear-gradient(145deg, #DCE2EA, #E8EDF3);  /* 凹面 */
  --neu-d:     12px;                     /* 深度 */
  --neu-r:     28px;                     /* 圆角 */
  --ink:   #2F3747;                      /* 正文 */
  --ink-2: #8791A3;
  --ink-3: #AEB6C4;

  /* 强调色只点在"状态"上，低饱和 */
  --amber:#E9A65A; --coral:#DE8460; --teal:#4E9E9A;
  --sage:#86B886;  --rose:#C9707F;  --slate:#6E8DB7;

  --neu-spring: cubic-bezier(.34, 1.56, .64, 1);  /* 松手回弹，带过冲 */
  --neu-settle: cubic-bezier(.2, .9, .3, 1.15);   /* 按进去并停住 */
}

/* 凸 */
.neu-raised {
  background: var(--neu-sheen);
  border-radius: var(--neu-r);
  box-shadow:
    calc(var(--neu-d) * -1) calc(var(--neu-d) * -1) calc(var(--neu-d) * 2) var(--neu-hi),
     var(--neu-d)          var(--neu-d)             calc(var(--neu-d) * 2) var(--neu-lo);
  transition: box-shadow .35s var(--neu-spring),
              transform  .35s var(--neu-spring),
              background .3s;
}

/* 凹 */
.neu-inset {
  background: var(--neu-well);
  border-radius: var(--neu-r);
  box-shadow:
    inset var(--neu-d)          var(--neu-d)          calc(var(--neu-d) * 2) var(--neu-lo),
    inset calc(var(--neu-d)*-1) calc(var(--neu-d)*-1) calc(var(--neu-d) * 2) var(--neu-hi);
}

/* 按一下：深度收到 15%，松手回弹 */
.neu-press:active,
.neu-press.is-pressed {
  --neu-d: 2px;
  transform: scale(.97);
  transition-duration: .08s;
}

/* 状态切换：凸 → 凹，停住不回弹 */
.neu-raised.is-on,
.neu-raised[aria-checked="true"],
.neu-raised[aria-pressed="true"] {
  background: var(--neu-well);
  box-shadow:
    inset calc(var(--neu-d)*.6)  calc(var(--neu-d)*.6)  calc(var(--neu-d)*1.2) var(--neu-lo),
    inset calc(var(--neu-d)*-.6) calc(var(--neu-d)*-.6) calc(var(--neu-d)*1.2) var(--neu-hi);
  transition: box-shadow .3s var(--neu-settle), background .3s;
}

/* 禁用：贴平 + 变淡 */
.neu-raised:disabled {
  --neu-d: 0px;
  opacity: .45;
  cursor: not-allowed;
  transform: none;
}
```

---

## 四、深度与动效参数

| 元素 | 深度 |
|---|---|
| 大卡片 | 20~26px |
| 按钮 | 8~14px |
| 小部件（小圆点、小格） | 4~6px |

| 交互 | 参数 |
|---|---|
| 普通按压 | 深度 → 15%，**80ms 按下**；松手 `--neu-spring` **350ms** |
| 状态切换（凸→凹） | `--neu-settle` **300ms**，停在凹陷，不回弹 |
| 滑块 / 分段栏移动 | 用 spring 曲线，"滑过去"而不是"跳过去" |

---

## 五、四个翻车点（原文列的，全部命中我的心智）

| # | 翻车 | 后果 | 怎么修 |
|---|---|---|---|
| 1 | **状态只换颜色、不换凹凸** | 用户看不出"已经按过了" | 完成/选中必须真的凹下去 |
| 2 | **所有东西都凸** | 分不清哪里能点 | 凹陷留给"装内容"的区域 |
| 3 | **暗影太黑**（用纯黑） | 像脏污，不像阴影 | 用带蓝的灰 `#9EACC2` |
| 4 | **文字也"新拟态化"** | 对比度太低，看不清 | 正文用深色 `#2F3747`，别让字也拟物 |

### 还有一条隐含的坑（原文强调两次）

> **组件与背景必须同色；颜色只点在状态上。**

如果卡片比背景亮一档（这是现在主流"层级靠明度差"的做法），
新拟态就不成立了 —— 它要求**完全没有明度差，层次只靠光影**。

**这一条决定了：新拟态和"卡片浮在背景上"的设计语言互斥，不能混用。**

---

## 六、什么时候用 / 不用

| ✅ 适合 | ❌ 不适合 |
|---|---|
| 浅色、柔和、消费类 App | **深色主题**（光影逻辑反了，要重写一套） |
| 一体感强的单页工具（计算器、遥控器） | 数据密集的表格/终端（可读性优先） |
| 需要"物理按键"隐喻（音乐播放器、旋钮） | 需要强层级对比的界面（新拟态天生层级弱） |
| 品牌调性偏"软"的产品 | 需要无障碍高对比的场景 |

> **判断口诀**：如果这个界面必须靠"卡片比背景亮一点"来分层，就不要用新拟态。
