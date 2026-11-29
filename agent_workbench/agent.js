/* ============================================================================
   Agent 工作台 · 页面逻辑（阶段二：经通信桥调用真实 op）

   【阶段一留下的 4 个假任务仍是视觉样例】
     新发送的任务一律走 agent-bridge.js：
       agent → 父页 → C# → 父页 → agent
     iframe 里没有 chrome.webview，所以本页从不直接碰宿主对象。

   【桥负责】请求 id 配对、30s 超时、乱序/并发、ok:false 异常
   【本页负责】把 op 参数收集好、把回包画到步骤卡上
   ============================================================================ */

(function () {
  'use strict';

  var root = document.documentElement;

  /* ------------------------------------------------------------------
     假数据：四种状态各一个任务
     ------------------------------------------------------------------ */
  var TASKS = [
    {
      id: 't1', name: '空任务（刚创建）', state: 'idle', time: '—',
      steps: []
    },
    {
      id: 't2', name: '单步：查设备型号', state: 'done', time: '12s',
      steps: [
        { name: '读取设备型号', tool: 'adb.shell', st: 'done',
          args: 'getprop ro.product.model',
          out: 'GAC-A18-T75' }
      ]
    },
    {
      id: 't3', name: '多步：导出崩溃日志并分析', state: 'run', time: '进行中',
      steps: [
        { name: '确认设备在线', tool: 'adb.shell', st: 'done',
          args: 'adb devices',
          out: 'emulator-5554\tdevice' },
        { name: '拉取 crash 日志', tool: 'adb.logcat', st: 'done',
          args: 'logcat -b crash -d -t 200',
          out: '--------- beginning of crash\n' +
               'E/AndroidRuntime( 4821): FATAL EXCEPTION: main\n' +
               'E/AndroidRuntime( 4821): Process: space.syncore.cockpit.map\n' +
               'E/AndroidRuntime( 4821): java.lang.NullPointerException: ' +
               'Attempt to invoke virtual method on a null object reference' },
        { name: '定位异常类', tool: 'local.model', st: 'run',
          args: '分析 3 条堆栈', out: '正在分析…' },
        { name: '生成结论', tool: 'local.model', st: 'wait',
          args: '—', out: '' }
      ]
    },
    {
      id: 't4', name: '失败：安装 APK 被拒', state: 'fail', time: '8s',
      steps: [
        { name: '推送 APK', tool: 'adb.push', st: 'done',
          args: 'push app-debug.apk /data/local/tmp/',
          out: 'app-debug.apk: 1 file pushed, 12.4 MB/s (8.2 MB in 0.66s)' },
        { name: '安装', tool: 'adb.shell', st: 'fail',
          args: 'pm install -r /data/local/tmp/app-debug.apk',
          out: 'Failure [INSTALL_FAILED_VERSION_DOWNGRADE: ' +
               'Downgrade detected: Update version code 120 is older than current 130]' }
      ]
    }
  ];

  /* 一张超长输出，专门用来压测布局（200 行命令结果） */
  var LONG_OUT = (function () {
    var a = [];
    for (var i = 0; i < 200; i++) {
      a.push('/system/priv-app/Component' + i + '.apk');
    }
    return a.join('\n');
  })();

  var cur = null;     // 当前任务
  var curStep = -1;   // 当前步骤
  var curOp = 'adb.shell';

  /* 三个 op 的输入提示 —— 只提示，真正校验在 agent-bridge.js 里 */
  var OP_HINT = {
    'adb.shell': '输入 adb 命令，如 getprop ro.product.model',
    'fs.read': '输入白名单内路径，如 /sdcard/adb_tool/log.txt',
    'logcat.tail': '输入行数 1..1000，留空默认 100'
  };

  /* ------------------------------------------------------------------
     渲染
     ------------------------------------------------------------------ */
  function esc(s) {
    return String(s == null ? '' : s)
      .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
  }

  function renderTasks() {
    var box = document.getElementById('aw-tasks');
    box.innerHTML = TASKS.map(function (t) {
      var cls = 'aw-task' + (cur && cur.id === t.id ? ' sel' : '');
      return '<button class="' + cls + '" data-id="' + t.id + '">' +
               '<span class="aw-task-name">' + esc(t.name) + '</span>' +
               '<span class="aw-task-meta">' + esc(t.state) + ' · ' + esc(t.time) + '</span>' +
             '</button>';
    }).join('');
  }

  var STATE_TXT = { idle: '空闲', run: '进行中', done: '已完成', fail: '失败' };

  function renderMain() {
    var title = document.getElementById('aw-title');
    var state = document.getElementById('aw-state');
    var tl = document.getElementById('aw-timeline');

    if (!cur) {
      title.textContent = '选择一个任务';
      state.textContent = '空闲';
      state.setAttribute('data-state', 'idle');
      tl.innerHTML = '<div class="aw-detail-empty">左侧还没有任务</div>';
      return;
    }

    title.textContent = cur.name;
    state.textContent = STATE_TXT[cur.state] || cur.state;
    state.setAttribute('data-state', cur.state);

    if (!cur.steps.length) {
      tl.innerHTML = '<div class="aw-detail-empty">这个任务还没有执行步骤</div>';
      return;
    }

    var html = '';
    for (var i = 0; i < cur.steps.length; i++) {
      var s = cur.steps[i];
      var open = (i === curStep);
      html += '<div class="aw-step' + (open ? ' open sel' : '') +
                '" data-i="' + i + '" data-st="' + s.st + '">' +
                '<div class="aw-step-head">' +
                  '<span class="aw-dot"></span>' +
                  '<span class="aw-step-name">' + (i + 1) + '. ' + esc(s.name) + '</span>' +
                  '<span class="aw-step-tool">' + esc(s.tool) +
                    (s.ms ? ' · ' + esc(s.ms + 'ms') : '') + '</span>' +
                '</div>' +
                '<div class="aw-step-body">' +
                  '<pre class="aw-out' + (s.st === 'fail' ? ' fail' : '') + '">' +
                    esc(s.st === 'fail' ? s.out : (s.out || '（无输出）')) +
                  '</pre>' +
                '</div>' +
              '</div>';
    }
    tl.innerHTML = html;
  }

  function renderDetail() {
    var box = document.getElementById('aw-detail');
    if (!cur || curStep < 0 || !cur.steps[curStep]) {
      box.innerHTML = '<div class="aw-detail-empty">点左侧任一步骤查看详情</div>';
      return;
    }
    var s = cur.steps[curStep];
    box.innerHTML =
      '<div class="aw-detail-h">步骤详情</div>' +
      kv('名称', s.name) +
      kv('工具', s.tool) +
      kv('状态', s.st) +
      (s.id ? kv('请求ID', s.id) : '') +
      (s.ms ? kv('耗时', s.ms + 'ms') : '') +
      kv('参数', s.args) +
      (s.err ? kv('错误', s.err) : '') +
      '<div class="aw-detail-h" style="margin-top:var(--space-3)">输出</div>' +
      '<pre class="aw-out' + (s.st === 'fail' ? ' fail' : '') + '">' +
        esc(s.out || '（无）') + '</pre>';
  }

  function kv(k, v) {
    return '<div class="aw-kv"><span class="k">' + esc(k) + '</span>' +
           '<span class="v" title="' + esc(v) + '">' + esc(v) + '</span></div>';
  }

  function renderAll() {
    renderTasks();
    renderMain();
    renderDetail();
  }

  /* ------------------------------------------------------------------
     交互
     ------------------------------------------------------------------ */
  function bind() {
    document.getElementById('aw-tasks').addEventListener('click', function (e) {
      var b = e.target.closest('.aw-task');
      if (!b) return;
      var id = b.getAttribute('data-id');
      cur = TASKS.filter(function (t) { return t.id === id; })[0] || null;
      curStep = -1;
      renderAll();
    });

    document.getElementById('aw-timeline').addEventListener('click', function (e) {
      var step = e.target.closest('.aw-step');
      if (!step) return;
      var i = parseInt(step.getAttribute('data-i'), 10);
      curStep = (curStep === i) ? -1 : i;   // 再点一次收起
      renderAll();
    });

    // op 选择：阶段二只放行三个，其余由桥拒绝
    document.getElementById('aw-ops').addEventListener('click', function (e) {
      var b = e.target.closest('button[data-op]');
      if (!b) return;
      curOp = b.getAttribute('data-op');
      var all = this.querySelectorAll('button[data-op]');
      for (var i = 0; i < all.length; i++)
        all[i].classList.toggle('on', all[i] === b);
      var input = document.getElementById('aw-input');
      input.placeholder = OP_HINT[curOp] || '';
    });

    // 输入框自动增高（最多 120px）
    var input = document.getElementById('aw-input');
    input.addEventListener('input', function () {
      input.style.height = 'auto';
      input.style.height = Math.min(input.scrollHeight, 120) + 'px';
    });

    // Enter 发送 / Shift+Enter 换行（阶段一只是占位）
    input.addEventListener('keydown', function (e) {
      if (e.key === 'Enter' && !e.shiftKey) {
        e.preventDefault();
        send();
      }
    });
    document.getElementById('aw-send').addEventListener('click', send);

    document.getElementById('aw-new').addEventListener('click', function () {
      var n = TASKS.filter(function (t) { return t.id.indexOf('new') === 0; }).length + 1;
      TASKS.unshift({
        id: 'new' + n, name: '新任务 ' + n, state: 'idle', time: '—', steps: []
      });
      renderAll();
    });
  }

  /* 任务状态由步骤推导：有 run 就 run，其次 fail，全完成才 done */
  function refreshTaskState(t) {
    var hasRun = false, hasFail = false;
    for (var i = 0; i < t.steps.length; i++) {
      if (t.steps[i].st === 'run') hasRun = true;
      if (t.steps[i].st === 'fail') hasFail = true;
    }
    t.state = hasRun ? 'run' : (hasFail ? 'fail' : 'done');
    t.time = t.state === 'run' ? '进行中' : t.time;
  }

  function fmtData(d) {
    if (d === null || d === undefined) return '（回包无 data）';
    return typeof d === 'string' ? d : JSON.stringify(d, null, 2);
  }

  function send() {
    var input = document.getElementById('aw-input');
    var txt = input.value.trim();
    if (!txt && curOp !== 'logcat.tail') return;

    var args;
    if (curOp === 'adb.shell') args = { cmd: txt };
    else if (curOp === 'fs.read') args = { path: txt };
    else args = { n: txt === '' ? 100 : txt };

    if (!cur) {
      cur = { id: 'new-ad', name: (txt || curOp).slice(0, 20), state: 'run',
              time: '进行中', steps: [] };
      TASKS.unshift(cur);
    }

    var step = {
      name: curOp + ' · ' + (txt || '默认 100 行'),
      tool: curOp, st: 'run',
      args: JSON.stringify(args),
      out: '请求已发出，等待回包…',
      id: '', ms: 0, err: ''
    };
    cur.steps.push(step);
    curStep = cur.steps.length - 1;
    cur.state = 'run'; cur.time = '进行中';
    input.value = '';
    input.style.height = 'auto';
    renderAll();

    /* 唯一出口：桥。超时/乱序/并发/ok:false 全部由桥归一成 resolve/reject。 */
    window.AgentBridge.request(curOp, args).then(function (res) {
      step.id = res.id;
      step.ms = res.ms;
      step.st = 'done';
      step.out = fmtData(res.data);
      refreshTaskState(cur);
      renderAll();
    }).catch(function (err) {
      step.id = err.id || step.id;
      step.st = 'fail';
      step.err = err.message;                       // 明确展示 err
      step.out = (err.code === 'timeout' ? '请求超时：' : '执行失败：') + err.message;
      cur.state = 'fail'; cur.time = '失败';
      renderAll();
    });
  }

  /* ------------------------------------------------------------------
     主题同步（父页推送）
     为什么需要：iframe 里的 CSS 变量**不继承**父页，
     必须由父页把算好的值推过来。父页调 applyAccent / 切主题 / 调字号时都会推。
     ------------------------------------------------------------------ */
  function applyTheme(m) {
    if (m.theme) root.setAttribute('data-theme', m.theme);
    if (m.fsize) root.setAttribute('data-fsize', m.fsize);
    if (m.accent) root.style.setProperty('--accent', m.accent);
    if (m.accentSoft) root.style.setProperty('--accent-soft', m.accentSoft);
    if (m.onAccent) root.style.setProperty('--on-accent', m.onAccent);
  }

  /* 消息入口统一在 agent-bridge.js：它校验 __agent 与消息来源，
     这里只订阅拆好的事件，避免两处各自监听 message 造成重复处理。 */
  window.AgentBridge.on('theme', applyTheme);

  function renderBridgeState(s) {
    var el = document.getElementById('aw-bridge');
    if (!el) return;
    el.textContent = '桥 · ' + (s.pending ? s.pending + ' 待回包' : '待命');
    el.setAttribute('data-state', s.pending ? 'run' : 'idle');
    el.title = '已发 ' + s.sent + ' / 成功 ' + s.ok + ' / 失败 ' + s.fail +
               ' / 超时 ' + s.timeout + ' / 孤儿 ' + s.orphan;
  }
  window.AgentBridge.on('state', renderBridgeState);
  renderBridgeState(window.AgentBridge.stats());

  /* 告诉父页"我准备好了"，父页收到后立刻推一次主题 */
  function announceReady() {
    window.AgentBridge.postReady();
  }

  /* ------------------------------------------------------------------
     启动
     ------------------------------------------------------------------ */
  bind();
  cur = TASKS[0];
  renderAll();
  announceReady();

  // 独立调试用：把超长输出挂到 window，方便手动塞进步骤里压测
  window.__awLongOut = LONG_OUT;

})();
