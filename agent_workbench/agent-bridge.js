/* ============================================================================
   Agent 工作台 · 通信桥（阶段二）

   协议（四段，缺一不可）
     agent  → 父页   { __agent:1, type:'req', id:'r-0001', op, args }
     父页   → C#     { kind:'agentreq',          id,       op, args }
     C#     → 父页   { kind:'agentres',          id, ok, data, err }
     父页   → agent  { __agent:1, type:'res',    id, ok, data, err }

   为什么这样分层：
     WebView2 只给顶层文档注入 chrome.webview，iframe 里没有；
     所以 agent 只能 postMessage 给父页，由父页转发给 C#。
     桥只负责「发出去 + 按 id 收回来」，不知道宿主是谁 ——
     真实 C# 与测试桩对它是同一种消息。

   容错契约
     · 30s 默认超时（单次请求可覆盖）；超时后回包到达视为孤儿
     · 回包乱序、并发都按 id 配对，不按到达顺序
     · ok:false / 超时 / 参数非法 → reject，err.code 可判因
     · 未知 id / 重复回包不会误伤任何 pending
     · 只放行 3 个 op，fs.read 额外做路径白名单

   本文件不含任何样式值（颜色/圆角/间距/时长），只管通信。
   ============================================================================ */

(function (global) {
  'use strict';

  var NS = 1;   // 命名空间标记值；消息键名固定写作 __agent
  var DEFAULT_TIMEOUT = 30000;      // HANDOFF §8：桩永不回包 → 30s 后报错
  var TYPE_REQ = 'req';
  var TYPE_RES = 'res';

  /* ------------------------------------------------------------------
     允许调用的 op（先只开三个，跑通再加）
     ------------------------------------------------------------------ */
  var OPS = {
    'adb.shell': {
      desc: '执行 adb shell 命令',
      check: function (a) {
        if (!a || typeof a.cmd !== 'string' || !a.cmd.trim())
          return 'adb.shell 需要非空 cmd';
        if (a.cmd.indexOf('\u0000') >= 0) return 'cmd 含非法字符';
        return null;
      }
    },
    'fs.read': {
      desc: '读取本地文件（限白名单）',
      check: function (a) {
        if (!a || typeof a.path !== 'string' || !a.path.trim())
          return 'fs.read 需要非空 path';
        var p = a.path.trim();
        if (p.indexOf('\u0000') >= 0) return 'path 含非法字符';
        if (/(^|[\\/])\.\.([\\/]|$)/.test(p)) return 'path 不允许 .. 目录穿越';
        // 反斜杠统一成正斜杠再比对，兼容 Windows 路径
        var norm = p.replace(/\\/g, '/').toLowerCase();
        var allow = config.fsAllow.some(function (prefix) {
          return norm.indexOf(prefix.replace(/\\/g, '/').toLowerCase()) === 0;
        });
        if (!allow) return 'path 不在白名单内';
        return null;
      }
    },
    'logcat.tail': {
      desc: '取最近 N 行 logcat',
      check: function (a) {
        if (!a) return 'logcat.tail 需要 args';
        var n = a.n === undefined || a.n === '' ? 100 : Number(a.n);
        if (!isFinite(n) || Math.floor(n) !== n || n < 1 || n > 1000)
          return 'logcat.tail 的 n 必须是 1..1000 的整数';
        return null;
      }
    }
  };

  /* 默认白名单很窄：宿主可用 configure({fsAllow:[...]}) 注入自己的目录。
     ★ 前端白名单只是"早失败"，真正的安全边界必须在 C# 侧再校验一次。 */
  var DEFAULT_FS_ALLOW = [
    '/sdcard/adb_tool/',
    '/sdcard/download/',
    '/data/local/tmp/',
    './logs/'
  ];

  var config = {
    timeoutMs: DEFAULT_TIMEOUT,
    fsAllow: DEFAULT_FS_ALLOW.slice()
  };

  /* ------------------------------------------------------------------
     内部状态
     ------------------------------------------------------------------ */
  var seq = 0;
  var pending = Object.create(null);   // id -> entry
  var settled = Object.create(null);   // id -> true（用于识别重复回包）
  var listeners = Object.create(null); // event -> [fn]
  var stat = { sent: 0, ok: 0, fail: 0, timeout: 0, orphan: 0, duplicate: 0 };

  function BridgeError(message, info) {
    this.name = 'BridgeError';
    this.message = message || 'bridge error';
    info = info || {};
    this.code = info.code || 'bridge';
    this.id = info.id || '';
    this.op = info.op || '';
    this.err = info.err;
    this.data = info.data;
  }
  BridgeError.prototype = Object.create(Error.prototype);
  BridgeError.prototype.constructor = BridgeError;

  function nextId() {
    seq += 1;
    // 4 位补零，超过 9999 后自然增长，不会重复
    return 'r-' + ('0000' + seq).slice(-4);
  }

  function emit(type, payload) {
    var list = listeners[type];
    if (!list) return;
    for (var i = 0; i < list.length; i++) {
      try { list[i](payload); } catch (e) { /* 订阅者异常不影响协议 */ }
    }
  }

  function state() {
    var n = 0;
    for (var k in pending) if (Object.prototype.hasOwnProperty.call(pending, k)) n++;
    return {
      pending: n,
      sent: stat.sent, ok: stat.ok, fail: stat.fail,
      timeout: stat.timeout, orphan: stat.orphan, duplicate: stat.duplicate
    };
  }

  function on(type, fn) {
    if (typeof fn !== 'function') return function () {};
    (listeners[type] || (listeners[type] = [])).push(fn);
    return function () { off(type, fn); };
  }

  function off(type, fn) {
    var list = listeners[type];
    if (!list) return;
    var i = list.indexOf(fn);
    if (i >= 0) list.splice(i, 1);
  }

  /* ------------------------------------------------------------------
     发：agent → 父页
     ------------------------------------------------------------------ */
  function destination() {
    return (global.parent && global.parent !== global) ? global.parent : global;
  }

  function isEmbedded() {
    return !!(global.parent && global.parent !== global);
  }

  function post(msg) {
    try {
      destination().postMessage(msg, '*');
      return true;
    } catch (e) {
      return false;
    }
  }

  function request(op, args, opts) {
    opts = opts || {};

    // 参数校验失败也要走 reject，调用方只需一个 catch
    if (!OPS[op]) {
      return Promise.reject(new BridgeError('不支持的 op: ' + op,
        { code: 'unsupported_op', op: op }));
    }
    var bad = OPS[op].check(args);
    if (bad) {
      return Promise.reject(new BridgeError(bad,
        { code: 'invalid_arg', op: op, err: bad }));
    }
    // logcat.tail 允许用字符串数字；发之前归一化，保证 C# 收到 number
    var wireArgs = args;
    if (op === 'logcat.tail') wireArgs = { n: Number(args.n === '' ? 100 : args.n) };

    var id = nextId();
    var timeoutMs = opts.timeoutMs === undefined ? config.timeoutMs : opts.timeoutMs;

    return new Promise(function (resolve, reject) {
      var entry = {
        id: id, op: op, args: wireArgs,
        resolve: resolve, reject: reject,
        startedAt: Date.now(), timer: null, settled: false
      };

      // 先登记 pending 再 post，避免同步回包（测试桩可能这么做）找不到条目
      pending[id] = entry;

      if (timeoutMs > 0) {
        entry.timer = global.setTimeout(function () {
          if (entry.settled) return;
          entry.settled = true;
          delete pending[id];
          // 超时完成的请求不写 settled：之后迟到的回包应算"孤儿包"，
          // 而不是和正常结算后的重复包混为一类。
          stat.timeout++;
          emit('state', state());
          reject(new BridgeError('请求超时（' + timeoutMs + 'ms）未收到回包',
            { code: 'timeout', id: id, op: op, timeoutMs: timeoutMs }));
        }, timeoutMs);
      }

      var msg = { __agent: 1, type: TYPE_REQ, id: id, op: op, args: wireArgs };
      var sent = post(msg);
      if (!sent) {
        // postMessage 抛错：清掉刚登记的 pending，避免空等
        entry.settled = true;
        if (entry.timer) global.clearTimeout(entry.timer);
        delete pending[id];
        reject(new BridgeError('无法向父页发送消息', { code: 'post_failed', id: id, op: op }));
        return;
      }
      stat.sent++;
      emit('state', state());
    });
  }

  /* ------------------------------------------------------------------
     收：父页 → agent
     ------------------------------------------------------------------ */
  function settle(msg) {
    var id = msg.id;
    if (typeof id !== 'string') return;

    var entry = pending[id];
    if (!entry || entry.settled) {
      // 已结算过的 id 再回来 = 重复包；从未登记的 = 孤儿包
      if (settled[id]) stat.duplicate++;
      else stat.orphan++;
      emit('state', state());
      return;
    }

    entry.settled = true;
    if (entry.timer) global.clearTimeout(entry.timer);
    delete pending[id];
    settled[id] = true;

    var ms = Date.now() - entry.startedAt;
    if (msg.ok === true) {
      stat.ok++;
      emit('state', state());
      emit('res', { id: id, op: entry.op, ok: true, data: msg.data, ms: ms });
      entry.resolve({ id: id, op: entry.op, ok: true, data: msg.data, ms: ms });
    } else {
      stat.fail++;
      emit('state', state());
      var err = new BridgeError(String(msg.err || '宿主返回失败'), {
        code: 'remote', id: id, op: entry.op, err: msg.err, data: msg.data
      });
      emit('res', { id: id, op: entry.op, ok: false, err: msg.err, ms: ms });
      entry.reject(err);
    }
  }

  function onMessage(e) {
    var m = e && e.data;
    if (!m || m.__agent !== NS) return;

    // 嵌入态只接受来自父页的消息，避免同页其它 iframe 伪造
    if (isEmbedded() && e.source && e.source !== global.parent) return;

    if (m.type === TYPE_RES) {
      settle(m);
    } else if (m.type === 'theme') {
      emit('theme', m);
    } else if (m.type === 'ready') {
      emit('ready', m);
    }
  }

  global.addEventListener('message', onMessage, false);

  /* ------------------------------------------------------------------
     独立预览桩：仅当没有父页（直接双击 agent.html）时启用
     桩走真实 postMessage 回路，和真实宿主的消息形状完全一致。
     ------------------------------------------------------------------ */
  var stubCfg = {
    enabled: true,
    delay: 120,
    mode: 'normal',       // normal | drop | fail | duplicate
    lateAfter: 0          // drop 模式下延迟补发（用来验证超时后的孤儿包）
  };

  function stubResponse(op, args, id) {
    if (stubCfg.mode === 'fail') {
      return { ok: false, err: 'STUB_ACCESS_DENIED: ' + op };
    }
    if (op === 'adb.shell') return { ok: true, data: 'stub$ ' + args.cmd + '\n(device online)' };
    if (op === 'fs.read') return { ok: true, data: 'stub file: ' + args.path + '\n(line 1)' };
    if (op === 'logcat.tail') {
      var n = Number(args.n) || 1, a = [];
      for (var i = 1; i <= n; i++) a.push('12-01 10:00:00.000  stub  I  line ' + i + '/' + n);
      return { ok: true, data: a.join('\n') };
    }
    return { ok: false, err: 'unsupported op: ' + op };
  }

  function onStubMessage(e) {
    if (!stubCfg.enabled || isEmbedded()) return;
    var m = e && e.data;
    if (!m || m.__agent !== NS || m.type !== TYPE_REQ) return;

    var mk = function () {
      var r = stubResponse(m.op, m.args, m.id);
      var msg = { __agent: 1, type: TYPE_RES, id: m.id, ok: r.ok, data: r.data, err: r.err };
      global.postMessage(msg, '*');
      if (stubCfg.mode === 'duplicate') global.postMessage(msg, '*');
    };

    if (stubCfg.mode === 'drop') {
      if (stubCfg.lateAfter > 0) global.setTimeout(mk, stubCfg.lateAfter);
      return;                       // 永不回包 → 触发超时
    }
    global.setTimeout(mk, stubCfg.delay);
  }

  global.addEventListener('message', onStubMessage, false);

  /* ------------------------------------------------------------------
     对外 API
     ------------------------------------------------------------------ */
  var api = {
    version: 2,
    ops: Object.keys(OPS),
    DEFAULT_TIMEOUT: DEFAULT_TIMEOUT,

    request: request,
    on: on,
    off: off,
    stats: state,
    configure: function (cfg) {
      cfg = cfg || {};
      if (cfg.timeoutMs !== undefined) config.timeoutMs = cfg.timeoutMs;
      if (cfg.fsAllow) config.fsAllow = cfg.fsAllow.slice();
      return api;
    },
    // 宿主把 C# 回包交给父页时，父页可用它直接注入（也可走 postMessage）
    handleResponse: settle,
    isEmbedded: isEmbedded,

    postReady: function () {
      if (!isEmbedded()) return false;   // 独立预览不需要父页
      return post({ __agent: 1, type: 'ready' });
    },

    // 测试用：暴露状态但不暴露可篡改的引用
    _pendingIds: function () { return Object.keys(pending); },
    _clearSettled: function () { settled = Object.create(null); },

    stub: {
      configure: function (cfg) {
        cfg = cfg || {};
        for (var k in stubCfg) if (cfg[k] !== undefined) stubCfg[k] = cfg[k];
        return api.stub;
      },
      state: function () {
        return { enabled: stubCfg.enabled, delay: stubCfg.delay,
                 mode: stubCfg.mode, lateAfter: stubCfg.lateAfter };
      }
    }
  };

  global.AgentBridge = api;

})(typeof window !== 'undefined' ? window : this);
