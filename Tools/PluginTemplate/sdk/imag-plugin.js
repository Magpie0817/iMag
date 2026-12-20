/* iMag 插件 SDK：window.imag
   宿主在页面加载前自动注入；与 app 通信只走这里提供的桥接接口。
   本地浏览器预览时没有 chrome.webview，调用会 reject，但 imag.ui.* 仍可用。 */
(function () {
  'use strict';
  if (window.imag) return;

  var seq = 0;
  var pending = {};
  var deviceFns = [];
  var eventFns = [];

  function hasBridge() {
    return !!(window.chrome && window.chrome.webview && typeof window.chrome.webview.postMessage === 'function');
  }

  function handleMessage(msg) {
    if (typeof msg === 'string') {
      try { msg = JSON.parse(msg); } catch (e) { return; }
    }
    if (!msg || typeof msg !== 'object') return;
    if (msg.type === 'response') {
      var p = pending[msg.id];
      if (!p) return;
      delete pending[msg.id];
      if (msg.ok) p.resolve(msg.result);
      else p.reject(new Error(msg.error || '调用失败'));
    } else if (msg.type === 'event' && msg.name === 'device') {
      deviceFns.slice().forEach(function (fn) { try { fn(msg.data); } catch (e) {} });
    } else if (msg.type === 'event') {
      eventFns.slice().forEach(function (fn) { try { fn({ type: msg.name, data: msg.data }); } catch (e) {} });
    }
  }

  if (hasBridge()) {
    window.chrome.webview.addEventListener('message', function (ev) {
      handleMessage(ev.data);
    });
  }

  function call(method, params, timeoutMs) {
    return new Promise(function (resolve, reject) {
      if (!hasBridge()) { reject(new Error('当前不在 iMag 插件环境中')); return; }
      var id = 'c' + (++seq);
      pending[id] = { resolve: resolve, reject: reject };
      try {
        window.chrome.webview.postMessage({ type: 'call', id: id, method: method, params: params || {} });
      } catch (e) {
        delete pending[id];
        reject(new Error('发送失败: ' + e.message));
        return;
      }
      setTimeout(function () {
        if (pending[id]) {
          delete pending[id];
          reject(new Error('调用超时：' + method));
        }
      }, timeoutMs || 30000);
    });
  }

  /* ---------- 标准控件助手（生成带 imag- 类名的 DOM，自动符合 app 设计规范） ---------- */
  function el(tag, cls, text) {
    var n = document.createElement(tag);
    if (cls) n.className = cls;
    if (text !== undefined && text !== null) n.textContent = String(text);
    return n;
  }
  function mount(target, node) {
    var host = typeof target === 'string' ? document.querySelector(target) : target;
    if (host) host.appendChild(node);
    return node;
  }
  function kindClass(kind) {
    if (!kind) return '';
    return ' is-' + kind;
  }

  var ui = {
    el: el,
    mount: mount,
    /* imag.ui.button('#box', { label:'开始', kind:'primary', small:true, onClick: fn }) */
    button: function (target, opts) {
      opts = opts || {};
      var b = el('button', 'imag-btn' + kindClass(opts.kind) + (opts.small ? ' is-small' : ''), opts.label || '按钮');
      b.type = 'button';
      if (opts.title) b.title = opts.title;
      if (opts.disabled) b.disabled = true;
      if (typeof opts.onClick === 'function') b.addEventListener('click', opts.onClick);
      return mount(target, b);
    },
    /* imag.ui.card('#box', '标题') 返回卡片元素，继续 append 内容 */
    card: function (target, title, opts) {
      opts = opts || {};
      var c = el('div', 'imag-card' + (opts.flat ? ' is-flat' : ''));
      if (title) c.appendChild(el('div', 'imag-section', title));
      if (target) mount(target, c);
      return c;
    },
    /* imag.ui.info('#box', { '设备型号': 'iPhone 5s', 'iOS 版本': '12.5.7' }) 或 [[k,v],...] */
    info: function (target, rows, opts) {
      opts = opts || {};
      var dl = el('dl', 'imag-info');
      var list = Array.isArray(rows) ? rows : Object.keys(rows || {}).map(function (k) { return [k, rows[k]]; });
      list.forEach(function (r) {
        var row = el('div');
        row.appendChild(el('dt', '', r[0]));
        var dd = el('dd', '', r[1] === undefined || r[1] === null || r[1] === '' ? '—' : r[1]);
        row.appendChild(dd);
        dl.appendChild(row);
      });
      if (opts.into || target) mount(target, dl);
      return dl;
    },
    /* imag.ui.image('#box', 'assets/shot.png', { alt:'截图', width: 320 }) */
    image: function (target, src, opts) {
      opts = opts || {};
      var s = String(src || '');
      if (/^(https?:)?\/\//i.test(s)) throw new Error('插件图片只允许使用插件包内的相对路径');
      var img = el('img', 'imag-img');
      img.src = s;
      img.alt = opts.alt || '';
      if (opts.width) img.style.width = opts.width + 'px';
      if (opts.height) img.style.height = opts.height + 'px';
      return mount(target, img);
    },
    /* var log = imag.ui.log('#box', { title: '输出' }); log.append('12:00 ok'); log.clear(); */
    log: function (target, opts) {
      opts = opts || {};
      var wrap = el('div', 'imag-card is-flat');
      if (opts.title) wrap.appendChild(el('div', 'imag-section', opts.title));
      var pre = el('pre', 'imag-log');
      wrap.appendChild(pre);
      if (target) mount(target, wrap);
      return {
        element: pre,
        container: wrap,
        append: function (text) {
          pre.textContent += (pre.textContent && !/\n$/.test(pre.textContent) ? '\n' : '') + String(text);
          pre.scrollTop = pre.scrollHeight;
        },
        set: function (text) { pre.textContent = String(text); },
        clear: function () { pre.textContent = ''; }
      };
    },
    banner: function (target, text, kind) {
      return mount(target, el('div', 'imag-banner' + kindClass(kind || 'info'), text));
    },
    badge: function (target, text, kind) {
      return mount(target, el('span', 'imag-badge' + kindClass(kind), text));
    },
    progress: function (target, opts) {
      opts = opts || {};
      var bar = el('div', 'imag-progress' + (opts.indeterminate ? ' is-indeterminate' : ''));
      var fill = el('i');
      bar.appendChild(fill);
      if (target) mount(target, bar);
      return {
        element: bar,
        set: function (pct) {
          bar.classList.remove('is-indeterminate');
          fill.style.width = Math.max(0, Math.min(100, Number(pct) || 0)) + '%';
        },
        busy: function () { bar.classList.add('is-indeterminate'); }
      };
    },
    spinner: function (target) {
      return mount(target, el('span', 'imag-spinner'));
    },
    empty: function (target, text) {
      return mount(target, el('div', 'imag-empty', text || '暂无内容'));
    },
    field: function (target, label, control) {
      var f = el('div', 'imag-field');
      if (label) f.appendChild(el('label', '', label));
      if (control) f.appendChild(control);
      if (target) mount(target, f);
      return f;
    },
    input: function (opts) {
      opts = opts || {};
      var i = el('input', 'imag-input');
      i.type = opts.type || 'text';
      if (opts.placeholder) i.placeholder = opts.placeholder;
      if (opts.value !== undefined) i.value = opts.value;
      return i;
    },
    select: function (options, opts) {
      opts = opts || {};
      var s = el('select', 'imag-select');
      (options || []).forEach(function (o) {
        var opt = el('option', '', o.label !== undefined ? o.label : o);
        opt.value = o.value !== undefined ? o.value : o;
        s.appendChild(opt);
      });
      if (opts.value !== undefined) s.value = opts.value;
      return s;
    },
    toast: function (text, ms) {
      var t = document.querySelector('.imag-toast');
      if (!t) { t = el('div', 'imag-toast'); document.body.appendChild(t); }
      t.textContent = String(text);
      t.classList.add('is-show');
      clearTimeout(t._timer);
      t._timer = setTimeout(function () { t.classList.remove('is-show'); }, ms || 1800);
    }
  };

  window.imag = {
    version: 1,
    /* 当前上下文：{ app:{version}, plugin:{id,name,version,dir,dataDir}, device:{...}|null } */
    getContext: function () { return call('getContext', {}, 10000); },
    /* 运行 manifest.actions 里声明的动作；args 可为字符串数组或 {key: value} */
    run: function (actionId, args) { return call('run', { actionId: actionId, args: args || [] }, 600000); },
    /* 设备变化时回调（选择切换 / 插拔 / 信息刷新）；首个参数为新的 device 快照或 null */
    onDeviceChange: function (fn) {
      if (typeof fn === 'function' && deviceFns.indexOf(fn) < 0) deviceFns.push(fn);
    },
    /* 宿主事件：目前只有 'device' 等 */
    on: function (name, fn) {
      if (name === 'device' && typeof fn === 'function' && deviceFns.indexOf(fn) < 0) deviceFns.push(fn);
      else if (typeof fn === 'function') eventFns.push(fn);
    },
    ui: ui
  };
})();
