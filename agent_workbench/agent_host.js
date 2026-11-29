/* ============================================================================
   Agent 工作台 · 父页宿主桥（阶段三）

   放在顶层文档（ui.html）里运行。iframe 里的 agent-bridge.js 拿不到
   chrome.webview，所以四段通信必须由这里中转：

     iframe --{__agent:1,type:'req'}--> 本文件
     本文件 --{kind:'agentreq',id,op,args}--> C#
     C#     --{kind:'agentres',id,ok,data,err}--> 本文件
     本文件 --{__agent:1,type:'res'}--> iframe

   同时把主界面算好的主题色推给 iframe（HEX，不做名字解析）。

   ★ 目前 C# 还没有 case "agentreq"。转发后若 60ms 内没有真实回包，
     由本地桩兜底；真实回包先到则取消桩。等 C# 接上后删除桩即可。
     这个桩只用于"界面能跑通"，不是真实 adb 执行。

   本文件不渲染 UI，不含任何颜色/圆角/间距值。
   ============================================================================ */

(function (G) {
  'use strict';

  var NS = 1;
  var WAIT_HOST_MS = 60;      // 给 C# 真实回包的优先窗口
  var frame = null;
  var booted = false;
  var pushTimer = null;
  var seq = 0;
  var settled = Object.create(null);
  var fallback = Object.create(null);
  var stats = { req: 0, res: 0, stub: 0, csharp: 0, duplicate: 0, theme: 0 };

  function hasHost() {
    return !!(G.chrome && G.chrome.webview && G.chrome.webview.postMessage);
  }

  function log(s) { /* 预留：需要排查时在这里挂 console */ }

  /* ------------------------------------------------------------------
     桩：模拟 C# 的 agentres（三个 op）
     ------------------------------------------------------------------ */
  function stubReply(req) {
    var a = req.args || {};
    if (a.__drop) return null;                 // 永不回包 → 触发 iframe 侧超时
    var ok = !a.__fail;
    var data = null;
    if (ok) {
      if (req.op === 'adb.shell') {
        data = 'stub$ ' + a.cmd + '\n(device online)';
      } else if (req.op === 'fs.read') {
        data = 'stub file: ' + a.path + '\n(line 1)';
      } else if (req.op === 'logcat.tail') {
        var n = Number(a.n) || 1, lines = [];
        for (var i = 1; i <= n; i++)
          lines.push('12-01 10:00:00.000  stub  I  line ' + i + '/' + n);
        data = lines.join('\n');
      } else {
        ok = false;
      }
    }
    return {
      kind: 'agentres', id: req.id, ok: ok,
      data: data, err: ok ? null : (a.__err || 'stub: ' + req.op + ' failed')
    };
  }

  /* ------------------------------------------------------------------
     收：iframe 的请求 → 转发给 C# → 兜底桩
     ------------------------------------------------------------------ */
  function onReq(d) {
    if (!d || typeof d.id !== 'string') return;
    if (settled[d.id]) return;
    stats.req++;
    seq++;

    /* ① 父页 → C#（协议要求顶层字段，不能塞进 data 里） */
    if (hasHost()) {
      try {
        G.chrome.webview.postMessage({
          kind: 'agentreq', id: d.id, op: d.op, args: d.args
        });
      } catch (e) { log('post agentreq failed: ' + e.message); }
    }

    /* ② 桩兜底：真实回包先到就取消 */
    fallback[d.id] = setTimeout(function () {
      delete fallback[d.id];
      if (settled[d.id]) return;
      var res = stubReply(d);
      if (!res) return;                 // __drop：故意不回包
      setTimeout(function () { onRes(res, 'stub'); },
        Math.max(0, Number(d.args && d.args.__delay) || 0));
    }, WAIT_HOST_MS);
  }

  /* ------------------------------------------------------------------
     收：C# 的回包 → 转成 iframe 能看懂的 res
     ------------------------------------------------------------------ */
  function onRes(m, src) {
    if (!m || m.kind !== 'agentres') return;
    if (settled[m.id]) { stats.duplicate++; return; }
    settled[m.id] = 1;
    setTimeout(function () { delete settled[m.id]; }, 30000);

    if (fallback[m.id]) {
      clearTimeout(fallback[m.id]);
      delete fallback[m.id];
    }
    stats.res++;
    stats[src === 'csharp' ? 'csharp' : 'stub']++;

    var msg = {
      __agent: NS, type: 'res', id: m.id,
      ok: m.ok === true, data: m.data, err: m.err
    };
    deliver(msg);
  }

  function deliver(msg) {
    if (!frame || !frame.contentWindow) return;
    try { frame.contentWindow.postMessage(msg, '*'); }
    catch (e) { log('deliver failed: ' + e.message); }
  }

  /* ------------------------------------------------------------------
     推主题：所有色值取计算后的现算值
     agent 侧直接 setProperty，不解析 'blue' 这类名字
     ------------------------------------------------------------------ */
  function pushTheme() {
    if (!frame || !frame.contentWindow) return null;
    var r = document.documentElement;
    var cs = getComputedStyle(r);
    var name = r.getAttribute('data-fsize') || 'm';
    var msg = {
      __agent: NS, type: 'theme',
      theme: r.getAttribute('data-theme') || 'dark',
      accent: cs.getPropertyValue('--accent').trim(),
      accentSoft: cs.getPropertyValue('--accent-soft').trim(),
      onAccent: cs.getPropertyValue('--on-accent').trim(),
      fsize: name,                       // 不推 px：ZoomFactor 会整体缩放
      fsizeName: name
    };
    try {
      frame.contentWindow.postMessage(msg, '*');
      stats.theme++;
      return msg;
    } catch (e) { return null; }
  }

  /* ui.html 的 applyTheme / applyAccent / applySize 会调用它 */
  function safePush() {
    if (pushTimer) clearTimeout(pushTimer);
    pushTimer = setTimeout(function () { pushTimer = null; pushTheme(); }, 0);
  }
  G.pushThemeToAgent = safePush;

  /* ------------------------------------------------------------------
     页签同步：switchTab 不认识新页签，观察 .tab.active 即可，
     不改 switchTab 本体（HANDOFF 阶段三要求）
     ------------------------------------------------------------------ */
  function syncTab() {
    var tab = document.querySelector('.tab[data-tab="agent"]');
    var page = document.getElementById('page-agent');
    if (!tab || !page) return;
    var on = tab.classList.contains('active');
    page.classList.toggle('active', on);
    if (on) safePush();
  }

  function boot() {
    if (booted) return;
    booted = true;
    frame = document.getElementById('agent-frame');
    if (!frame) return;

    window.addEventListener('message', function (ev) {
      var d = ev && ev.data;
      if (!d || d.__agent !== NS) return;
      if (ev.source !== frame.contentWindow) return;
      if (d.type === 'req') onReq(d);
      else if (d.type === 'ready') safePush();
    });

    if (hasHost()) {
      try {
        G.chrome.webview.addEventListener('message', function (ev) {
          var m = ev && ev.data;
          if (typeof m === 'string') { try { m = JSON.parse(m); } catch (e) { return; } }
          if (m && m.kind === 'agentres') onRes(m, 'csharp');
        });
      } catch (e) {}
    }

    if (frame.addEventListener) frame.addEventListener('load', safePush);
    /* iframe 可能早于父页 boot 完成，补推两次保证首帧主题正确 */
    setTimeout(safePush, 200);
    setTimeout(safePush, 800);

    var bar = document.querySelector('.tabs');
    if (bar && window.MutationObserver)
      new MutationObserver(syncTab).observe(bar, {
        subtree: true, childList: true, attributes: true, attributeFilter: ['class']
      });
    if (window.MutationObserver)
      new MutationObserver(safePush).observe(document.documentElement, {
        attributes: true,
        attributeFilter: ['data-theme', 'data-accent', 'data-fsize', 'style']
      });
    syncTab();
  }

  G.__agentHostStats = function () {
    return {
      req: stats.req, res: stats.res, stub: stats.stub,
      csharp: stats.csharp, duplicate: stats.duplicate, theme: stats.theme,
      hasHost: hasHost(), booted: booted, seq: seq
    };
  };

  if (document.readyState === 'loading')
    document.addEventListener('DOMContentLoaded', boot);
  else
    boot();

})(window);
