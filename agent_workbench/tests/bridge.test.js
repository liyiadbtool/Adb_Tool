/* ============================================================================
   agent-bridge.js 协议内核测试（Node，无浏览器）

   在 vm 沙箱里给桥注入假 window / 假父页 / 真定时器：
     · 父页只收 {__agent:1,type:'req'}，测试自行按 id 回 {type:'res'}
     · 这样测的是桥本身，不靠任何 UI 断言

   覆盖 HANDOFF §8 四个必做场景 + 白名单 / 孤儿 / 重复包 / 来源校验
   运行：node agent_workbench/tests/bridge.test.js
   ============================================================================ */
'use strict';

var fs = require('fs');
var path = require('path');
var vm = require('vm');
var assert = require('assert');

var SRC = fs.readFileSync(path.join(__dirname, '..', 'agent-bridge.js'), 'utf8');

function boot() {
  var sent = [];
  var listeners = {};
  var fakeParent = {
    postMessage: function (m) { sent.push(JSON.parse(JSON.stringify(m))); }
  };
  var box = {
    console: console, Promise: Promise, setTimeout: setTimeout,
    clearTimeout: clearTimeout, Date: Date, Math: Math, JSON: JSON,
    parent: fakeParent,
    addEventListener: function (t, fn) {
      (listeners[t] || (listeners[t] = [])).push(fn);
    },
    removeEventListener: function () {},
    postMessage: function () {}
  };
  box.window = box;
  vm.createContext(box);
  vm.runInContext(SRC, box, { filename: 'agent-bridge.js' });

  return {
    B: box.AgentBridge,
    sent: sent,
    parent: fakeParent,
    deliver: function (msg, source) {
      (listeners.message || []).forEach(function (fn) {
        fn({ data: msg, source: source === undefined ? fakeParent : source });
      });
    }
  };
}

function res(id, ok, data, err) {
  return { __agent: 1, type: 'res', id: id, ok: ok, data: data, err: err };
}

var pass = 0, fail = 0;

async function test(name, fn) {
  try {
    await fn();
    pass++;
    console.log('[PASS] ' + name);
  } catch (e) {
    fail++;
    console.log('[FAIL] ' + name + ' → ' + (e && e.message));
  }
}

function settleAll(h, ids, dataFor, okFor, errFor) {
  // 故意逆序投递，验证"按 id 配对，不按到达顺序"
  ids.slice().reverse().forEach(function (id, k) {
    var i = ids.indexOf(id);
    h.deliver(res(id, okFor ? okFor(i) : true,
      dataFor ? dataFor(i) : 'D' + i,
      errFor ? errFor(i) : undefined));
  });
}

(async function main() {
  console.log('=== agent-bridge 协议内核测试 ===');

  await test('1. 三个 op 都能发出，协议字段与 id 唯一', async function () {
    var h = boot();
    var ps = [
      h.B.request('adb.shell', { cmd: 'getprop ro.product.model' }),
      h.B.request('fs.read', { path: '/sdcard/adb_tool/a.txt' }),
      h.B.request('logcat.tail', { n: 20 })
    ];
    assert.strictEqual(h.sent.length, 3);
    h.sent.forEach(function (m) {
      assert.strictEqual(m.__agent, 1);
      assert.strictEqual(m.type, 'req');
      assert.ok(/^r-\d+$/.test(m.id));
      assert.ok(m.op);
      assert.ok(m.args);
    });
    assert.deepStrictEqual(h.sent.map(function (m) { return m.op; }),
      ['adb.shell', 'fs.read', 'logcat.tail']);
    assert.strictEqual(new Set(h.sent.map(function (m) { return m.id; })).size, 3);
    assert.deepStrictEqual(h.sent[2].args, { n: 20 });
    settleAll(h, h.sent.map(function (m) { return m.id; }));
    await Promise.all(ps);
  });

  await test('2. 乱序：先回 r2 再回 r1，结果不错位', async function () {
    var h = boot();
    var p1 = h.B.request('adb.shell', { cmd: 'one' });
    var p2 = h.B.request('adb.shell', { cmd: 'two' });
    var id1 = h.sent[0].id, id2 = h.sent[1].id;
    h.deliver(res(id2, true, 'RESULT-TWO'));
    h.deliver(res(id1, true, 'RESULT-ONE'));
    assert.strictEqual((await p1).data, 'RESULT-ONE');
    assert.strictEqual((await p2).data, 'RESULT-TWO');
    assert.strictEqual(h.B.stats().pending, 0);
  });

  await test('3. 并发：5 个同时发，乱序回包全部归位', async function () {
    var h = boot();
    var ps = [], ids = [];
    for (var i = 1; i <= 5; i++) {
      ps.push(h.B.request('logcat.tail', { n: i }));
      ids.push(h.sent[i - 1].id);
    }
    assert.strictEqual(new Set(ids).size, 5);
    // 逆序回包，且每个回包带自己的序号
    ids.slice().reverse().forEach(function (id) {
      var i = ids.indexOf(id);
      h.deliver(res(id, true, 'lines:' + (i + 1)));
    });
    var out = await Promise.all(ps);
    for (var j = 0; j < 5; j++) assert.strictEqual(out[j].data, 'lines:' + (j + 1));
    assert.strictEqual(h.B.stats().pending, 0);
    assert.strictEqual(h.B.stats().ok, 5);
  });

  await test('4. 超时：桩永不回包 → 30s 默认可覆盖，到点 reject 且不卡死', async function () {
    var h = boot();
    assert.strictEqual(h.B.DEFAULT_TIMEOUT, 30000);
    var p = h.B.request('adb.shell', { cmd: 'never' }, { timeoutMs: 40 });
    var settled = false;
    p.then(function () { settled = true; }, function () { settled = true; });
    await assert.rejects(p, function (e) {
      return e.code === 'timeout' && /超时/.test(e.message);
    });
    assert.strictEqual(settled, true);
    assert.strictEqual(h.B.stats().timeout, 1);
    assert.strictEqual(h.B.stats().pending, 0);
    // 超时后迟到的回包必须被当成孤儿包，不能复活已完成的 Promise
    h.deliver(res(h.sent[0].id, true, 'LATE'));
    assert.strictEqual(h.B.stats().orphan, 1);
    assert.strictEqual(h.B.stats().ok, 0);
  });

  await test('5. 异常：C# 返回 ok:false → reject 且保留 err', async function () {
    var h = boot();
    var p = h.B.request('fs.read', { path: '/sdcard/adb_tool/secret.txt' });
    h.deliver(res(h.sent[0].id, false, null, 'ACCESS_DENIED: path blocked'));
    await assert.rejects(p, function (e) {
      return e.code === 'remote' && e.err === 'ACCESS_DENIED: path blocked';
    });
    assert.strictEqual(h.B.stats().fail, 1);
  });

  await test('6. 混合并发：5 个里 3 成功 2 失败，互不串包', async function () {
    var h = boot();
    var ps = [], ids = [];
    for (var i = 0; i < 5; i++) {
      ps.push(h.B.request('adb.shell', { cmd: 'c' + i }));
      ids.push(h.sent[i].id);
    }
    ids.slice().reverse().forEach(function (id) {
      var i = ids.indexOf(id);
      h.deliver(res(id, i !== 1 && i !== 3, 'D' + i, i === 1 ? 'E1' : 'E3'));
    });
    var out = await Promise.all(ps.map(function (p) {
      return p.then(function (v) { return { ok: true, v: v }; },
                   function (e) { return { ok: false, e: e }; });
    }));
    for (var j = 0; j < 5; j++) {
      if (j === 1 || j === 3) {
        assert.strictEqual(out[j].ok, false);
        assert.ok(/^E[13]$/.test(out[j].e.err));
      } else {
        assert.strictEqual(out[j].ok, true);
        assert.strictEqual(out[j].v.data, 'D' + j);
      }
    }
  });

  await test('7. 重复回包：同一 id 回两次只结算一次', async function () {
    var h = boot();
    var p = h.B.request('adb.shell', { cmd: 'once' });
    var m = res(h.sent[0].id, true, 'ONLY-ONCE');
    h.deliver(m);
    h.deliver(m);
    var r = await p;
    assert.strictEqual(r.data, 'ONLY-ONCE');
    assert.strictEqual(h.B.stats().duplicate, 1);
    assert.strictEqual(h.B.stats().ok, 1);
  });

  await test('8. 未知 id（孤儿包）不影响任何 pending', async function () {
    var h = boot();
    var p = h.B.request('adb.shell', { cmd: 'real' });
    h.deliver(res('r-9999', false, null, 'BOGUS'));
    assert.strictEqual(h.B.stats().orphan, 1);
    assert.strictEqual(h.B._pendingIds().length, 1);
    h.deliver(res(h.sent[0].id, true, 'REAL'));
    assert.strictEqual((await p).data, 'REAL');
  });

  await test('9. 来源校验：嵌入态拒绝非父页消息', async function () {
    var h = boot();
    var p = h.B.request('adb.shell', { cmd: 'source' });
    h.deliver(res(h.sent[0].id, true, 'FAKE'), {});
    assert.strictEqual(h.B._pendingIds().length, 1);
    h.deliver(res(h.sent[0].id, true, 'REAL'));
    assert.strictEqual((await p).data, 'REAL');
  });

  await test('10. 只开三个 op；fs.read 白名单与目录穿越在发送前拒绝', async function () {
    var h = boot();
    var n = h.sent.length;
    await assert.rejects(h.B.request('agent.run', {}), function (e) {
      return e.code === 'unsupported_op';
    });
    await assert.rejects(h.B.request('fs.read', { path: '../../etc/passwd' }), function (e) {
      return e.code === 'invalid_arg';
    });
    await assert.rejects(h.B.request('fs.read', { path: 'C:\\Windows\\win.ini' }), function (e) {
      return e.code === 'invalid_arg';
    });
    await assert.rejects(h.B.request('logcat.tail', { n: 2000 }), function (e) {
      return e.code === 'invalid_arg';
    });
    assert.strictEqual(h.sent.length, n, '非法请求不应占用请求 id 或发给父页');
    assert.strictEqual(h.B.ops.slice().sort().join(','),
      'adb.shell,fs.read,logcat.tail');
  });

  await test('11. 主题与 ready 消息形状正确', async function () {
    var h = boot();
    var got = null;
    h.B.on('theme', function (m) { got = m; });
    h.deliver({ __agent: 1, type: 'theme', theme: 'light', accent: '#B28F98' });
    assert.strictEqual(got.theme, 'light');
    assert.strictEqual(got.accent, '#B28F98');
    h.B.postReady();
    assert.deepStrictEqual(h.sent[h.sent.length - 1], { __agent: 1, type: 'ready' });
  });

  console.log('\n总计 %d/%d 通过', pass, pass + fail);
  if (fail) process.exitCode = 1;
})();
