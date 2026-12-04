'use strict';
(() => {
  const web = window.chrome && window.chrome.webview;
  const send = (m) => { if (web) web.postMessage(m); };
  const $ = (s) => document.querySelector(s);

  const threadEl = $('#thread'), galleryEl = $('#gallery'), nothingEl = $('#nothing');
  const bar = $('#bar'), barInfo = $('#bar-info'), findEl = $('#find'), findCount = $('#find-count');
  const preview = $('#preview'), lb = $('#lightbox'), lbStage = $('#lb-stage'), lbCaption = $('#lb-caption');
  const backBtn = $('#back'), toast = $('#toast'), btnNew = $('#btn-new');

  let T = null;            // the thread being shown
  let lbIdx = -1;
  let backStack = [];
  const mode = { gallery: false, filesOnly: false };

  // ───────────── helpers ─────────────

  function h(tag, attrs, ...kids) {
    const el = document.createElement(tag);
    if (attrs) for (const [k, v] of Object.entries(attrs)) {
      if (v == null || v === false) continue;
      if (k === 'class') el.className = v;
      else el.setAttribute(k, v === true ? '' : String(v));
    }
    for (const k of kids.flat()) {
      if (k == null || k === false || k === '') continue;
      el.append(k instanceof Node ? k : String(k));
    }
    return el;
  }

  // A detached <textarea> parses its innerHTML as plain text: entities decode, no elements are created.
  const ta = document.createElement('textarea');
  function decode(s) { if (!s) return ''; ta.innerHTML = s; return ta.value; }

  function size(b) {
    if (!b) return '?';
    if (b < 1024) return b + ' B';
    if (b < 1048576) return Math.round(b / 1024) + ' KB';
    return (b / 1048576).toFixed(2) + ' MB';
  }

  function idColor(id) {
    let x = 0;
    for (const c of id) x = (x * 31 + c.charCodeAt(0)) | 0;
    return `hsl(${Math.abs(x) % 360} 55% 40%)`;
  }

  const isVideo = (ext) => /^\.(webm|mp4|m4v|mov)$/i.test(ext || '');
  const isAudio = (ext) => /^\.(mp3|ogg|oga|opus|wav|flac|m4a|aac)$/i.test(ext || '');
  const hostOf = (url) => { try { return new URL(url).hostname.replace(/^www\./, ''); } catch (e) { return url; } };
  const isGif = (ext) => /^\.gif$/i.test(ext || '');

  let toastTimer = 0;
  function showToast(text) {
    toast.textContent = text;
    toast.hidden = false;
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => { toast.hidden = true; }, 1600);
  }

  // ───────────── comment HTML: sanitize, then rewrite links ─────────────

  const KEEP = new Set(['BR', 'SPAN', 'A', 'S', 'B', 'I', 'U', 'STRONG', 'EM', 'PRE', 'CODE', 'SMALL', 'SUP', 'SUB']);
  const DROP = new Set(['SCRIPT', 'STYLE', 'IFRAME', 'OBJECT', 'EMBED', 'IMG', 'VIDEO', 'AUDIO', 'SVG', 'MATH',
    'LINK', 'META', 'FORM', 'INPUT', 'TEXTAREA', 'SELECT', 'BUTTON', 'TEMPLATE', 'NOSCRIPT', 'WBR', 'BASE']);
  const parser = new DOMParser();

  function sanitize(html) {
    // DOMParser documents are inert: nothing loads or runs while we clean.
    const body = parser.parseFromString(html, 'text/html').body;
    clean(body);
    const frag = document.createDocumentFragment();
    for (const n of Array.from(body.childNodes)) frag.append(document.importNode(n, true));
    frag.normalize();
    return frag;
  }

  function clean(node) {
    for (const c of Array.from(node.childNodes)) {
      if (c.nodeType === 3) continue;
      if (c.nodeType !== 1) { c.remove(); continue; }
      const tag = c.tagName;
      if (DROP.has(tag)) { c.remove(); continue; }
      clean(c);
      if (!KEEP.has(tag)) { c.replaceWith(...c.childNodes); continue; }
      for (const a of Array.from(c.attributes)) {
        if (a.name === 'class' && /^[\w -]*$/.test(a.value)) continue;
        if (a.name === 'href' && tag === 'A') continue;
        c.removeAttribute(a.name);
      }
    }
  }

  function quoteLink(no, rescued) {
    const a = h('a', { class: 'quotelink' + (rescued ? ' rescued' : ''), href: '#', 'data-post': no }, '>>' + no);
    if (no === T.no) a.append(' (OP)');
    if (!T.byNo.has(no)) { a.classList.add('missing'); a.title = 'Not in this saved copy'; want(a, T.board, no); }
    else if (T.byNo.get(no)._deleted) a.title = 'Deleted on 4chan — kept in your copy';
    return a;
  }

  function fixLinks(frag) {
    for (const a of Array.from(frag.querySelectorAll('a'))) {
      const href = a.getAttribute('href') || '';
      let m;
      if ((m = /^#p(\d+)$/.exec(href))) {
        a.replaceWith(quoteLink(+m[1]));
      } else if ((m = /^\/([a-z0-9]+)\/thread\/(\d+)(?:#p(\d+))?$/.exec(href))) {
        const board = m[1], thr = +m[2], post = m[3] ? +m[3] : null;
        if (board === T.board && thr === T.no && post) { a.replaceWith(quoteLink(post)); continue; }
        const local = T.saved.has(`${board}/${thr}`);
        a.className = 'quotelink xthread';
        a.setAttribute('href', '#');
        a.dataset.board = board;
        a.dataset.thread = thr;
        if (post) a.dataset.post = post;
        a.title = local ? 'Saved — opens here' : 'Not saved — opens on 4chan or saves it';
        a.append(local ? '' : ' ↗');
      } else if ((m = /^\/\/boards\.4chan(?:nel)?\.org\/(.*)$/.exec(href)) || (m = /^\/([a-z0-9]+\/.*)$/.exec(href))) {
        a.className = 'quotelink';
        a.setAttribute('href', '#');
        a.dataset.ext = 'https://boards.4chan.org/' + m[1];
        a.title = 'Opens on 4chan';
      } else if (/^https?:\/\//i.test(href)) {
        a.className = 'ext';
        a.setAttribute('href', '#');
        a.dataset.ext = href;
        a.title = href;
        threadUrl(a, href);
      } else {
        a.replaceWith(...a.childNodes);
      }
    }
    // ">>123" whose post 4chan has since deleted (or whose thread was pruned): we may still have it,
    // here or in another saved thread.
    for (const s of Array.from(frag.querySelectorAll('span.deadlink'))) {
      const t = s.textContent.trim();
      let m;
      if ((m = /^>>(\d+)$/.exec(t))) {
        if (T.byNo.has(+m[1])) s.replaceWith(quoteLink(+m[1], true));
        else want(s, T.board, +m[1]);
      } else if ((m = /^>>>\/([a-z0-9]+)\/(\d+)$/.exec(t))) {
        if (m[1] === T.board && T.byNo.has(+m[2])) s.replaceWith(quoteLink(+m[2], true));
        else want(s, m[1], +m[2]);
      }
    }
  }

  // ───────────── links into other saved threads ─────────────

  /** Remember an element pointing at a post we don't have; the app says which saved thread (if any) has it. */
  function want(el, board, no) {
    const k = `${board}/${no}`;
    el.dataset.lk = k;
    if (!T.lookups.has(k)) T.lookups.set(k, []);
    T.lookups.get(k).push(el);
  }

  function toThread(a, board, thread, post) {
    a.className = 'quotelink xthread';
    a.setAttribute('href', '#');
    delete a.dataset.ext;
    a.dataset.board = board;
    a.dataset.thread = thread;
    if (post && post !== thread) a.dataset.post = post; else delete a.dataset.post;
  }

  function applyLookup(m) {
    if (!T || m.key !== T.key) return;
    for (const [k, thread] of Object.entries(m.found || {})) {
      const [board, no] = k.split('/');
      for (const el of T.lookups.get(k) || []) {
        let a = el;
        if (el.tagName !== 'A') { a = h('a', null, el.textContent); el.replaceWith(a); }
        toThread(a, board, thread, +no);
        a.title = `In your saved thread /${board}/${thread} — opens here`;
      }
      T.lookups.delete(k);
    }
    for (const el of T.els) el._text = undefined;
  }

  // Thread links on 4chan or an archive site open the saved copy when there is one.
  const THREAD_HOSTS = /^(?:boards\.4chan(?:nel)?\.org|desuarchive\.org|archived\.moe|arch\.b4k\.(?:dev|co)|archive\.4plebs\.org|archive\.palanq\.win|thebarchive\.com|archiveofsins\.com|warosu\.org|archive\.nyafuu\.org|boards\.fireden\.net|archive\.wakarimasen\.moe)$/i;
  function threadUrl(a, url) {
    let u;
    try { u = new URL(url); } catch (e) { return; }
    if (!THREAD_HOSTS.test(u.hostname.replace(/^www\./, ''))) return;
    let m;
    if ((m = /^\/([a-z0-9]+)\/thread\/(\d+)/.exec(u.pathname))) {
      const board = m[1], thread = +m[2], hm = /^#p?(\d+)$/.exec(u.hash), post = hm ? +hm[1] : null;
      if (board === T.board && thread === T.no) {
        a.className = 'quotelink';
        delete a.dataset.ext;
        a.dataset.post = post || T.no;
        a.title = 'This thread';
      } else if (T.saved.has(`${board}/${thread}`)) {
        toThread(a, board, thread, post);
        a.title = `Saved — opens here (${url})`;
      }
    } else if ((m = /^\/([a-z0-9]+)\/post\/(\d+)/.exec(u.pathname))) {
      if (m[1] === T.board && T.byNo.has(+m[2])) { a.className = 'quotelink'; delete a.dataset.ext; a.dataset.post = +m[2]; }
      else want(a, m[1], +m[2]);
    }
  }

  const URL_RX = /https?:\/\/[^\s<>"'`]+[^\s<>"'`.,;:!?)\]}]|(?<![\w./@-])(?:(?:files|litter)\.catbox\.moe|voca\.ro|(?:www\.)?vocaroo\.com|pomf2\.lain\.la|qu\.ax|[a-z]\.uguu\.se|i\.imgur\.com|pixeldrain\.com|streamable\.com)\/[^\s<>"'`]*[^\s<>"'`.,;:!?)\]}]/gi;
  function linkify(root) {
    const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
    const hits = [];
    while (walker.nextNode()) {
      const n = walker.currentNode;
      if (n.parentElement && n.parentElement.closest('a, pre')) continue;
      URL_RX.lastIndex = 0;
      if (URL_RX.test(n.data)) hits.push(n);
    }
    for (const n of hits) {
      const out = document.createDocumentFragment();
      let last = 0;
      URL_RX.lastIndex = 0;
      for (const m of n.data.matchAll(URL_RX)) {
        out.append(n.data.slice(last, m.index));
        const url = /^https?:/i.test(m[0]) ? m[0] : 'https://' + m[0];
        const a = h('a', { class: 'ext', href: '#', 'data-ext': url, title: url }, m[0]);
        threadUrl(a, url);
        out.append(a);
        last = m.index + m[0].length;
      }
      out.append(n.data.slice(last));
      n.replaceWith(out);
    }
  }

  // ───────────── rendering ─────────────

  function render(newAfter) {
    T.media = [];
    T.els = [];
    T.firstNew = null;
    T.newCount = 0;
    const frag = document.createDocumentFragment();
    T.posts.forEach((p, i) => {
      const pc = renderPost(p, i === 0, newAfter);
      T.els.push(pc);
      frag.append(pc);
    });
    threadEl.replaceChildren(frag);
    renderGallery();
    renderBar();
  }

  function renderPost(p, isOp, newAfter) {
    const post = h('div', { class: 'post ' + (isOp ? 'op' : 'reply'), id: 'p' + p.no });
    if (p._deleted) post.classList.add(isOp ? 'deleted-op' : 'deleted');
    if (newAfter && p.no > newAfter) {
      post.classList.add('new');
      T.newCount++;
      if (!T.firstNew) T.firstNew = p.no;
    }

    const fileParts = p.tim ? renderFile(p, isOp) : null;
    const hdr = renderHeader(p, isOp);
    const com = h('blockquote', { class: 'com' });
    if (p.com) {
      const frag = sanitize(p.com);
      fixLinks(frag);
      linkify(frag);
      com.append(frag);
    }
    const linked = T.links.get(p.no);
    const linkBox = linked ? renderLinkFiles(p, linked, com) : null;

    if (isOp) {
      if (fileParts) post.append(fileParts.info, fileParts.thumb);
      else if (p.filedeleted) post.append(h('div', { class: 'fileinfo' }, h('span', { class: 'badge del' }, 'File deleted')));
      post.append(hdr, com);
      if (linkBox) post.append(linkBox);
    } else {
      post.append(hdr);
      if (fileParts) post.append(fileParts.info, fileParts.thumb);
      else if (p.filedeleted) post.append(h('div', { class: 'fileinfo' }, h('span', { class: 'badge del' }, 'File deleted')));
      post.append(com);
      if (linkBox) post.append(linkBox);
    }

    const pc = h('div', { class: 'pc ' + (isOp ? 'op' : 'rc'), id: 'pc' + p.no, 'data-no': p.no });
    if (!isOp) pc.append(h('span', { class: 'reply-arrow' }, '>>'));
    pc.append(post);
    pc._hasFile = !!p.tim || !!linkBox;
    return pc;
  }

  function renderHeader(p, isOp) {
    const hdr = h('div', { class: 'hdr' });
    if (p.sub) hdr.append(h('span', { class: 'sub' }, decode(p.sub)));
    const nameSpan = h('span', { class: 'name' }, decode(p.name || 'Anonymous'));
    hdr.append(nameSpan);
    if (p.trip) nameSpan.append(' ', h('span', { class: 'trip' }, p.trip));
    if (p.capcode) hdr.append(h('span', { class: 'capcode ' + p.capcode }, '## ' + p.capcode.replace('_highlight', '').replace(/^\w/, (c) => c.toUpperCase())));
    if (p.id) {
      const count = T.idCounts.get(p.id) || 0;
      hdr.append(h('span', { class: 'posterid', style: `background:${idColor(p.id)}`, 'data-id': p.id,
        title: `${count} post${count === 1 ? '' : 's'} by this ID — click to highlight` }, 'ID: ' + p.id));
    }
    const fl = renderFlag(p);
    if (fl) hdr.append(fl);
    hdr.append(h('span', { class: 'date', title: new Date(p.time * 1000).toLocaleString() }, p.now || ''));
    hdr.append(h('a', { class: 'postno', href: '#', 'data-no': p.no, title: 'Click to copy >>' + p.no }, 'No.' + p.no));
    if (isOp) {
      if (p.sticky) hdr.append(h('span', { class: 'badge muted' }, 'Sticky'));
      if (p.closed && !p.archived) hdr.append(h('span', { class: 'badge muted' }, 'Closed'));
      if (p.archived) hdr.append(h('span', { class: 'badge muted' }, 'Archived'));
    }
    if (p._deleted) hdr.append(h('span', { class: 'badge del', title: 'Noticed ' + new Date(p._deleted * 1000).toLocaleString() }, 'Deleted on 4chan'));
    // Only worth marking when the copy mixes 4chan's own posts with recovered ones.
    if (p._source && !T.posts[0]._source) hdr.append(h('span', { class: 'badge src', title: `Your copy didn't have this post; it was recovered from ${p._source}` }, 'via ' + p._source));
    const back = T.backlinks.get(p.no);
    if (back && back.length) {
      const bl = h('span', { class: 'backlinks' });
      back.forEach((n, i) => {
        if (i) bl.append(' ');
        bl.append(h('a', { class: 'quotelink backlink', href: '#', 'data-post': n }, '>>' + n));
      });
      hdr.append(bl);
    }
    // Real spaces between the parts, so the header can wrap beside the OP image.
    for (const el of Array.from(hdr.children).slice(1)) el.before(' ');
    return hdr;
  }

  function renderFlag(p) {
    let path = null, title = null, code = null;
    if (p.country) { path = `_flags/country/${p.country.toLowerCase()}.gif`; title = p.country_name; code = p.country; }
    else if (p.board_flag) { path = `_flags/${T.board}/${p.board_flag.toLowerCase()}.gif`; title = p.flag_name; code = p.board_flag; }
    else return null;
    if (T.flags.has(path)) return h('img', { class: 'flag', src: T.root + path, title: title || code, alt: code });
    return h('span', { class: 'flagtxt', title: title || code }, code);
  }

  function renderFile(p, isOp) {
    const ext = (p.ext || '').toLowerCase();
    const thumbRel = `thumbs/${p.tim}s.jpg`, fullRel = `media/${p.tim}${ext}`;
    const hasThumb = T.files.has(thumbRel), hasFull = T.files.has(fullRel);
    const idx = T.media.push({
      p, thumb: hasThumb ? T.base + thumbRel : null, full: hasFull ? T.base + fullRel : null, fullRel,
      spoiler: p.spoiler ? spoilerSrc(p.no) : null,
    }) - 1;
    const m = T.media[idx];

    const fname = decode(p.filename) + (p.ext || '');
    const info = h('div', { class: 'fileinfo' }, 'File: ',
      hasFull ? h('a', { class: 'fname', href: '#', 'data-file': fullRel, title: 'Open with your default app (Shift+click: show in folder)' }, fname)
              : h('span', { class: 'fname unsaved' }, fname),
      ` (${size(p.fsize)}, ${p.w}×${p.h})`,
      p._filedeleted ? h('span', { class: 'badge del', title: 'Removed from 4chan after you saved it' }, 'deleted on 4chan') : null,
      p.spoiler ? h('span', { class: 'badge muted' }, 'Spoiler') : null,
      !hasFull ? h('span', { class: 'badge muted' }, hasThumb ? 'thumbnail only' : 'not saved') : null);

    // Shown at 4chan's thumbnail size, drawn from the full file.
    const w = p.tn_w || Math.min(isOp ? 250 : 125, p.w || 125), ht = p.tn_h || Math.min(isOp ? 250 : 125, p.h || 125);
    const thumb = h('a', { class: 'thumb', href: '#', 'data-idx': idx, title: fname }, picture(m, w, ht, false), badge(ext, m));
    return { info, thumb };
  }

  const normUrl = (u) => (u || '').replace(/^https?:\/\//i, '').replace(/^www\./i, '').replace(/^voca\.ro\//i, 'vocaroo.com/').toLowerCase();

  /** Files saved from links in the post (catbox, vocaroo, …), shown under the comment. */
  function renderLinkFiles(p, list, com) {
    const box = h('div', { class: 'linkfiles' });
    const byUrl = new Map(list.map((l) => [normUrl(l.url), l]));
    for (const a of com.querySelectorAll('a.ext')) {
      const l = byUrl.get(normUrl(a.dataset.ext));
      if (!l) continue;
      if (l.status === 'ok' && T.files.has(l.file)) { a.classList.add('saved'); a.title = a.dataset.ext + ' — saved copy below'; }
      else if (l.status === 'missing') a.title = a.dataset.ext + ' — already gone from the host when saved';
    }
    for (const l of list) {
      if (l.status !== 'ok' || !l.file || !T.files.has(l.file)) continue;
      const ext = ((/\.[a-z0-9]+$/i.exec(l.file) || [''])[0]).toLowerCase();
      const name = l.file.slice(l.file.indexOf('/') + 1);
      const host = hostOf(l.url);
      const full = T.base + l.file;
      const cap = h('div', { class: 'fileinfo' }, 'Link: ',
        h('a', { class: 'fname', href: '#', 'data-file': l.file, title: 'Open with your default app (Shift+click: show in folder)' }, name),
        ` (${size(l.size)}) from `, h('a', { href: '#', 'data-ext': l.url, title: l.url }, host));
      if (isAudio(ext)) {
        box.append(h('div', { class: 'lf audio' }, cap, h('audio', { controls: true, preload: 'none', src: full })));
        continue;
      }
      const idx = T.media.push({
        p: { no: p.no, filename: name.replace(/\.[^.]+$/, ''), ext, fsize: l.size }, full, fullRel: l.file, link: l.url, host,
      }) - 1;
      box.append(h('div', { class: 'lf' }, cap,
        h('a', { class: 'thumb', href: '#', 'data-idx': idx, title: name }, picture(T.media[idx], 0, 0, false), badge(ext, T.media[idx]))));
    }
    return box.childNodes.length ? box : null;
  }

  /** Link files have no 4chan size info: let the browser size them (they're few, so no canvas needed). */
  function linkPicture(m, tile) {
    const style = tile ? 'width:100%;height:100%;object-fit:contain' : null;
    if (isVideo(m.p.ext)) return h('video', { class: 'linkpic', preload: 'metadata', muted: true, src: m.full + '#t=0.001', style });
    return h('img', { class: 'linkpic', src: m.full, loading: 'lazy', decoding: 'async', alt: '', style });
  }

  function badge(ext, m) {
    if (m.spoiler) return null;
    if (isVideo(ext)) return h('span', { class: 'vid' }, ext.slice(1).toUpperCase());
    if (isGif(ext) && m.full) return h('span', { class: 'vid' }, 'GIF');
    return null;
  }

  /** The picture for a file: the board's spoiler image, or the full file scaled down onto a canvas when it scrolls near. */
  function picture(m, w, ht, tile) {
    if (m.link) return linkPicture(m, tile);
    if (m.spoiler) return h('img', { class: 'spoilerimg', src: m.spoiler, width: 100, height: 100, alt: 'Spoiler' });
    if (m.full) {
      const dpr = window.devicePixelRatio || 1;
      let cw = w, ch = ht;
      if (tile) {   // gallery: fit a 260px box
        const s = 260 / Math.max(m.p.w || 1, m.p.h || 1);
        cw = Math.max(1, Math.round((m.p.w || 260) * Math.min(1, s)));
        ch = Math.max(1, Math.round((m.p.h || 260) * Math.min(1, s)));
      }
      const c = h('canvas', {
        class: 'pic' + (m.p.spoiler ? ' spoiler' : ''), width: Math.round(cw * dpr), height: Math.round(ch * dpr),
        style: tile ? null : `width:${w}px;height:${ht}px`,
      });
      c._src = m.full;
      c._video = isVideo(m.p.ext);
      lazy.watch(c);
      return c;
    }
    if (m.thumb) {   // saved by an older version whose full file never arrived
      return h('img', { src: m.thumb, width: tile ? null : w, height: tile ? null : ht, loading: 'lazy', alt: '',
        class: m.p.spoiler ? 'spoiler' : null });
    }
    return h('div', { class: 'nothumb', style: tile ? 'width:100%;height:100%' : `width:${w}px;height:${ht}px` }, 'file not saved');
  }

  function spoilerSrc(no) {
    if (!T.spoilers) {
      // Same pick as 4chan's per-board set: spoiler-<board>1..N.png, by post number; else the generic one.
      const rx = new RegExp(`^_flags/spoilers/spoiler-${T.board}(\\d+)\\.png$`);
      const custom = [...T.flags].map((f) => [f, rx.exec(f)]).filter((x) => x[1])
        .sort((a, b) => a[1][1] - b[1][1]).map((x) => x[0]);
      T.spoilers = custom.length ? custom : T.flags.has('_flags/spoilers/spoiler.png') ? ['_flags/spoilers/spoiler.png'] : [];
    }
    return T.spoilers.length ? T.root + T.spoilers[no % T.spoilers.length] : null;
  }

  function renderGallery() {
    const frag = document.createDocumentFragment();
    T.media.forEach((m, i) => {
      frag.append(h('a', { class: 'thumb tile', href: '#', 'data-idx': i, title: decode(m.p.filename) + m.p.ext },
        picture(m, 0, 0, true), badge((m.p.ext || '').toLowerCase(), m)));
    });
    galleryEl.replaceChildren(frag);
  }

  // ───────────── drawing full files at thumbnail size, on demand ─────────────

  const lazy = (() => {
    const cache = new Map();   // "url|w|h" -> canvas holding the drawn frame (this thread only)
    const queue = [];
    let active = 0;
    const io = new IntersectionObserver((entries) => {
      for (const e of entries) {
        const c = e.target;
        c._near = e.isIntersecting;
        if (c._near && !c._done && !c._queued) { c._queued = true; queue.push(c); }
      }
      pump();
    }, { rootMargin: '1200px 0px' });

    function pump() {
      while (active < 3 && queue.length) {
        const c = queue.shift();
        c._queued = false;
        if (!c._near || c._done || !c.isConnected) continue;   // scrolled away: picked up again when it comes back
        active++;
        draw(c).finally(() => { active--; pump(); });
      }
    }

    async function draw(c) {
      const key = `${c._src}|${c.width}|${c.height}`;
      let src = cache.get(key);
      if (!src) {
        src = await (c._video ? videoFrame(c._src) : imageFrame(c._src, c.width, c.height));
        if (src) {
          const off = document.createElement('canvas');
          off.width = c.width; off.height = c.height;
          paint(off, src);
          if (src.close) src.close();
          src = off;
          cache.set(key, src);
        }
      }
      c._done = true;
      if (!src) { c.classList.add('failed'); c.title = "Couldn't show this file here; click to open it"; return; }
      paint(c, src);
      c.classList.add('ready');
    }

    function paint(c, src) {
      const ctx = c.getContext('2d');
      ctx.imageSmoothingQuality = 'high';
      ctx.drawImage(src, 0, 0, c.width, c.height);
    }

    async function imageFrame(url, w, h) {
      const img = new Image();
      img.decoding = 'async';
      img.src = url;
      try {
        await img.decode();
        // Resizing at decode keeps quality high and lets the full-size pixels go right away.
        return await createImageBitmap(img, { resizeWidth: w, resizeHeight: h, resizeQuality: 'high' });
      } catch (e) {
        return img.naturalWidth ? img : null;
      }
    }

    function videoFrame(url) {
      return new Promise((resolve) => {
        const v = document.createElement('video');
        v.muted = true;
        v.preload = 'auto';
        let done = false;
        const finish = (ok) => {
          if (done) return;
          done = true;
          clearTimeout(timer);
          let frame = null;
          if (ok && v.videoWidth) {
            frame = document.createElement('canvas');
            frame.width = v.videoWidth; frame.height = v.videoHeight;
            frame.getContext('2d').drawImage(v, 0, 0);
          }
          v.removeAttribute('src');   // release the decoder
          v.load();
          resolve(frame);
        };
        const timer = setTimeout(() => finish(!!v.videoWidth), 10000);
        // The first frame, like 4chan's own thumbnails; it's decoded as soon as loading starts, so it's never blank.
        v.addEventListener('loadeddata', () => finish(true), { once: true });
        v.addEventListener('error', () => finish(false), { once: true });
        v.src = url;
      });
    }

    return {
      watch(c) { io.observe(c); },
      reset() { queue.length = 0; cache.clear(); },
      // Hover previews are clones: canvases come out blank, so copy what's drawn.
      copyInto(from, to) {
        const a = from.querySelectorAll('canvas.pic'), b = to.querySelectorAll('canvas.pic');
        a.forEach((c, i) => {
          if (!b[i]) return;
          if (c._done) { b[i].getContext('2d').drawImage(c, 0, 0); b[i].classList.add('ready'); return; }
          b[i]._src = c._src;   // far-away post, not drawn yet: draw the preview's copy now
          b[i]._video = c._video;
          draw(b[i]);
        });
      },
    };
  })();

  function renderBar() {
    const op = T.posts[0] || {};
    const replies = T.posts.length - 1;
    const deleted = T.posts.filter((p) => p._deleted).length;
    const recovered = T.posts.filter((p) => p._source).length;
    const statusText = { live: 'Live', archived: 'Archived', gone: '404' }[T.status] || T.status;
    barInfo.replaceChildren(...[
      h('span', { class: 'status ' + T.status }, statusText),
      h('span', null, h('b', null, String(replies)), ' replies'),
      h('span', null, h('b', null, String(T.media.filter((x) => !x.link).length)), ' files'),
      T.media.some((x) => x.link) || T.links.size ? h('span', { title: 'Saved from catbox, vocaroo and other links in posts' },
        h('b', null, String([...T.links.values()].flat().filter((l) => l.status === 'ok' && T.files.has(l.file)).length)), ' from links') : null,
      op.unique_ips ? h('span', null, h('b', null, String(op.unique_ips)), ' posters') : null,
      deleted ? h('span', null, h('b', null, String(deleted)), ' deleted on 4chan') : null,
      T.archiveName ? h('span', null, 'from ', T.archiveUrl
        ? h('a', { href: '#', 'data-ext': T.archiveUrl, title: T.archiveUrl }, T.archiveName) : T.archiveName,
        recovered ? ` (${recovered} posts)` : '') : null,
      T.lastChecked ? h('span', { title: new Date(T.lastChecked * 1000).toLocaleString() }, 'checked ' + ago(T.lastChecked)) : null,
    ].filter(Boolean));
    btnNew.hidden = !T.firstNew;
    btnNew.textContent = `↓ ${T.newCount} new`;
    bar.hidden = false;
  }

  function ago(unix) {
    const s = Date.now() / 1000 - unix;
    if (s < 60) return 'just now';
    if (s < 3600) return Math.floor(s / 60) + ' min ago';
    if (s < 86400) return Math.floor(s / 3600) + ' h ago';
    return new Date(unix * 1000).toLocaleDateString();
  }

  // ───────────── loading ─────────────

  function loadThread(m) {
    const key = m.board + '/' + m.no;
    const same = T && T.key === key;
    const anchor = same && m.preserve ? captureAnchor() : null;
    const openTim = !lb.hidden && T && T.media[lbIdx] ? T.media[lbIdx].p.tim : null;
    const expanded = same ? [...threadEl.querySelectorAll('.expanded')].map((b) => b._file) : [];
    const posts = (m.data && m.data.posts) || [];

    T = {
      key, board: m.board, no: m.no, base: m.base, root: m.root, posts, status: m.status, lastChecked: m.lastChecked,
      archiveName: m.archiveName, archiveUrl: m.archiveUrl,
      files: new Set(m.files || []), flags: new Set(m.flags || []), saved: new Set(m.saved || []),
      byNo: new Map(posts.map((p) => [p.no, p])), backlinks: new Map(), idCounts: new Map(),
      links: new Map(), lookups: new Map(),
    };
    for (const l of m.links || []) {
      if (!T.links.has(l.post)) T.links.set(l.post, []);
      T.links.get(l.post).push(l);
    }
    for (const p of posts) {
      if (p.id) T.idCounts.set(p.id, (T.idCounts.get(p.id) || 0) + 1);
      if (!p.com) continue;
      const seen = new Set();
      for (const q of p.com.matchAll(/href="#p(\d+)"/g)) {
        const target = +q[1];
        if (seen.has(target) || !T.byNo.has(target)) continue;
        seen.add(target);
        if (!T.backlinks.has(target)) T.backlinks.set(target, []);
        T.backlinks.get(target).push(p.no);
      }
    }

    hidePreview();
    if (!same) {
      lazy.reset();
      backStack = [];
      backBtn.hidden = true;
      findEl.value = '';
      if (!lb.hidden) closeLightbox();
      setFilesOnly(false);
      if (mode.gallery) setGallery(false);
    }
    render(m.newAfter);
    for (const f of expanded) {
      const i = T.media.findIndex((x) => x.fullRel === f);
      const a = i >= 0 && threadEl.querySelector(`a.thumb[data-idx="${i}"]`);
      if (a) expandFile(a, false);
    }
    applyFilter();
    if (T.lookups.size) send({ type: 'lookup', key: T.key, items: [...T.lookups.keys()] });
    document.title = `/${m.board}/ ${m.no}`;

    if (openTim != null) {
      const i = T.media.findIndex((x) => x.p.tim === openTim);
      if (i >= 0) lbIdx = i; else closeLightbox();
    }

    if (anchor) restoreAnchor(anchor);
    else if (m.scrollTo) gotoPost(m.scrollTo, { flash: m.preserve, block: 'start' });
    else if (!same || !m.preserve) window.scrollTo(0, 0);
  }

  function clearThread() {
    T = null;
    closeLightbox();
    hidePreview();
    threadEl.replaceChildren();
    galleryEl.replaceChildren();
    bar.hidden = true;
    backBtn.hidden = true;
  }

  // ───────────── scrolling & position ─────────────

  function topVisible() {
    if (!T) return null;
    const top = bar.offsetHeight + 2;
    let best = null;
    for (const el of T.els) {
      if (el.hidden) continue;
      const r = el.getBoundingClientRect();
      if (r.bottom > top) { best = el; break; }
    }
    return best;
  }

  function captureAnchor() {
    const el = topVisible();
    return el ? { no: +el.dataset.no, offset: el.getBoundingClientRect().top } : null;
  }

  function restoreAnchor(a) {
    const el = document.getElementById('pc' + a.no);
    if (el) window.scrollBy(0, el.getBoundingClientRect().top - a.offset);
  }

  function gotoPost(no, opts = {}) {
    if (!T) return false;
    const pc = document.getElementById('pc' + no);
    if (!pc) { showToast(`>>${no} isn't in this saved copy`); return false; }
    if (mode.gallery) setGallery(false);
    if (pc.hidden) { findEl.value = ''; setFilesOnly(false); applyFilter(); }
    pc.scrollIntoView({ block: opts.block || 'center' });
    if (opts.flash !== false) {
      const post = pc.querySelector('.post');
      post.classList.add('hl');
      setTimeout(() => post.classList.remove('hl'), 1800);
    }
    return true;
  }

  function jumpWithBack(no) {
    const y = window.scrollY;
    if (gotoPost(no)) {
      backStack.push(y);
      backBtn.hidden = false;
    }
  }

  function goBack() {
    if (!backStack.length) return;
    window.scrollTo(0, backStack.pop());
    backBtn.hidden = backStack.length === 0;
  }

  let posTimer = 0;
  window.addEventListener('scroll', () => {
    hidePreview();
    if (posTimer || !T || mode.gallery) return;
    posTimer = setTimeout(() => {
      posTimer = 0;
      const el = topVisible();
      if (el && T) send({ type: 'pos', board: T.board, no: T.no, post: +el.dataset.no });
    }, 600);
  }, { passive: true });

  // ───────────── filter / gallery ─────────────

  function applyFilter() {
    if (!T || !T.els) return;
    const q = findEl.value.trim().toLowerCase();
    let shown = 0;
    for (const el of T.els) {
      let ok = !mode.filesOnly || el._hasFile;
      if (ok && q) {
        if (el._text === undefined) el._text = el.textContent.toLowerCase();
        ok = el._text.includes(q);
      }
      el.hidden = !ok;
      if (ok) shown++;
    }
    findCount.textContent = q || mode.filesOnly ? `${shown} / ${T.els.length}` : '';
    nothingEl.hidden = mode.gallery || shown > 0;
  }

  function setGallery(on) {
    mode.gallery = on;
    if (on) {
      hideHover();
      for (const v of threadEl.querySelectorAll('.expanded video')) v.pause();   // the thread is hidden meanwhile
    }
    $('#btn-gallery').classList.toggle('on', on);
    galleryEl.hidden = !on;
    threadEl.hidden = on;
    nothingEl.hidden = true;
    if (!on) applyFilter();
    window.scrollTo(0, 0);
  }

  function setFilesOnly(on) {
    mode.filesOnly = on;
    $('#btn-files').classList.toggle('on', on);
  }

  findEl.addEventListener('input', applyFilter);
  findEl.addEventListener('keydown', (e) => {
    if (e.key === 'Escape') { findEl.value = ''; applyFilter(); findEl.blur(); }
  });
  $('#btn-files').addEventListener('click', () => { setFilesOnly(!mode.filesOnly); applyFilter(); });
  $('#btn-gallery').addEventListener('click', () => setGallery(!mode.gallery));
  $('#btn-top').addEventListener('click', () => window.scrollTo(0, 0));
  $('#btn-bottom').addEventListener('click', () => window.scrollTo(0, document.body.scrollHeight));
  btnNew.addEventListener('click', () => { if (T && T.firstNew) jumpWithBack(T.firstNew); });
  backBtn.addEventListener('click', goBack);

  // ───────────── lightbox ─────────────

  let volume = 0.5;
  try { const v = parseFloat(localStorage.getItem('volume')); if (v >= 0 && v <= 1) volume = v; } catch (e) { }

  function openLightbox(i) {
    if (!T || !T.media[i]) return;
    lbIdx = i;
    lb.hidden = false;
    document.body.classList.add('lb-open');
    hidePreview();
    hideHover();
    renderLightbox();
  }

  function stopMedia() {
    for (const v of lbStage.querySelectorAll('video')) { v.pause(); v.removeAttribute('src'); v.load(); }
  }

  function renderLightbox() {
    stopMedia();
    lbStage.classList.remove('zoom');
    const it = T.media[lbIdx], p = it.p;
    let content;
    if (it.full && isVideo(p.ext)) {
      content = h('video', { src: it.full, controls: true, autoplay: true, loop: true });
      content.volume = volume;
      content.addEventListener('volumechange', () => {
        volume = content.muted ? volume : content.volume;
        try { localStorage.setItem('volume', String(volume)); } catch (e) { }
      });
    } else if (it.full) {
      content = h('img', { src: it.full, alt: '' });
    } else if (it.thumb) {
      content = h('div', { class: 'lb-box' }, h('img', { src: it.thumb, class: 'small', alt: '' }),
        h('div', { class: 'lb-note' }, 'Only a thumbnail (from an older version) was saved.'));
    } else {
      content = h('div', { class: 'lb-note' }, 'This file was not saved.');
    }
    lbStage.replaceChildren(content);
    lbCaption.replaceChildren(...[
      h('span', { class: 'dim' }, `${lbIdx + 1} / ${T.media.length}   `),
      decode(p.filename) + p.ext, h('span', { class: 'dim' }, `  ${size(p.fsize)}${p.w ? `, ${p.w}×${p.h}` : ''}  ·  `),
      it.link ? h('a', { href: '#', 'data-lbext': it.link, title: it.link }, 'from ' + it.host) : null,
      it.link ? h('span', { class: 'dim' }, '  ·  ') : null,
      h('a', { href: '#', 'data-lbgoto': p.no }, 'No.' + p.no),
      it.full ? h('span', { class: 'dim' }, '  ·  ') : null,
      it.full ? h('a', { href: '#', 'data-file': it.fullRel, class: 'lbopen' }, 'Open file') : null].filter((x) => x != null));   // (replaceChildren would print null as text)
    $('#lb-prev').hidden = lbIdx === 0;
    $('#lb-next').hidden = lbIdx === T.media.length - 1;
  }

  function closeLightbox() {
    stopMedia();
    lbStage.replaceChildren();
    lb.hidden = true;
    document.body.classList.remove('lb-open');
  }

  function stepLightbox(d) {
    const n = lbIdx + d;
    if (T && n >= 0 && n < T.media.length) { lbIdx = n; renderLightbox(); }
  }

  $('#lb-prev').addEventListener('click', (e) => { e.stopPropagation(); stepLightbox(-1); });
  $('#lb-next').addEventListener('click', (e) => { e.stopPropagation(); stepLightbox(1); });
  $('#lb-close').addEventListener('click', (e) => { e.stopPropagation(); closeLightbox(); });
  lb.addEventListener('click', (e) => {
    const goto = e.target.closest('[data-lbgoto]');
    if (goto) { e.preventDefault(); const no = +goto.dataset.lbgoto; closeLightbox(); jumpWithBack(no); return; }
    const ext = e.target.closest('[data-lbext]');
    if (ext) { e.preventDefault(); send({ type: 'external', url: ext.dataset.lbext }); return; }
    const open = e.target.closest('a.lbopen');
    if (open) { e.preventDefault(); send({ type: 'openFile', path: open.dataset.file }); return; }
    if (e.target.tagName === 'IMG' && !e.target.classList.contains('small')) {
      lbStage.classList.toggle('zoom');
      return;
    }
    if (e.target === lbStage || e.target === lb) closeLightbox();
  });

  // ───────────── hover previews ─────────────

  let previewFor = null;
  function hidePreview() {
    preview.hidden = true;
    preview.replaceChildren();
    if (previewFor) { const t = document.getElementById('p' + previewFor); if (t) t.classList.remove('qhl'); }
    previewFor = null;
  }

  function placePreview(e) {
    const r = preview.getBoundingClientRect();
    let x = e.clientX + 18;
    if (x + r.width > innerWidth - 6) x = Math.max(6, e.clientX - r.width - 18);
    let y = e.clientY - r.height / 2;
    y = Math.max(bar.offsetHeight + 4, Math.min(y, innerHeight - r.height - 6));
    preview.style.left = x + 'px';
    preview.style.top = y + 'px';
  }

  document.addEventListener('mouseover', (e) => {
    const a = e.target.closest('a.quotelink[data-post]:not([data-thread])');
    if (!a || !T || a.closest('#preview')) return;
    const no = +a.dataset.post;
    const target = document.getElementById('p' + no);
    if (!target) return;
    hidePreview();
    previewFor = no;
    target.classList.add('qhl');
    const r = target.getBoundingClientRect();
    if (r.top >= bar.offsetHeight && r.bottom <= innerHeight && !target.closest('[hidden]')) return;   // already on screen
    const clone = target.cloneNode(true);
    lazy.copyInto(target, clone);
    // Previews show thumbnails, not expanded files (a copied video would start playing).
    for (const b of clone.querySelectorAll('.expanded')) b.remove();
    for (const t of clone.querySelectorAll('a.thumb.is-expanded')) t.classList.remove('is-expanded');
    clone.removeAttribute('id');
    clone.classList.remove('hl', 'qhl', 'idhl');
    preview.replaceChildren(clone);
    preview.hidden = false;
    placePreview(e);
  });
  document.addEventListener('mousemove', (e) => { if (!preview.hidden) placePreview(e); }, { passive: true });
  document.addEventListener('mouseout', (e) => {
    const a = e.target.closest && e.target.closest('a.quotelink[data-post]');
    if (a && !(e.relatedTarget && a.contains(e.relatedTarget))) hidePreview();
  });

  // ───────────── full-size picture on hover (⚙ option) ─────────────
  // Shown at the file's own resolution, or as tall as the viewer if that's smaller (and never wider than the
  // viewer), so the whole picture is always in view.

  const prefs = { hoverExpand: false };
  const hoverEl = h('div', { id: 'hoverimg', hidden: true });
  document.body.append(hoverEl);
  const mouse = { x: 0, y: 0 };
  let hoverFor = null, hoverW = 0, hoverH = 0;

  function hideHover() {
    if (!hoverFor) return;
    if (hoverFor._title != null) { hoverFor.title = hoverFor._title; hoverFor._title = null; }
    hoverFor = null;
    hoverEl.hidden = true;
    for (const v of hoverEl.querySelectorAll('video')) { v.pause(); v.removeAttribute('src'); v.load(); }
    hoverEl.replaceChildren();
  }

  function showHover(a) {
    const m = T && T.media[+a.dataset.idx];
    if (!m || !m.full) return;
    hoverFor = a;
    a._title = a.title;   // the file-name tooltip would sit on top of the picture
    a.removeAttribute('title');
    const video = isVideo(m.p.ext);
    const el = video ? h('video', { src: m.full, autoplay: true, loop: true }) : h('img', { src: m.full, alt: '' });
    if (video) el.muted = true;
    hoverEl.replaceChildren(el);
    hoverW = m.p.w || 0;
    hoverH = m.p.h || 0;
    if (hoverW && hoverH) { hoverEl.hidden = false; placeHover(); return; }
    // Files from links don't come with a size: wait for it.
    el.addEventListener(video ? 'loadedmetadata' : 'load', () => {
      if (hoverFor !== a) return;
      hoverW = el.naturalWidth || el.videoWidth;
      hoverH = el.naturalHeight || el.videoHeight;
      if (!hoverW || !hoverH) return;
      hoverEl.hidden = false;
      placeHover();
    });
  }

  function placeHover() {
    if (!hoverFor || !hoverW) return;
    const vw = document.documentElement.clientWidth, vh = innerHeight;   // the viewer, minus its scrollbar
    // The file's own pixels, or the viewer's height if that's smaller; a very wide picture also fits the width.
    const scale = Math.min(1 / (window.devicePixelRatio || 1), vh / hoverH, vw / hoverW);
    const w = hoverW * scale, ht = hoverH * scale;
    // Beside the pointer if it fits, else on its other side, else as far over as it needs to go.
    let x = mouse.x + 24;
    if (x + w > vw) x = mouse.x - 24 - w >= 0 ? mouse.x - 24 - w : Math.max(0, vw - w);
    const y = Math.max(0, Math.min(mouse.y - ht / 2, vh - ht));
    hoverEl.style.cssText = `left:${x}px;top:${y}px;width:${w}px;height:${ht}px`;
  }

  document.addEventListener('mouseover', (e) => {
    if (!prefs.hoverExpand || !lb.hidden || mode.gallery) return;
    const a = e.target.closest && e.target.closest('a.thumb[data-idx]');
    if (!a || a === hoverFor) return;
    hideHover();
    mouse.x = e.clientX; mouse.y = e.clientY;
    showHover(a);
  });
  document.addEventListener('mouseout', (e) => {
    if (!hoverFor) return;
    const a = e.target.closest && e.target.closest('a.thumb[data-idx]');
    if (a === hoverFor && !(e.relatedTarget && a.contains(e.relatedTarget))) hideHover();
  });
  document.addEventListener('mousemove', (e) => {
    mouse.x = e.clientX; mouse.y = e.clientY;
    if (hoverFor) placeHover();
  }, { passive: true });
  addEventListener('resize', placeHover);

  // ───────────── click to expand in place (the gallery opens the viewer instead) ─────────────
  // Like 4chan: the thumbnail is swapped for the full file, at its own resolution but never wider than the post
  // has room for. Clicking the picture (or "Close" under a video) puts the thumbnail back.

  function expandFile(a, play = true) {
    const m = T && T.media[+a.dataset.idx];
    if (!m || !m.full) { openLightbox(+a.dataset.idx); return; }   // nothing to expand: the viewer says why
    hideHover();
    const video = isVideo(m.p.ext);
    let el;
    if (video) {
      el = h('video', { src: m.full, controls: true, loop: true });
      el.volume = volume;
      el.autoplay = play;
      el.addEventListener('volumechange', () => {
        volume = el.muted ? volume : el.volume;
        try { localStorage.setItem('volume', String(volume)); } catch (e) { }
      });
    } else {
      el = h('img', { src: m.full, alt: '' });
    }
    // The file's own pixels (as on 4chan, one image pixel per screen pixel), capped by the post's width in CSS.
    const dpr = window.devicePixelRatio || 1;
    const size = (w) => { if (w) el.style.width = w / dpr + 'px'; };
    if (m.p.w) size(m.p.w);
    else el.addEventListener(video ? 'loadedmetadata' : 'load', () => size(el.naturalWidth || el.videoWidth), { once: true });
    const box = h('div', { class: 'expanded' }, el,
      video ? h('a', { href: '#', class: 'collapse' }, 'Close') : null);
    box._file = m.fullRel;
    box._thumb = a;
    a.classList.add('is-expanded');
    a.after(box);
  }

  function collapseFile(box) {
    for (const v of box.querySelectorAll('video')) { v.pause(); v.removeAttribute('src'); v.load(); }
    const a = box._thumb;
    box.remove();
    a.classList.remove('is-expanded');
    // A tall picture may have been scrolled past: bring its post (from the header) back into view.
    const top = (a.closest('.pc') || a).getBoundingClientRect().top;
    if (top < bar.getBoundingClientRect().bottom) window.scrollBy(0, top - bar.getBoundingClientRect().bottom - 6);
  }

  // ───────────── clicks ─────────────

  document.addEventListener('click', (e) => {
    if (e.target.closest('#lightbox') || e.target.closest('#bar-tools') || e.target === backBtn) return;
    const ex = e.target.closest('.expanded');
    if (ex) {
      // A video's own controls handle clicks on it; the picture itself, or "Close", shrinks it back.
      if (e.target.tagName === 'IMG' || e.target.classList.contains('collapse')) { e.preventDefault(); collapseFile(ex); }
      return;
    }
    const a = e.target.closest('a, .posterid');
    if (!a) return;
    e.preventDefault();

    if (a.classList.contains('posterid')) {
      const id = a.dataset.id;
      const on = !a.closest('.post').classList.contains('idhl');
      for (const el of T.els) {
        const post = el.querySelector('.post');
        const pid = post.querySelector('.posterid');
        post.classList.toggle('idhl', on && !!pid && pid.dataset.id === id);
      }
      return;
    }
    if (a.classList.contains('thumb')) {
      if (a.closest('#gallery')) openLightbox(+a.dataset.idx); else expandFile(a);
      return;
    }
    if (a.classList.contains('postno')) {
      const text = '>>' + a.dataset.no;
      if (navigator.clipboard) navigator.clipboard.writeText(text).then(() => showToast('Copied ' + text), () => { });
      return;
    }
    if (a.classList.contains('fname')) {
      if (a.dataset.file) send({ type: e.shiftKey ? 'showFile' : 'openFile', path: a.dataset.file });
      return;
    }
    if (a.dataset.thread) {
      send({ type: 'open', board: a.dataset.board, no: +a.dataset.thread, post: a.dataset.post ? +a.dataset.post : null });
      return;
    }
    if (a.dataset.post) { hidePreview(); jumpWithBack(+a.dataset.post); return; }
    if (a.dataset.ext) send({ type: 'external', url: a.dataset.ext });
  });
  document.addEventListener('auxclick', (e) => { if (e.target.closest('a')) e.preventDefault(); });

  // ───────────── keyboard ─────────────

  document.addEventListener('keydown', (e) => {
    if (!lb.hidden) {
      if (e.key === 'Escape') closeLightbox();
      else if (e.key === 'ArrowLeft') stepLightbox(-1);
      else if (e.key === 'ArrowRight') stepLightbox(1);
      else return;
      e.preventDefault();
      return;
    }
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'f') {
      if (!T) return;
      e.preventDefault();
      if (mode.gallery) setGallery(false);
      findEl.focus();
      findEl.select();
      return;
    }
    if (e.target === findEl || e.ctrlKey || e.altKey || e.metaKey) return;
    if (e.key === 'g' || e.key === 'G') { if (T) setGallery(!mode.gallery); }
    else if (e.key === 'n' || e.key === 'N') { if (T && T.firstNew) jumpWithBack(T.firstNew); }
    else if (e.key === 'Backspace') { goBack(); }
    else if (e.key === 'Escape') { if (mode.gallery) setGallery(false); }
    else return;
    e.preventDefault();
  });

  // ───────────── drag & drop: let the app save dropped links ─────────────

  document.addEventListener('dragover', (e) => { e.preventDefault(); e.dataTransfer.dropEffect = 'copy'; });
  document.addEventListener('drop', (e) => {
    e.preventDefault();
    const text = e.dataTransfer.getData('text/uri-list') || e.dataTransfer.getData('text/plain');
    if (text) send({ type: 'drop', text });
  });

  // ───────────── host messages ─────────────

  if (web) {
    web.addEventListener('message', (e) => {
      const m = e.data;
      if (!m || typeof m !== 'object') return;
      if (m.type === 'theme') document.documentElement.dataset.theme = m.theme;
      else if (m.type === 'prefs') { prefs.hoverExpand = !!m.hoverExpand; if (!prefs.hoverExpand) hideHover(); }
      else if (m.type === 'thread') { hideHover(); loadThread(m); }
      else if (m.type === 'clear') { hideHover(); clearThread(); }
      else if (m.type === 'goto') jumpWithBack(m.post);
      else if (m.type === 'lookup') applyLookup(m);
    });
    send({ type: 'ready' });
  }
})();
