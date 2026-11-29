# tech-reserve · UI 技术储备

> 目的：把「液态玻璃 / 动效 / 新拟态 / 去 AI 味」这套 UI 技术**变成可继承的知识**。
> 换机器、换 AI、换项目，读这个目录就能直接干活，不用重新找资料。

## 这是什么

22 个资料包（原作者：**画心人 simot0etf**，MIT 许可）的**完整技术提炼**。
不是读书笔记，是**可执行规格**：每个公式都带数值，每段代码都能直接抄。

原始资料已完整读过一遍，含全部 133 个文件里的算法代码、着色器、CSS。

## 目录

| 文件 | 内容 | 什么时候看 |
|---|---|---|
| [`01-liquid-glass.md`](01-liquid-glass.md) | 液态玻璃：六层原理、三种实现、**全部参数与调参规律** | 做玻璃质感的任何东西 |
| [`02-motion.md`](02-motion.md) | 动效：弹簧三种写法、橡皮筋、形变、**21 个动效的精确参数** | 觉得"没手感"的时候 |
| [`03-edge-glow-and-merge.md`](03-edge-glow-and-merge.md) | 边缘光（周长坐标）、融球三种实现、玻璃叠玻璃 | 做发光边框 / 加载态 |
| [`04-neumorphism.md`](04-neumorphism.md) | 新拟态：三条规则两道光 | 做浅色拟物界面 |
| [`05-ui-self-audit.md`](05-ui-self-audit.md) | **去 AI 味 · UI 自检表**（本项目的落地版） | 每次交付前过一遍 |
| [`COVERAGE.md`](COVERAGE.md) | **覆盖清单**：22 个包逐包提炼了什么、未读部分是为什么 | 怀疑"是不是漏了"时看 |
| [`SOURCES.md`](SOURCES.md) | 22 个原始包的清单、作者、许可 | 需要追溯出处 |

## 代码片段（可直接复制）

| 片段 | 内容 |
|---|---|
| [`snippets/spring.js`](snippets/spring.js) | 弹簧三种写法（解析解 / 逐帧 / SwiftUI 参数）+ Spring 类 |
| [`snippets/rubber.js`](snippets/rubber.js) | 橡皮筋 + 跟手（iOS 逆向系数 0.55） |
| [`snippets/glass.css`](snippets/glass.css) | 五行磨砂 / 彩虹折射边 / 高光暗边 / 卡片焦散影 / goo 融合 |
| [`snippets/glass-core.cs`](snippets/glass-core.cs) | C# 关键算法：SDF、位移图、双线性取色、弹簧 timer |
| [`snippets/glass.frag`](snippets/glass.frag) | GLSL 完整片元着色器（带注释） |

## 三条铁律（先看这个，能省掉大量返工）

1. **纯色背景上看不出折射。** 折射是把背景像素挪位置，纯色挪到哪都一样。
   纯色界面想要"玻璃感"，只能靠**高光、厚度、阴影**——不是靠折射。
2. **同屏玻璃 ≤ 5~6 块。** `backdrop-filter` 和 `feDisplacementMap` 都吃 GPU，超了就掉帧。
3. **动画只动 `transform` 和 `opacity`。** 动 `width/top/margin` 会触发重排，手机必掉帧。
   唯一例外：滑动删除时的高度收起（0.32s）。

## 给 AI 的调用方式

新会话里说：

```
请先读 tech-reserve/README.md，然后按我接下来要做的效果，
读对应的 01~05 号文档。所有数值以文档为准，不要自己发明。
```

## 与本项目的关系

这份储备**不绑定 Adb_Tool**，是通用 UI 技术。
落地建议写在 [`05-ui-self-audit.md`](05-ui-self-audit.md) 的最后一节「本项目怎么用」。
