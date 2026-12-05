(function () {
  var LOG = [];
  var STOP = false;
  var RUNNING = false;
  function log(s) { LOG.push(String(s)); }
  function root() { var el = document.querySelector('#app'); return el && el.__vue__; }
  function walkFind(pred) {
    var f = null;
    (function w(v, d) {
      if (!v || d > 18) return;
      try { if (!f && pred(v)) f = v; } catch (e) {}
      var kids = v.$children || [];
      for (var i = 0; i < kids.length; i++) w(kids[i], d + 1);
    })(root(), 0);
    return f;
  }
  function parentVm() { return walkFind(function (v) { return v.$options && v.$options.name === 'word' && v.tabList; }); }
  function wordVm() { return walkFind(function (v) { return v.$options && v.$options.name === 'Word' && v.allDataList; }); }
  function sleep(ms) { return new Promise(function (r) { setTimeout(r, ms); }); }
  async function waitUntil(fn, ms) {
    var t0 = Date.now();
    while (Date.now() - t0 < ms) { if (STOP) return null; var v = fn(); if (v) return v; await sleep(200); }
    return null;
  }
  function hashQuery() {
    var q = {}, s = location.hash.split('?')[1] || '';
    s.split('&').forEach(function (p) { if (!p) return; var kv = p.split('='); q[kv[0]] = decodeURIComponent(kv[1] || ''); });
    return q;
  }
  function norm(s) { return String(s == null ? '' : s).trim().toLowerCase(); }
  function barText() {
    var m = /\u5df2\u9009\u4e2d\s*\d+\s*\u8bcd/.exec(document.body.innerText || '');
    return m ? m[0].replace(/\s+/g, ' ') : '';
  }
  function unitLabel(name) { return String(name || '').split('|')[0]; }

  var ROW_LABELS = ['\u9009\u62e9\u6a21\u5f0f', '\u9ed8\u8ba4\u53d1\u97f3', '\u64ad\u653e\u987a\u5e8f', '\u64ad\u653e\u6b21\u6570', '\u6574\u4f53\u5faa\u73af\u64ad\u653e', '\u8ddf\u8bfb\u65f6\u957f'];
  function radioRows(dlg) {
    return Array.prototype.slice.call(dlg.querySelectorAll('div')).filter(function (d) {
      if (!d.querySelectorAll('.el-radio').length) return false;
      var t = (d.innerText || '').replace(/\s+/g, ' ').trim();
      for (var i = 0; i < ROW_LABELS.length; i++) if (t.indexOf(ROW_LABELS[i]) === 0) return true;
      return false;
    });
  }
  function setRadio(dlg, label, text) {
    var rows = radioRows(dlg);
    for (var i = 0; i < rows.length; i++) {
      var t = rows[i].innerText.replace(/\s+/g, ' ').trim();
      if (t.indexOf(label) === 0) {
        var rs = Array.prototype.slice.call(rows[i].querySelectorAll('.el-radio'));
        for (var j = 0; j < rs.length; j++) {
          if (rs[j].innerText.trim() === text) { rs[j].click(); return true; }
        }
      }
    }
    return false;
  }
  function checkedTexts(dlg) {
    var out = {};
    var rows = radioRows(dlg);
    rows.forEach(function (r) {
      var head = (r.innerText.replace(/\s+/g, ' ').split(/[:\uff1a]/)[0] || '').trim();
      var rs = Array.prototype.slice.call(r.querySelectorAll('.el-radio'));
      for (var i = 0; i < rs.length; i++) {
        var inp = rs[i].querySelector('.el-radio__input');
        if (inp && inp.className.indexOf('is-checked') >= 0) out[head] = rs[i].innerText.trim();
      }
    });
    return out;
  }

  function loginBtn() {
    var btns = Array.prototype.slice.call(document.querySelectorAll('a.login-Btn'));
    for (var i = 0; i < btns.length; i++) {
      var r = btns[i].getBoundingClientRect();
      if (r.width > 2 && r.height > 2 && r.top > 0) return btns[i];
    }
    return null;
  }
  async function doLogin() {
    var btn = loginBtn();
    if (!btn) return 'NO_BUTTON';
    var ins = Array.prototype.slice.call(document.querySelectorAll('input')).filter(function (e) { return e.offsetParent !== null; });
    var phone = null, pwd = null;
    for (var i = 0; i < ins.length; i++) {
      var ph = ins[i].placeholder || '';
      if (!phone && ph.indexOf('\u624b\u673a\u53f7') >= 0) phone = ins[i];
      if (!pwd && ph.indexOf('\u5BC6\u7801') >= 0) pwd = ins[i];
    }
    if (!phone || !pwd) return 'NO_FORM';
    if (!phone.value || !pwd.value) return 'EMPTY_FIELDS';
    btn.click();
    var ok = await waitUntil(function () { return !loginBtn(); }, 20000);
    return ok ? 'OK' : 'FAILED';
  }

  async function openVictor() {
    if (location.hash.indexOf('/victor') < 0) { location.hash = '#/victor?index=0'; }
    return await waitUntil(parentVm, 25000);
  }

  // 学校统一用的书；找不到同名书时退回书单第一本，避免直接失败。
  var BOOK_NAME = '\u65b0\u9ad8\u4e2d\u82f1\u8bed\u8bcd\u6c47';
  // sortList 是“当前这本书”的分类；切书后旧分类 id 不能继续用。
  var sortBookId = 0;
  var sortDirty = false;
  function findWeiciChild(tabList) {
    var hit = null;
    for (var i = 0; i < (tabList || []).length; i++) {
      var kids = tabList[i].children || [];
      for (var j = 0; j < kids.length; j++) {
        var n = String(kids[j].group_name || '').replace(/\s+/g, '');
        if (!n) continue;
        if (n === '\u7ef4\u8bcd') return { index: i, child: kids[j], exact: true };
        if (!hit && n.indexOf('\u7ef4\u8bcd') === 0) hit = { index: i, child: kids[j], exact: false };
      }
    }
    return hit;
  }
  function routeQuery(ctx, unitId, sortId) {
    var q = { productId: ctx.productId, activeBook: ctx.bookId, activeUnit: unitId, activeContent: ctx.contentId, activeContentType: ctx.ctype };
    // 分类也走路由参数：不带 activeSort 时页面会回到第一个分类，跨分类选词就会点到别的单元。
    if (sortId) q.activeSort = sortId;
    return q;
  }
  async function goUnit(p, ctx, unitId, sortId) {
    // 优先走 Vue Router：hash 直改有时不会触发当前组件重新取词。
    if (p && p.$router && p.$router.push) {
      try {
        var res = p.$router.push({ path: '/victor/weici/word', query: routeQuery(ctx, unitId, sortId) });
        if (res && res.then) await res;
        return 'router';
      } catch (e) { log('router.push 失败，改用 hash: ' + e); }
    }
    location.hash = unitHash(ctx, unitId, sortId);
    return 'hash';
  }
  function categoryId(c) { return +(c && (c.catalog_id || c.id)) || 0; }
  function categoryName(c) { return String((c && (c.catalog_name || c.name || c.group_name)) || '').trim(); }
  function unitOf(u) { return { id: u.catalog_id || u.id, name: unitLabel(u.catalog_name || u.name) }; }
  async function loadCategories(p, bookId) {
    if (!p) return [];
    var book = +bookId || 0;
    // sortList 属于哪本书要记住：切书后旧分类的 unitList 全是空的，拿旧 id 扫会一个词都读不到。
    if ((sortDirty || !(p.sortList || []).length) && p.isShowSort && typeof p.getSortList === 'function') {
      try {
        await p.getSortList();
        sortBookId = book;
        sortDirty = false;
      } catch (e) { log('读取分类失败: ' + e); }
    }
    if (!(p.sortList || []).length) return [];
    if (sortBookId && book && sortBookId !== book) {
      log('分类缓存属于另一本书（' + sortBookId + ' != ' + book + '），本次只扫当前分类');
      return [];
    }
    if (!sortBookId) sortBookId = book;
    var out = [];
    (p.sortList || []).forEach(function (c) {
      var id = categoryId(c);
      if (id) out.push({ id: id, name: categoryName(c) || ('分类 ' + id) });
    });
    return out;
  }
  // 只把页面切到某个分类并重新取单元；返回 false 表示这个分类读失败。
  function categoryApiMissing(p) {
    var e = new Error('这个维词版本没有 getUnitList，无法切换分类');
    e.code = 'CATEGORY_API_MISSING';
    return e;
  }
  async function selectCategory(p, sortId) {
    if (!sortId || String(p.activeSort) === String(sortId)) {
      if (!(p.unitList || []).length) {
        if (typeof p.getUnitList !== 'function') throw categoryApiMissing(p);
        try { await p.getUnitList(); } catch (e) { log('读取当前分类单元失败: ' + e); return false; }
      }
      return true;
    }
    // 页面自己的 sortChange 会同步刷新单元、内容和路由；只改 activeSort 会留下上一分类的内容列表。
    if (typeof p.sortChange !== 'function' && typeof p.getUnitList !== 'function') throw categoryApiMissing(p);
    try {
      if (typeof p.sortChange === 'function') await p.sortChange({ value: sortId });
      else { p.activeSort = sortId; await p.getUnitList(); }
    } catch (e) { log('切换到分类 ' + sortId + ' 失败: ' + e); return false; }
    if (typeof p.getUnitList === 'function' && !(p.unitList || []).length) {
      try { await p.getUnitList(); } catch (e) { log('切换后读取分类单元失败: ' + e); return false; }
    }
    return String(p.activeSort) === String(sortId);
  }
  async function ensureWeici(p) {
    // 不管当前停在首页、词汇大纲还是别的书，都切到「维克多产品 → 词汇 → 维词」。
    var tl = p.tabList || [];
    if (!tl.length) return { ok: false, code: 'NO_WEICI_MENU', menu: [] };
    var hit = findWeiciChild(tl);
    if (!hit) return { ok: false, code: 'NO_WEICI_MENU', menu: tl.map(function (t) { return t.group_name; }) };
    var pid = +(String(hit.child.group_id).replace(/\D/g, '') || 0) || 1;
    p.currentPosition = hit.index;
    p.activeItemId = hit.child.group_id;
    p.activeItemName = hit.child.group_name;
    try {
      if (p.getQueryType) await p.getQueryType();
      if (typeof p.getBookList !== 'function') return { ok: false, code: 'BOOK_LIST_FAILED' };
      await p.getBookList();
      if (STOP) return { ok: false, code: 'STOPPED' };
    } catch (e) {
      log('读取书籍列表失败: ' + e);
      return { ok: false, code: 'BOOK_LIST_FAILED' };
    }
    var books = p.bookList || [];
    if (!books.length) return { ok: false, code: 'NO_BOOK', pid: pid, menu: hit.child.group_name };
    var book = null;
    for (var i = 0; i < books.length; i++) {
      var bn = String(books[i].product_name || '').replace(/\s+/g, '');
      if (bn.indexOf(BOOK_NAME) >= 0) { book = books[i]; break; }
    }
    if (!book) book = books[0];
    log('已定位书籍: ' + book.product_name + ' (id=' + book.product_id + ')');
      if (STOP) return { ok: false, code: 'STOPPED' };

    var q = (p.$route && p.$route.query) || {};
    var cur = +(String(q.productId == null ? '' : q.productId).replace(/\D/g, '')) || 0;
    var alreadyHere = cur === pid && String(p.activeBook) === String(book.product_id) && wordVm();
    var switched = false;
    if (!alreadyHere) {
      switched = true;
      if (typeof p.bookChange !== 'function') return { ok: false, code: 'NO_BOOK_CHANGE', book: book.product_name };
      // 切书会换掉分类与单元，旧 sortList 的 id 不能再用。
      sortDirty = true;
      try {
        await p.bookChange({ value: book.product_id, productReplaceId: book.knowledge_flag });
      } catch (e) {
        log('切换书籍失败: ' + e);
        return { ok: false, code: 'BOOK_CHANGE_FAILED', book: book.product_name };
      }
      if (p.activeBookImgUrl == null) p.activeBookImgUrl = '';
      if (p.eBookFlag == null) p.eBookFlag = false;
      if (p.experienceFlag == null) p.experienceFlag = false;
      // 不能只等 wordVm 的 catalogId：bookChange 返回后 unitList 可能还是上一本书的，
      // 旧首单元恰好已有词，会立刻“满足”等待条件，后面拿到的却是旧书单元表。
      var loaded = await waitUntil(function () {
        if (String(p.activeBook) !== String(book.product_id)) return null;
        var first = (p.unitList || [])[0];
        if (!first) return null;
        var c = wordVm();
        if (!c || String(c.catalogId) !== String(first.catalog_id)) return null;
        return (c.allDataList || []).length ? c : null;
      }, 15000);
      var firstUnit = (p.unitList || [])[0];
      log('跳转维词页: productId=' + pid + ' book=' + book.product_id + ' unit=' + (firstUnit ? firstUnit.catalog_id : '?'));
      if (!loaded) return { ok: false, code: 'UNIT_NOT_LOADED', book: book.product_name, unit: firstUnit ? firstUnit.catalog_name : '' };
    }

    // loadCategories 可能刷新 sortList 并重置 activeSort：units 必须在这之后再取。
    var ctx = readCtx(p);
    // 刚切过书时 hash 里可能还是旧 productId/bookId，以刚选中的为准。
    ctx.productId = pid;
    // 以刚选中的书为准，不读可能还没刷新的 p.activeBook。
    ctx.bookId = +(book.product_id);
    if (switched) { ctx.contentId = 0; ctx.ctype = 1; }
    ctx.categories = await loadCategories(p, ctx.bookId);
    ctx.activeSort = +p.activeSort || 0;
    var units = p.unitList || [];
    if (!units.length) return { ok: false, code: 'NO_UNITS', book: book.product_name };
    ctx.units = units.map(unitOf);
    return {
      ok: true, ctx: ctx, book: book.product_name, bookId: ctx.bookId, pid: pid,
      unit: units[0].catalog_name, categories: ctx.categories.length
    };
  }

  function readCtx(p) {
    var q = hashQuery();
    return {
      productId: q.productId || p.activeItemId,
      bookId: +(q.activeBook || p.activeBook),
      contentId: +(q.activeContent || p.activeContentId || 0),
      ctype: +(q.activeContentType || p.activeContentType || 1)
    };
  }
  function unitHash(ctx, unitId, sortId) {
    return '#/victor/weici/word?productId=' + ctx.productId + '&activeBook=' + ctx.bookId + '&activeUnit=' + unitId +
      '&activeContent=' + ctx.contentId + '&activeContentType=' + ctx.ctype + (sortId ? '&activeSort=' + sortId : '');
  }
  async function openUnit(ctx, unitId, sortId) {
    var prev = wordVm();
    var prevList = prev && prev.allDataList;
    if (prev && String(prev.catalogId) === String(unitId) && prevList && prevList.length) return prev;
    await goUnit(parentVm(), ctx, unitId, sortId);
    return await waitUntil(function () {
      var c = wordVm();
      if (!c || String(c.catalogId) !== String(unitId)) return null;
      if (!c.allDataList || !c.allDataList.length) return null;
      if (prevList && c.allDataList === prevList) return null;
      return c;
    }, 12000);
  }

  async function scanAll(p, ctx, crossCategory, fromN, toN) {
    var cats = (ctx.categories || []).slice();
    // 没有分类数据（或用户关掉跨分类）时，只扫当前分类，行为和旧版一致。
    if (!crossCategory || cats.length <= 1) {
      cats = [{ id: ctx.activeSort || 0, name: '当前分类' }];
    }
    log('bookId=' + ctx.bookId + ' productId=' + ctx.productId + ' contentId=' + ctx.contentId +
      ' categories=' + cats.length + ' cross=' + (!!crossCategory));
    var scan = [], failedCats = 0, wordsSeen = 0, flatIndex = 0;
    var foundFrom = -1, foundTo = -1, done = false;
    for (var c = 0; c < cats.length && !done; c++) {
      if (STOP) return { ok: false, code: 'STOPPED' };
      var cat = cats[c];
      var selected;
      try { selected = await selectCategory(p, cat.id); }
      catch (e) {
        if (e && e.code === 'CATEGORY_API_MISSING') return { ok: false, code: e.code, detail: e.message };
        log('分类 ' + cat.name + ' = 读取失败: ' + e);
        selected = false;
      }
      if (!selected) {
        failedCats++;
        log('分类 ' + cat.name + ' = 读取失败，跳过');
        continue;
      }
      var units = (c === 0 && !cat.id && ctx.units && ctx.units.length)
        ? ctx.units.slice()
        : (p.unitList || []).map(unitOf);
      log('分类 ' + cat.name + '：' + units.length + ' 个单元');
      for (var k = 0; k < units.length && !done; k++) {
        if (STOP) return { ok: false, code: 'STOPPED' };
        var u = units[k];
        var w = await openUnit(ctx, u.id, cat.id);
        if (!w) {
          scan.push({ unitId: u.id, unitName: u.name, sortId: cat.id, sortName: cat.name, words: [] });
          log('unit ' + u.name + ' = 读取失败');
          continue;
        }
        var key = w.idKey || 'word';
        var words = (w.allDataList || []).map(function (x) { return x[key]; });
        scan.push({ unitId: u.id, unitName: u.name, sortId: cat.id, sortName: cat.name, words: words });
        wordsSeen += words.length;
        for (var q = 0; q < words.length; q++) {
          var n = norm(words[q]);
          if (foundFrom < 0 && n === fromN) foundFrom = flatIndex;
          if (foundTo < 0 && n === toN) foundTo = flatIndex;
          flatIndex++;
        }
        log('unit ' + u.name + ' = ' + words.length + ' words (' + (words[0] || '-') + ' .. ' + (words[words.length - 1] || '-') + ')');
        // 首尾词都出现且顺序正常时不必再扫后面的分类：全量扫 85 个单元太慢。
        if (foundFrom >= 0 && foundTo >= foundFrom) done = true;
        await sleep(120);
      }
    }
    if (!wordsSeen && failedCats > 0) {
      return { ok: false, code: 'CATEGORY_FAILED', detail: '有 ' + failedCats + ' 个分类读取失败，一个词也没读到' };
    }
    return { ok: true, scan: scan };
  }

  async function start(from, to, opts) {
    // 两个页面/两次点击同时进来时，第二次必须被挡住：以前每次 start 都把 STOP 清成 false，
    // 第一轮的停止请求会被第二轮悄悄解除，两边一起点「开始」。
    if (RUNNING) return { ok: false, code: 'ALREADY_RUNNING', log: LOG };
    RUNNING = true;
    try {
      return await startRun(from, to, opts);
    } finally {
      RUNNING = false;
    }
  }

  async function startRun(from, to, opts) {
    opts = opts || {};
    LOG.length = 0;
    STOP = false;
    var pron = opts.pron || '\u82f1\u7f8e\u6df7\u97f3';
    var loop = opts.loop || '1\u6b21';
    var dryRun = !!opts.dryRun;
    // 默认跨分类：Unit 1-10、Unit 11-20……每个分类只有 10 个单元，首尾词常落在两个分类里。
    var crossCategory = opts.crossCategory !== false;

    if (loginBtn()) {
      var lr = await doLogin();
      if (lr === 'EMPTY_FIELDS' || lr === 'NO_FORM') return { ok: false, code: 'NEED_CREDENTIALS', detail: lr, log: LOG };
      if (lr !== 'OK') return { ok: false, code: 'LOGIN_FAILED', detail: lr, log: LOG };
      log('已模拟点击登录按钮');
      await sleep(1500);
      if (STOP) return { ok: false, code: 'STOPPED', log: LOG };
    }

    var p = await openVictor();
    if (STOP) return { ok: false, code: 'STOPPED', log: LOG };
    if (!p) return { ok: false, code: loginBtn() ? 'NEED_LOGIN' : 'NO_VICTOR_PAGE', hash: location.hash, log: LOG };
    var wc = await ensureWeici(p);
    if (STOP) return { ok: false, code: 'STOPPED', log: LOG };
    if (!wc.ok) return { ok: false, code: wc.code, detail: wc, hash: location.hash, log: LOG };
    log('已进入维词页：' + wc.book + '，' + wc.ctx.units.length + ' 个单元，' + (wc.categories || 0) + ' 个分类');
    var ctx = wc.ctx;

    var fromN = norm(from);
    if (!fromN) return { ok: false, code: 'NO_FIRST_WORD', log: LOG };
    // 尾词留空表示「只领第一个词」，不能拿空串去匹配。
    var toN = norm(to);
    if (!toN) toN = fromN;

    var sc = await scanAll(p, ctx, crossCategory, fromN, toN);
    if (!sc.ok) return { ok: false, code: sc.code, detail: sc.detail, log: LOG };
    if (STOP) return { ok: false, code: 'STOPPED', log: LOG };
    var scan = sc.scan;
    var total = 0;
    for (var t = 0; t < scan.length; t++) total += scan[t].words.length;
    log('已读取 ' + scan.length + ' 个单元 / ' + total + ' 个单词');

    var flat = [], a = -1, b = -1, bAny = -1;
    for (var i = 0; i < scan.length; i++) {
      for (var k = 0; k < scan[i].words.length; k++) {
        var idx = flat.length;
        flat.push({ u: scan[i], w: scan[i].words[k], p: k + 1 });
        if (a < 0 && norm(scan[i].words[k]) === fromN) a = idx;
      }
    }
    if (a >= 0) {
      // 尾词取「首词之后」的第一次出现。同一个词（the/a 这类）在教材前面也出现过时，
      // 直接取全书第一次出现会误判成“首尾颠倒”；全书第一次出现只用来报这个错。
      for (var i = 0; i < flat.length; i++) {
        if (norm(flat[i].w) !== toN) continue;
        if (bAny < 0) bAny = i;
        if (b < 0 && i >= a) { b = i; break; }
      }
    }
    if (b < 0) b = bAny;
    var summary = scan.map(function (x) { return { name: x.unitName, count: x.words.length, first: x.words[0] || '', last: x.words[x.words.length - 1] || '' }; });
    if (a < 0 || b < 0) {
      return { ok: false, code: 'WORD_NOT_FOUND', missing: a < 0 ? from : to, units: summary, log: LOG };
    }
    if (b < a) return { ok: false, code: 'ORDER_REVERSED', from: from, to: to, units: summary, log: LOG };
    var picked = flat.slice(a, b + 1);
    var words = picked.map(function (x) { return x.w; });
    var firstU = picked[0].u, lastU = picked[picked.length - 1].u;
    var cross = String(firstU.unitId) !== String(lastU.unitId);
    // 单元内第几个词：用全局下标会跨单元一直累加，日志看起来像在别的单元。
    var firstPos = picked[0].p;
    var lastPos = picked[picked.length - 1].p;
    log('\u533a\u95f4: ' + firstU.unitName + ' \u7b2c' + firstPos + ' \u4e2a\u8bcd \u2192 ' + lastU.unitName + ' \u7b2c' + lastPos + ' \u4e2a\u8bcd\uff0c\u5171 ' + words.length + ' \u8bcd' + (cross ? '\uff08\u8de8\u5355\u5143\uff09' : ''));

    // 扫描可能停在最后一个分类；选词前先切回首词所在分类，否则 openUnit 会落到别的单元。
    if (firstU.sortId) {
      var back;
      try { back = await selectCategory(p, firstU.sortId); }
      catch (e) {
        if (e && e.code === 'CATEGORY_API_MISSING') return { ok: false, code: e.code, detail: e.message, log: LOG };
        return { ok: false, code: 'CATEGORY_FAILED', detail: String(e), log: LOG };
      }
      if (!back) return { ok: false, code: 'CATEGORY_FAILED', detail: '切回首词所在分类失败', log: LOG };
      if (STOP) return { ok: false, code: 'STOPPED', log: LOG };
    }
    var wv = await openUnit(ctx, firstU.unitId, firstU.sortId);
    if (STOP) return { ok: false, code: 'STOPPED', log: LOG };
    if (!wv) return { ok: false, code: 'UNIT_NOT_LOADED', unit: firstU.unitName, log: LOG };
    wv.selectWord = words.slice();
    wv.setSelectRow();
    await sleep(600);
    var chk = wordVm();
    var bar = barText();
    if (!chk || (chk.selectWord || []).length !== words.length) {
      return { ok: false, code: 'SELECT_MISMATCH', want: words.length, got: chk ? (chk.selectWord || []).length : -1, bar: bar, log: LOG };
    }
    // 跨单元时页面只高亮当前单元/当前页的行，但播放页会用完整 selectWord 数组，不是只选到首单元。
    log('selected ' + words.length + ' words, bar=' + bar + (cross ? '（\u8de8\u5355\u5143\uff1a\u9875\u9762\u53ea\u9ad8\u4eae\u5f53\u524d\u5355\u5143\uff09' : ''));

    var startBtn = Array.prototype.slice.call(document.querySelectorAll('div.start'))
      .filter(function (e) { return e.innerText.trim() === '\u5f00\u59cb'; })[0];
    if (!startBtn) return { ok: false, code: 'NO_START_BUTTON', log: LOG };
    if (STOP) return { ok: false, code: 'STOPPED', log: LOG };
    startBtn.click();
    if (STOP) return { ok: false, code: 'STOPPED', log: LOG };
    var dlg = await waitUntil(function () {
      return Array.prototype.slice.call(document.querySelectorAll('.el-dialog')).filter(function (d) {
        return d.innerText && d.innerText.indexOf('\u9886\u8bfb/\u9ed8\u5199\u8bbe\u7f6e') >= 0;
      })[0] || null;
    }, 6000);
    if (!dlg) return { ok: false, code: STOP ? 'STOPPED' : 'NO_DIALOG', log: LOG };
    var setP = setRadio(dlg, '\u9ed8\u8ba4\u53d1\u97f3', pron);
    var setL = setRadio(dlg, '\u6574\u4f53\u5faa\u73af\u64ad\u653e', loop);
    if (!setP || !setL) return { ok: false, code: 'SETTING_NOT_APPLIED', setP: setP, setL: setL, log: LOG };
    await sleep(300);
    var checked = checkedTexts(dlg);
    log('dialog pron=' + checked['\u9ed8\u8ba4\u53d1\u97f3'] + ' loop=' + checked['\u6574\u4f53\u5faa\u73af\u64ad\u653e']);

    var started = false;
    if (!dryRun) {
      if (STOP) return { ok: false, code: 'STOPPED', log: LOG };
      var go = dlg.querySelector('.el-dialog__footer div.start');
      // 正式运行必须真的点到「开始」；没点到不能报 READY，否则老师会以为已经在领读。
      if (!go) return { ok: false, code: 'NO_START_BUTTON', detail: 'footer', log: LOG };
      go.click();
      // 点下去不等于真的开始：等设置对话框消失再报 STARTED，否则老师会以为已经在领读。
      var confirmed = await waitUntil(function () {
        if (!dlg || !dlg.isConnected) return true;
        return dlg.offsetParent === null && dlg.getClientRects().length === 0;
      }, 8000);
      if (!confirmed) return { ok: false, code: STOP ? 'STOPPED' : 'START_NOT_CONFIRMED', log: LOG };
      started = true;
    }
    return {
      ok: true, code: started ? 'STARTED' : 'READY',
      unit: cross ? (firstU.unitName + ' ~ ' + lastU.unitName) : firstU.unitName,
      unitId: firstU.unitId, cross: cross, count: words.length,
      firstPos: firstPos, lastPos: lastPos, fromWord: words[0], toWord: words[words.length - 1],
      words: words, bar: bar,
      totalWords: total, units: summary,
      dialog: checked, setP: setP, setL: setL, started: started, hash: location.hash, log: LOG
    };
  }

  function probe() {
    var p = parentVm();
    var h = location.hash || '#/';
    var btn = loginBtn();
    return JSON.stringify({
      hash: h,
      hasParent: !!p,
      units: p ? (p.unitList || []).length : 0,
      atLogin: !!btn || h === '#/' || h === '' || h.indexOf('#/container') === 0,
      w: window.innerWidth,
      h2: window.innerHeight
    });
  }

  function stop() { STOP = true; log('收到取消，正在停止'); }
  window.__WAR = { start: start, stop: stop, probe: probe, log: function () { return LOG.slice(); } };
  return 'installed';
})()