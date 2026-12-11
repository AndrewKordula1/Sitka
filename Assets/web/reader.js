/* Sitka — reader.js
 *
 * Plain JavaScript, no build step, no modules. Loaded after jszip.min.js and
 * epub.min.js (classic scripts, in that order) so the global `ePub` is
 * available. The C# host drives the page through
 * window.Sitka.handleMessage(jsonString).
 * window.chrome.webview.postMessage(jsonString); every post is guarded so
 * the page also works in a plain browser for testing.
 *
 * epub.js API surface used here (epub.js 0.3.93, documented API only):
 *   ePub(url), book.ready, book.locations.generate(),
 *   book.locations.percentageFromCfi(cfi), book.navigation,
 *   book.destroy(), book.renderTo(el, options), rendition.display/next/prev,
 *   rendition.currentLocation(), rendition.getContents(),
 *   rendition.themes.register/select, rendition.annotations.highlight/remove,
 *   rendition.on('relocated' | 'selected' | 'rendered'), rendition.destroy().
 * Anything beyond that is plain DOM access inside the rendition iframe
 * (see the find / getText / footnote code), never an invented epub.js call.
 *
 * VERTICAL WRITING: epub.js renders vertical (writing-mode: vertical-rl)
 * content using the content's own CSS; this file deliberately never sets a
 * writing-mode on the book content, and the container is sized 100% x 100%
 * so vertical content paginates horizontally through epub.js itself. In
 * HTML mode, if the converted document is vertical, paginated columns are
 * skipped and the document falls back to scrolled mode (see layoutHtml()).
 */

(function () {
  'use strict';

  /* ------------------------------------------------------------------ */
  /* Messaging                                                           */
  /* ------------------------------------------------------------------ */

  function post(msg) {
    try {
      if (window.chrome && window.chrome.webview &&
          window.chrome.webview.postMessage) {
        window.chrome.webview.postMessage(JSON.stringify(msg));
      }
    } catch (e) { /* host messaging is best-effort */ }
  }

  function postError(message) {
    post({ type: 'error', message: String(message) });
  }

  window.addEventListener('error', function (ev) {
    postError(ev.message || 'Unknown page error');
  });

  /* ------------------------------------------------------------------ */
  /* State                                                               */
  /* ------------------------------------------------------------------ */

  var bookContainer = document.getElementById('book-container');
  var htmlContainer = document.getElementById('html-container');
  var footnotePopup = document.getElementById('footnote-popup');

  var book = null;            // epub.js Book
  var rendition = null;       // epub.js Rendition
  var kind = null;            // 'epub' | 'html' | null
  var currentUrl = '';

  var theme = 'light';
  var fontSettings = { family: 'Georgia', size: 18, lineHeight: 1.6, margin: 40, align: 'justify' };
  var flow = 'paginated';    // 'paginated' | 'scrolled'
  var hyphenation = false;
  // Spread mode for paginated EPUBs: 'single' or 'two' (two-page spread).
  // htmlColumnsPerPage mirrors it for HTML mode (1 or 2 columns per page).
  var spread = 'single';
  var htmlColumnsPerPage = 1;
  // Promise for the current book's location generation (set in openEpub).
  // A seek waits on it instead of regenerating locations.
  var locationsPromise = null;
  // Word counts for the reading-time estimate (250 words/min). totalWords
  // is the whole book; spineWordCounts is [{href, words}] in spine order
  // (EPUB only) so the words left in the current chapter can be derived.
  // 0 means "not counted yet".
  var totalWords = 0;
  var spineWordCounts = [];
  // Whether the current EPUB has finished its first display. While false
  // (book still loading), setLayout/setMode/goTo must NOT call
  // rendition.display(): the pending book.ready handler is the one display
  // that runs, and a second concurrent display clears the first one's
  // views (epub.js display() calls clear() first), leaving a blank page.
  // pendingCfi holds a goTo target that arrived before the first display
  // finished: the book.ready handler consumes it as the display target,
  // or — if it arrived while that display was already rendering — the
  // display's completion handler consumes it as a follow-up jump.
  var epubDisplayed = false;
  var pendingCfi = null;

  // id -> { cfi, color, note } for annotations/highlights
  var highlights = {};

  // HTML-mode pagination state
  var htmlPage = 0;
  var htmlTotalPages = 1;
  var htmlTitle = '';
  var htmlVertical = false;
  // Deferred restore for HTML mode (the twin of pendingCfi): a goTo
  // that arrives while the fetch is still in flight is remembered and
  // applied once the content is in and pagination is known. Until
  // then reportHtmlLocation stays silent, so a half-loaded book can
  // never report page 1 and overwrite the saved progress in the host.
  var htmlLoaded = false;
  var pendingHtmlLocation = null;
  // Highlights the host re-sends on open that arrive before the HTML
  // content exists to wrap them in; flushed by openHtml.
  var pendingHtmlHighlights = [];

  // Find state (shared shape for EPUB and HTML modes)
  var findState = { query: '', scope: 'book', matches: [], index: -1, root: null, pageKey: '' };

  var readySent = false;
  function sendReady() {
    if (!readySent) { readySent = true; post({ type: 'ready' }); }
  }

  /* ------------------------------------------------------------------ */
  /* Themes (EPUB content rules — the iframe cannot see reader.css, so
   * highlight / find-match classes are registered here too, mirroring
   * reader.css).                                                       */
  /* ------------------------------------------------------------------ */

  var THEME_BASE = {
    light: {
      body: { background: '#ffffff', color: '#1a1a1a' },
      a: { color: '#1a5fb4' },
      'a:link': { color: '#1a5fb4' }
    },
    sepia: {
      body: { background: '#f4ecd8', color: '#433422' },
      a: { color: '#7a4d16' },
      'a:link': { color: '#7a4d16' }
    },
    dark: {
      body: { background: '#1a1a1a', color: '#d6d6d6' },
      a: { color: '#7fb3e8' },
      'a:link': { color: '#7fb3e8' }
    },
    invert: {
      body: { background: '#000000', color: '#ffffff' },
      a: { color: '#9fd0ff' },
      'a:link': { color: '#9fd0ff' },
      img: { filter: 'invert(1) hue-rotate(180deg)' }
    },
    nord: {
      body: { background: '#2e3440', color: '#d8dee9' },
      a: { color: '#88c0d0' },
      'a:link': { color: '#88c0d0' }
    }
  };

  var HIGHLIGHT_RULES = {
    '.hl-yellow': { background: 'rgba(255, 235, 59, 0.55)', color: 'inherit' },
    '.hl-green':  { background: 'rgba(139, 195, 74, 0.55)', color: 'inherit' },
    '.hl-blue':   { background: 'rgba(100, 181, 246, 0.55)', color: 'inherit' },
    '.hl-pink':   { background: 'rgba(244, 143, 177, 0.55)', color: 'inherit' },
    '.hl-orange': { background: 'rgba(255, 167, 38, 0.55)', color: 'inherit' },
    'mark.find-match': { background: '#ff9800', color: '#000000' },
    'mark.find-match.current': { background: '#ff5722', color: '#ffffff' }
  };

  function highlightClass(color) {
    var c = (color || 'yellow').toLowerCase();
    if (['yellow', 'green', 'blue', 'pink', 'orange'].indexOf(c) === -1) c = 'yellow';
    return 'hl-' + c;
  }

  // Merge the base theme with the current font / hyphenation settings and
  // (re-)register + select it. Uses only themes.register/select.
  function applyEpubTheme() {
    if (!rendition) return;
    var t = (theme || 'light').toLowerCase();
    theme = t;
    var base = THEME_BASE[t] || THEME_BASE.light;
    var rules = {};
    var key;
    for (key in base) { rules[key] = copyObj(base[key]); }
    for (key in HIGHLIGHT_RULES) { rules[key] = copyObj(HIGHLIGHT_RULES[key]); }
    // epub.js appends each registration's rules to the one theme sheet
    // and never removes earlier ones (see the register call below), so
    // a property only one theme sets would survive every later switch:
    // invert is the only theme with an img rule, and its filter stayed
    // applied after switching back to light. A theme that sets no img
    // rule gets an explicit 'none', appended after — and so overriding
    // — any earlier invert rule.
    if (!rules.img) { rules.img = { filter: 'none' }; }
    var body = rules.body || {};
    body['font-family'] = fontSettings.family;
    body['font-size'] = fontSettings.size + 'px';
    body['line-height'] = String(fontSettings.lineHeight);
    body['text-align'] = fontSettings.align || 'justify';
    body['padding-left'] = fontSettings.margin + 'px';
    body['padding-right'] = fontSettings.margin + 'px';
    body['hyphens'] = hyphenation ? 'auto' : 'manual';
    body['-webkit-hyphens'] = hyphenation ? 'auto' : 'manual';
    rules.body = body;
    // Force the chosen family onto every element, not just the body.
    // The book's own stylesheet usually sets font-family on p/div/etc.,
    // and that beats the body's inherited font (and the override below,
    // which only sets it on the body) — which is why only the chapter
    // title, which carries no font of its own, was changing. The
    // '!important' is part of the value string; epub.js inserts it
    // verbatim into the rule. Code keeps a monospace face.
    rules['body *'] = { 'font-family': fontSettings.family + ' !important' };
    rules['code, pre, kbd, samp, var'] = { 'font-family': 'monospace !important' };
    try {
      // One fixed epub.js theme name, not one per theme. epub.js gives
      // each theme name its own <style> element (epubjs-inserted-css-<name>)
      // and select() never removes the old one; re-registering only
      // appends rules via insertRule. So with a name per theme, the
      // last-created theme's rules always win — dark applied, but
      // switching back to light appended light rules to the earlier
      // light element while dark's later element still won, and the
      // page stayed dark. A single name means the newest rules are
      // always appended last in the same sheet, so they win either way.
      rendition.themes.register('reader', rules);
      rendition.themes.select('reader');
      // Live font size / family. The body rules above do not reliably
      // override the book's own element styles, so apply epub.js's
      // built-in overrides too (with priority, so they win). This is
      // what makes dragging the font-size slider grow and shrink the
      // text immediately, and it persists across sections.
      if (rendition.themes.override) {
        rendition.themes.override('font-size', fontSettings.size + 'px', true);
        rendition.themes.override('font-family', fontSettings.family, true);
      } else {
        if (rendition.themes.fontSize) rendition.themes.fontSize(fontSettings.size + 'px');
        if (rendition.themes.font) rendition.themes.font(fontSettings.family);
      }
    } catch (e) { /* a theme failing must not kill the book */ }
  }

  function copyObj(o) {
    var out = {}, k;
    for (k in o) { out[k] = o[k]; }
    return out;
  }

  function applyPageTheme() {
    document.body.setAttribute('data-theme', theme);
  }

  function applyHtmlThemeAndFont() {
    applyPageTheme();
    htmlContainer.style.fontFamily = fontSettings.family;
    htmlContainer.style.fontSize = fontSettings.size + 'px';
    htmlContainer.style.lineHeight = String(fontSettings.lineHeight);
    htmlContainer.style.textAlign = fontSettings.align || 'justify';
    htmlContainer.style.hyphens = hyphenation ? 'auto' : 'manual';
    htmlContainer.style.webkitHyphens = hyphenation ? 'auto' : 'manual';
    // Force the chosen family onto every element, as in the EPUB theme.
    // A MOBI's own HTML is passed through verbatim and can set
    // font-family on its paragraphs, which would otherwise beat the
    // container's inherited font — the same cause as the EPUB
    // title-only bug. (FB2 does not set element fonts, so it worked
    // already; this makes MOBI behave the same way.)
    ensureHtmlFontStyle();
    layoutHtml();
  }

  // One <style> in the page head forcing the chosen family onto the
  // whole HTML-mode book. Kept as a single element and rewritten on
  // each apply, so switching fonts cannot stack up the way the old
  // per-theme epub.js styles did.
  var htmlFontStyle = null;
  function ensureHtmlFontStyle() {
    if (!htmlFontStyle) {
      htmlFontStyle = document.getElementById('sitka-html-font');
      if (!htmlFontStyle) {
        htmlFontStyle = document.createElement('style');
        htmlFontStyle.id = 'sitka-html-font';
        document.head.appendChild(htmlFontStyle);
      }
    }
    var fam = fontSettings.family;
    htmlFontStyle.textContent =
      '#html-container, #html-container * { font-family: ' + fam + ' !important; }\n' +
      '#html-container code, #html-container pre, #html-container kbd, #html-container samp, #html-container var { font-family: monospace !important; }';
  }

  /* ------------------------------------------------------------------ */
  /* Wheel / trackpad scrolling turns pages (paginated mode only).       */
  /* In scrolled mode the wheel scrolls natively, so this does nothing.  */
  /* ------------------------------------------------------------------ */

  var wheelAccum = 0;
  var lastWheelTurn = 0;
  var WHEEL_THRESHOLD = 80;  // px of accumulated scroll per page turn
  var WHEEL_MIN_MS = 150;    // min ms between page turns

  // Turn one page. dir: 1 = next, -1 = prev.
  function turnPage(dir) {
    if (kind === 'epub') {
      if (!rendition) return;
      if (dir > 0) rendition.next();
      else rendition.prev();
    } else if (kind === 'html') {
      if (flow === 'paginated' && !htmlVertical) {
        if (dir > 0) {
          if (htmlPage < htmlTotalPages - 1) { htmlPage++; applyHtmlPage(); reportHtmlLocation(); }
        } else {
          if (htmlPage > 0) { htmlPage--; applyHtmlPage(); reportHtmlLocation(); }
        }
      } else {
        htmlContainer.scrollTop += dir * htmlContainer.clientHeight * 0.9;
      }
    }
  }

  // Normalise a wheel delta to pixels (deltaMode 1 = lines, 2 = pages).
  function wheelDeltaPx(ev) {
    var d = Math.abs(ev.deltaY) >= Math.abs(ev.deltaX) ? ev.deltaY : ev.deltaX;
    if (ev.deltaMode === 1) d *= 40;
    else if (ev.deltaMode === 2) d *= 800;
    return d;
  }

  function onWheelTurnPage(ev) {
    if (flow !== 'paginated' || !kind) return;
    var d = wheelDeltaPx(ev);
    if (d === 0) return;
    ev.preventDefault();
    wheelAccum += d;
    var now = Date.now();
    if (Math.abs(wheelAccum) >= WHEEL_THRESHOLD && now - lastWheelTurn >= WHEEL_MIN_MS) {
      var dir = wheelAccum > 0 ? 1 : -1;
      wheelAccum = 0;
      lastWheelTurn = now;
      turnPage(dir);
    }
  }

  /* ------------------------------------------------------------------ */
  /* EPUB                                                                */
  /* ------------------------------------------------------------------ */

  function destroyEpub() {
    if (rendition) {
      try { rendition.destroy(); } catch (e) {}
      rendition = null;
    }
    if (book) {
      try { book.destroy(); } catch (e) {}
      book = null;
    }
    highlights = {};
    clearFind();
  }

  function openEpub(url, startCfi) {
    destroyEpub();
    kind = 'epub';
    currentUrl = url;
    totalWords = 0;
    spineWordCounts = [];
    epubDisplayed = false;
    pendingCfi = null;
    htmlContainer.hidden = true;
    htmlContainer.innerHTML = '';
    bookContainer.hidden = false;
    bookContainer.innerHTML = '';

    if (typeof ePub !== 'function') {
      postError('epub.js failed to load (global ePub is missing)');
      return;
    }

    try {
      book = ePub(url);
    } catch (e) {
      postError('Could not open EPUB: ' + e.message);
      return;
    }

    rendition = book.renderTo(bookContainer, {
      flow: flow,
      width: '100%',
      height: '100%'
    });

    applyPageTheme();
    applyEpubTheme();
    applySpread();

    rendition.on('relocated', function () { reportEpubLocation(); });

    rendition.on('selected', function (cfiRange, contents) {
      var text = '';
      try { text = contents.window.getSelection().toString(); } catch (e) {}
      if (text) post({ type: 'selection', text: text, cfi: cfiRange });
    });

    // Per-section DOM hooks: footnote links + a selection fallback.
    rendition.on('rendered', function () {
      attachSectionListeners();
      applyEpubTheme();
    });

    book.ready.then(function () {
      // Location generation is best-effort: progress falls back to the
      // rendition's own percentage when locations are not ready. The
      // promise is kept so a seek can wait for it instead of
      // regenerating (see ensureLocations).
      try {
        var p = book.locations.generate(1024);
        if (p && p.then) {
          // Resolve false on failure, never reject: a rejected promise
          // here would poison every later seek, because seekEpub waits
          // on it with .then() and a rejection skips the callback and
          // the spine fallback entirely, so the slider does nothing.
          locationsPromise = p.then(function () { return true; }, function () { return false; });
        } else {
          locationsPromise = Promise.resolve(true);
        }
      } catch (e) { locationsPromise = Promise.resolve(false); }
      // Word counts for the reading-time estimate. Runs in the
      // background; it re-reports the location when it finishes.
      computeEpubWordCounts();
      // A goTo that arrived while the book was loading is the target;
      // otherwise the start CFI (or the beginning when empty). This is
      // the single display call for the open — nothing else displays
      // until epubDisplayed is true (see recreateRendition / goTo).
      var target = pendingCfi ||
        ((startCfi && String(startCfi).length > 0) ? startCfi : undefined);
      pendingCfi = null;
      if (target) target = epubDisplayHref(target) || target;
      return rendition.display(target);
    }).then(function () {
      epubDisplayed = true;
      // A goTo / goToChapter that arrived while this first display was
      // still rendering found epubDisplayed false and stashed its
      // target in pendingCfi — but the book.ready handler above had
      // already read (and cleared) the stash, so without this check
      // nothing would ever consume it and the book would stay on
      // page 1 with no error. Consume it now: jump to it, and report
      // the location only once the jump settles, so the host hears
      // the restored position rather than page 1.
      if (pendingCfi) {
        var lateTarget = epubDisplayHref(pendingCfi) || pendingCfi;
        pendingCfi = null;
        rendition.display(lateTarget).then(function () {
          reportEpubLocation();
        }).catch(function (err) {
          postError('goTo failed: ' + (err && err.message ? err.message : err));
        });
      } else {
        reportEpubLocation();
      }
    }).catch(function (err) {
      postError('Could not display EPUB: ' + (err && err.message ? err.message : err));
    });
  }

  function recreateRendition(keepCfi) {
    if (!book) return;
    var cfi = keepCfi;
    if (!cfi && rendition) {
      try {
        var loc = rendition.currentLocation();
        if (loc && loc.start) cfi = loc.start.cfi;
      } catch (e) {}
    }
    try { rendition.destroy(); } catch (e) {}
    rendition = book.renderTo(bookContainer, {
      flow: flow,
      width: '100%',
      height: '100%'
    });
    applyEpubTheme();
    applySpread();
    rendition.on('relocated', function () { reportEpubLocation(); });
    rendition.on('selected', function (cfiRange, contents) {
      var text = '';
      try { text = contents.window.getSelection().toString(); } catch (e) {}
      if (text) post({ type: 'selection', text: text, cfi: cfiRange });
    });
    rendition.on('rendered', function () {
      attachSectionListeners();
      applyEpubTheme();
    });
    // Only display when the book has already had its first display. If
    // the book is still loading (epubDisplayed false), the pending
    // book.ready handler in openEpub is the display that runs — calling
    // display here as well would race it and blank the page.
    if (epubDisplayed) {
      rendition.display(cfi || undefined).catch(function (err) {
        postError('Could not redisplay EPUB: ' + (err && err.message ? err.message : err));
      });
    }
  }

  function currentEpubCfi() {
    try {
      var loc = rendition.currentLocation();
      if (loc && loc.start) return loc.start.cfi || '';
    } catch (e) {}
    return '';
  }

  // Two-page spread for paginated EPUBs. 'two' forces a spread at any
  // width (min width 1); 'single' uses epub.js's default spread
  // ('auto', min width 800) — two pages side by side on a wide window,
  // one page when narrow — which is how the reader behaved before the
  // Layout option existed. Forcing 'none' for 'single' was a regression:
  // it made a wide window render one very long line-length column.
  function applySpread() {
    if (!rendition) return;
    try {
      if (spread === 'two' && flow === 'paginated') rendition.spread('always', 1);
      else rendition.spread('auto', 800);
    } catch (e) {}
  }

  // Wait until the book's locations are generated (used by a seek).
  // Returns a promise that resolves to true when locations are usable.
  function ensureLocations() {
    if (!book || !book.locations) return Promise.resolve(false);
    // The generation promise first: while it is still pending, the
    // locations array is only partly built, and a seek that uses it
    // maps middle percentages to locations near the beginning (only
    // the first and last entries resolve sanely), so the slider only
    // seemed to reach the beginning or the end. Waiting for generation
    // to finish makes every percentage land where it should.
    if (locationsPromise) return locationsPromise;
    try {
      if (typeof book.locations.length === 'function' && book.locations.length() > 0) {
        return Promise.resolve(true);
      }
    } catch (e) {}
    try {
      var p = book.locations.generate(1024);
      if (p && p.then) {
        // Never reject (see openEpub): resolve false on failure so a
        // seek falls back to the spine item instead of doing nothing.
        locationsPromise = p.then(function () { return true; }, function () { return false; });
        return locationsPromise;
      }
      return Promise.resolve(true);
    } catch (e) { return Promise.resolve(false); }
  }

  // Jump to a progress fraction (0..1) in the current EPUB.
  function seekEpub(progress) {
    if (!book || !rendition || !epubDisplayed) {
      postError('Seek ignored: the book is not ready yet');
      return;
    }
    ensureLocations().then(function (ok) {
      var cfi = null;
      if (ok) {
        try { cfi = book.locations.cfiFromPercentage(progress); } catch (e) {}
      }
      if (cfi) {
        rendition.display(cfi).catch(function (err) {
          postError('Seek failed: ' + (err && err.message ? err.message : err));
        });
      } else {
        // No locations (yet): fall back to the spine item at that fraction.
        try {
          var items = (book.spine && book.spine.items) ? book.spine.items : [];
          if (items.length > 0) {
            var idx = Math.max(0, Math.min(items.length - 1, Math.floor(progress * items.length)));
            var href = items[idx].href || items[idx].url;
            if (href) {
              rendition.display(href).catch(function (err) {
                postError('Seek failed: ' + (err && err.message ? err.message : err));
              });
            } else {
              postError('Seek failed: no chapter at that position');
            }
          } else {
            postError('Seek failed: the book has no chapters to jump to');
          }
        } catch (e) {
          postError('Seek failed: ' + e.message);
        }
      }
    });
  }

  // Jump to a progress fraction (0..1) in the current HTML book.
  function seekHtml(progress) {
    if (flow === 'paginated' && !htmlVertical) {
      htmlPage = Math.max(0, Math.min(htmlTotalPages - 1, Math.round(progress * (htmlTotalPages - 1))));
      applyHtmlPage();
      reportHtmlLocation();
    } else {
      var max = htmlContainer.scrollHeight - htmlContainer.clientHeight;
      htmlContainer.scrollTop = Math.max(0, progress * max);
      reportHtmlLocation();
    }
  }

  function reportEpubLocation() {
    if (!rendition) return;
    var cfi = '', progress = 0, chapterHref = '', chapterTitle = '';
    try {
      var loc = rendition.currentLocation();
      if (loc && loc.start) {
        cfi = loc.start.cfi || '';
        chapterHref = loc.start.href || '';
        if (typeof loc.start.percentage === 'number') progress = loc.start.percentage;
      }
      if ((!progress || progress === 0) && book && book.locations && cfi) {
        try { progress = book.locations.percentageFromCfi(cfi) || 0; } catch (e) {}
      }
      if (progress > 1) progress = progress / 100; // some builds report 0..100
      if (progress < 0) progress = 0;
      if (progress > 1) progress = 1;
    } catch (e) {}
    if (chapterHref && book && book.navigation && typeof book.navigation.get === 'function') {
      try {
        var nav = book.navigation.get(chapterHref);
        if (nav && nav.label) chapterTitle = nav.label;
      } catch (e) {}
    }
    if (!chapterTitle && chapterHref) chapterTitle = chapterHref.split('/').pop();
    post({ type: 'location', cfi: cfi, progress: progress, chapterTitle: chapterTitle, chapterHref: chapterHref, totalWords: totalWords, chapterWordsLeft: epubChapterWordsLeft(progress) });
  }

  function epubContents() {
    try { return rendition ? rendition.getContents() : []; } catch (e) { return []; }
  }

  function epubDocument() {
    var contents = epubContents();
    if (contents.length > 0 && contents[0].document) return contents[0].document;
    return null;
  }

  // The host's TOC hrefs are resolved from the EPUB's zip root, so
  // they can carry the OPF folder as a prefix ("OEBPS/ch1.xhtml#s1"),
  // while epub.js indexes its spine by the OPF-relative href
  // ("ch1.xhtml") and rendition.display() rejects anything else with
  // "No Section Found". Rewrite an incoming href into the spine's own
  // form: try it as-is (CFIs and already-matching hrefs pass through),
  // then with leading path segments stripped one at a time. Returns
  // the href to display, or null when no spine section matches at all.
  function epubDisplayHref(href) {
    if (!href || typeof href !== 'string') return null;
    if (!book || !book.spine || typeof book.spine.get !== 'function') return href;
    try {
      if (book.spine.get(href)) return href;
      var hash = href.indexOf('#');
      var file = hash >= 0 ? href.slice(0, hash) : href;
      var fragment = hash >= 0 ? href.slice(hash) : '';
      var parts = file.split('/');
      for (var i = 1; i < parts.length; i++) {
        var candidate = parts.slice(i).join('/');
        if (book.spine.get(candidate)) return candidate + fragment;
      }
    } catch (e) { /* fall through to null */ }
    return null;
  }

  /* ---- Per-section listeners: footnote popup + selection fallback ---- */

  function attachSectionListeners() {
    var contents = epubContents();
    contents.forEach(function (contentsObj) {
      var doc = contentsObj.document;
      if (!doc || doc.__erListeners) return;
      doc.__erListeners = true;

      doc.addEventListener('click', function (ev) {
        var link = ev.target && ev.target.closest ? ev.target.closest('a[href^="#"]') : null;
        if (!link) return;
        var id = link.getAttribute('href').slice(1);
        if (!id) return;
        var targetEl = doc.getElementById(id);
        if (!targetEl) return; // not a same-chapter footnote; let it navigate
        ev.preventDefault();
        ev.stopPropagation();
        showFootnotePopup(targetEl.textContent || '', ev, contentsObj);
      });

      // Fallback for selections the 'selected' event misses.
      doc.addEventListener('mouseup', function () {
        setTimeout(function () {
          var sel = null;
          try { sel = contentsObj.window.getSelection(); } catch (e) {}
          if (sel && sel.toString()) {
            post({ type: 'selection', text: sel.toString(), cfi: currentEpubCfi() });
          }
        }, 0);
      });

      // Wheel / trackpad scroll turns pages in paginated mode. The
      // iframe has its own document, so the parent page's wheel listener
      // never sees these events — each section needs its own.
      // { passive: false } so preventDefault() actually stops the scroll.
      doc.addEventListener('wheel', onWheelTurnPage, { passive: false });
    });
  }

  function showFootnotePopup(text, ev, contentsObj) {
    var clean = String(text).replace(/\s+/g, ' ').trim();
    if (clean.length > 1000) clean = clean.slice(0, 1000) + '…';
    footnotePopup.textContent = clean;
    footnotePopup.hidden = false;
    var x = 20, y = 20;
    try {
      var iframe = contentsObj.document.defaultView.frameElement ||
        bookContainer.querySelector('iframe');
      var rect = iframe ? iframe.getBoundingClientRect() : { left: 0, top: 0 };
      x = rect.left + (ev.clientX || 0);
      y = rect.top + (ev.clientY || 0) + 14;
    } catch (e) {}
    x = Math.max(8, Math.min(x, window.innerWidth - 220));
    y = Math.max(8, Math.min(y, window.innerHeight - 120));
    footnotePopup.style.left = x + 'px';
    footnotePopup.style.top = y + 'px';
  }

  function hideFootnotePopup() { footnotePopup.hidden = true; }

  document.addEventListener('click', function (ev) {
    if (!footnotePopup.hidden && !footnotePopup.contains(ev.target)) hideFootnotePopup();
  });
  // Keyboard shortcuts while the reader page has focus. The host's XAML
  // KeyboardAccelerators do not fire then (the WebView2 is a separate
  // window that handles keys itself), so the page posts them and the host
  // performs the same actions. Escape hides the footnote popup when one
  // is open; otherwise it is posted to the host, so Escape can exit
  // fullscreen — without this post the host never sees Escape while the
  // page has focus, and Escape does nothing. Closing the find box is the
  // host's job when the find box has focus.
  document.addEventListener('keydown', function (ev) {
    if (ev.key === 'Escape') {
      if (!footnotePopup.hidden) { hideFootnotePopup(); return; }
      post({ type: 'shortcut', action: 'escape' });
      return;
    }
    var t = ev.target;
    if (t && (t.tagName === 'INPUT' || t.tagName === 'TEXTAREA' || t.isContentEditable)) return;
    if (ev.ctrlKey && !ev.repeat && !ev.altKey && !ev.metaKey && (ev.key === 'f' || ev.key === 'F')) {
      ev.preventDefault();
      post({ type: 'shortcut', action: 'find' });
      return;
    }
    if (ev.ctrlKey && !ev.repeat && !ev.altKey && !ev.metaKey && (ev.key === 'o' || ev.key === 'O')) {
      ev.preventDefault();
      post({ type: 'shortcut', action: 'open' });
      return;
    }
    if (ev.key === 'F3') {
      ev.preventDefault();
      post({ type: 'shortcut', action: ev.shiftKey ? 'findPrev' : 'findNext' });
      return;
    }
    if (ev.key === 'ArrowLeft' || ev.key === 'PageUp') {
      ev.preventDefault();
      post({ type: 'shortcut', action: 'prev' });
      return;
    }
    if (ev.key === 'ArrowRight' || ev.key === 'PageDown') {
      ev.preventDefault();
      post({ type: 'shortcut', action: 'next' });
      return;
    }
  });

  /* ------------------------------------------------------------------ */
  /* HTML mode                                                           */
  /* ------------------------------------------------------------------ */

  function openHtml(url) {
    destroyEpub();
    kind = 'html';
    currentUrl = url;
    totalWords = 0;
    spineWordCounts = [];
    htmlPage = 0;
    htmlTotalPages = 1;
    htmlTitle = '';
    htmlLoaded = false;
    pendingHtmlLocation = null;
    pendingHtmlHighlights = [];
    bookContainer.hidden = true;
    bookContainer.innerHTML = '';
    htmlContainer.hidden = false;
    applyPageTheme();

    fetch(url).then(function (resp) {
      if (!resp.ok) throw new Error('HTTP ' + resp.status + ' loading ' + url);
      return resp.text();
    }).then(function (htmlText) {
      // Extract a title for location reports before injecting.
      var titleMatch = htmlText.match(/<title[^>]*>([^<]*)<\/title>/i);
      var h1Match = htmlText.match(/<h1[^>]*>([^<]*)<\/h1>/i);
      htmlTitle = (titleMatch && titleMatch[1].trim()) ||
        (h1Match && h1Match[1].trim()) || '';

      // Pull the <body> content out when present so the converted file's
      // own <html>/<head> wrapper does not nest inside our page.
      var bodyMatch = htmlText.match(/<body[^>]*>([\s\S]*)<\/body>/i);
      var inner = bodyMatch ? bodyMatch[1] : htmlText;

      htmlContainer.innerHTML = inner;

      // Rewrite relative resource/link URLs against the book URL, since
      // this page lives at /web/reader.html while the book lives at /book/.
      // (new URL() needs an absolute base, so the origin is prepended.)
      var base = window.location.origin + url;
      htmlContainer.querySelectorAll('img[src], link[href], script[src]').forEach(function (el) {
        var attr = el.hasAttribute('src') ? 'src' : 'href';
        var val = el.getAttribute(attr);
        if (val && !/^(https?:|data:|blob:|#|\/\/)/i.test(val)) {
          try { el.setAttribute(attr, new URL(val, base).href); } catch (e) {}
        }
      });
      htmlContainer.querySelectorAll('a[href]').forEach(function (a) {
        var val = a.getAttribute('href');
        if (val && !/^#/.test(val) && !/^(https?:|mailto:|data:)/i.test(val)) {
          try { a.setAttribute('href', new URL(val, base).href); } catch (e) {}
        }
      });

      // Vertical writing: do not force a horizontal mode; fall back to
      // scrolled layout (CSS columns do not paginate vertical text sanely).
      var computed = window.getComputedStyle(htmlContainer);
      var first = htmlContainer.firstElementChild;
      var wm = first ? window.getComputedStyle(first).writingMode : computed.writingMode;
      htmlVertical = (wm === 'vertical-rl' || wm === 'vertical-lr');

      applyHtmlThemeAndFont();
      attachHtmlListeners();
      htmlPage = 0;
      // Word count for the reading-time estimate (the whole document).
      totalWords = countWordsInText(htmlContainer.textContent || '');
      spineWordCounts = [];
      // The content is in and pagination is known: from here on,
      // location reports are real.
      htmlLoaded = true;
      // Highlights re-sent by the host on open that arrived while the
      // fetch was in flight (their ranges need the loaded DOM).
      if (pendingHtmlHighlights.length) {
        var queuedHighlights = pendingHtmlHighlights;
        pendingHtmlHighlights = [];
        queuedHighlights.forEach(function (h) {
          addHighlight(h.id, h.cfi, h.color, h.note);
        });
      }
      applyHtmlPage();
      // Apply the deferred restore target before the first location
      // report, so the report carries the restored position (B1).
      if (pendingHtmlLocation) {
        var restoreTarget = pendingHtmlLocation;
        pendingHtmlLocation = null;
        applyHtmlLocation(restoreTarget);
      }
      reportHtmlLocation();
    }).catch(function (err) {
      postError('Could not load HTML book: ' + (err && err.message ? err.message : err));
    });
  }

  function htmlContentWidth() {
    return htmlContainer.clientWidth;
  }

  function htmlPageWidth() {
    // One column plus its gap: column-width = content width minus margins.
    // Two-page spread: two narrower columns fit side by side, so each
    // column is half the content width (minus one gap between them).
    var margin = fontSettings.margin || 0;
    var w = Math.max(50, htmlContentWidth() - margin * 2);
    var gap = margin * 2;
    if (htmlColumnsPerPage === 2) {
      var col = Math.max(50, (w - gap) / 2);
      return { column: col, gap: gap, step: col + gap };
    }
    return { column: w, gap: gap, step: w + gap };
  }

  // (Re)compute pagination for the current mode and clamp the page.
  function layoutHtml() {
    if (kind !== 'html') return;
    htmlContainer.classList.remove('paginated', 'scrolled');
    if (flow === 'paginated' && !htmlVertical) {
      var dims = htmlPageWidth();
      htmlContainer.classList.add('paginated');
      htmlContainer.style.columnWidth = dims.column + 'px';
      htmlContainer.style.columnGap = dims.gap + 'px';
      htmlContainer.style.overflow = 'hidden';
      // Columns are counted first, then grouped into spreads: in two-page
      // mode htmlPage/htmlTotalPages count spreads, not single columns.
      var cols = Math.max(1, Math.ceil(
        (htmlContainer.scrollWidth + dims.gap) / dims.step - 1e-6));
      htmlTotalPages = Math.max(1, Math.ceil(cols / htmlColumnsPerPage));
      if (htmlPage >= htmlTotalPages) htmlPage = htmlTotalPages - 1;
      htmlContainer.scrollLeft = htmlPage * dims.step * htmlColumnsPerPage;
      htmlContainer.scrollTop = 0;
    } else {
      htmlContainer.classList.add('scrolled');
      htmlContainer.style.columnWidth = '';
      htmlContainer.style.columnGap = '';
      htmlContainer.style.overflowY = 'auto';
      htmlTotalPages = 1;
    }
  }

  function applyHtmlPage() {
    if (flow === 'paginated' && !htmlVertical) {
      var dims = htmlPageWidth();
      htmlPage = Math.max(0, Math.min(htmlPage, htmlTotalPages - 1));
      // A spread is htmlColumnsPerPage columns wide.
      htmlContainer.scrollLeft = htmlPage * dims.step * htmlColumnsPerPage;
    }
  }

  // Jump to an HTML location string — "html:page-N/M" (paginated) or
  // "html:scroll-NNN" (scrolled, NNN = progress x 1000) — in whichever
  // flow is active. A location made in the other flow lands at the
  // equivalent fraction, so bookmarks restore in both layouts (F7).
  // Returns true when the shape was recognised.
  function applyHtmlLocation(cfi) {
    var pm = /^html:page-(\d+)\/(\d+)$/.exec(cfi);
    if (pm) {
      if (flow === 'paginated' && !htmlVertical) {
        htmlPage = parseInt(pm[1], 10) - 1;
        applyHtmlPage();
      } else {
        var total = parseInt(pm[2], 10);
        var frac = total > 1 ? (parseInt(pm[1], 10) - 1) / (total - 1) : 0;
        var max = htmlContainer.scrollHeight - htmlContainer.clientHeight;
        htmlContainer.scrollTop = Math.max(0, frac * max);
      }
      return true;
    }
    var sm = /^html:scroll-(\d+)$/.exec(cfi);
    if (sm) {
      var sfrac = parseInt(sm[1], 10) / 1000;
      if (flow === 'paginated' && !htmlVertical) {
        htmlPage = Math.max(0, Math.min(htmlTotalPages - 1,
          Math.round(sfrac * (htmlTotalPages - 1))));
        applyHtmlPage();
      } else {
        var smax = htmlContainer.scrollHeight - htmlContainer.clientHeight;
        htmlContainer.scrollTop = Math.max(0, sfrac * smax);
      }
      return true;
    }
    return false;
  }

  function htmlProgress() {
    if (flow === 'paginated' && !htmlVertical) {
      if (htmlTotalPages <= 1) return 0;
      return htmlPage / (htmlTotalPages - 1);
    }
    var max = htmlContainer.scrollHeight - htmlContainer.clientHeight;
    if (max <= 0) return 0;
    return htmlContainer.scrollTop / max;
  }

  function reportHtmlLocation() {
    if (kind !== 'html') return;
    // Nothing real can be reported before the content has loaded:
    // pagination is still 1 page and the position is still the start,
    // and the host saves every report — a report now would erase the
    // book's saved progress. openHtml reports once it has loaded.
    if (!htmlLoaded) return;
    var cfi, progress = htmlProgress();
    if (flow === 'paginated' && !htmlVertical) {
      cfi = 'html:page-' + (htmlPage + 1) + '/' + htmlTotalPages;
    } else {
      cfi = 'html:scroll-' + Math.round(progress * 1000);
    }
    post({
      type: 'location',
      cfi: cfi,
      progress: progress,
      chapterTitle: htmlTitle,
      chapterHref: currentUrl,
      totalWords: totalWords,
      // An HTML book is a single document, so the chapter is the book.
      chapterWordsLeft: totalWords > 0 ? Math.round(totalWords * (1 - progress)) : -1
    });
  }

  var htmlScrollTimer = null;
  function attachHtmlListeners() {
    if (htmlContainer.__erListeners) return;
    htmlContainer.__erListeners = true;

    htmlContainer.addEventListener('scroll', function () {
      if (flow !== 'scrolled' && !htmlVertical) return;
      if (htmlScrollTimer) clearTimeout(htmlScrollTimer);
      htmlScrollTimer = setTimeout(reportHtmlLocation, 150);
    });

    htmlContainer.addEventListener('mouseup', function () {
      setTimeout(function () {
        var sel = window.getSelection();
        if (!sel || sel.rangeCount === 0 || sel.isCollapsed) return;
        var range = sel.getRangeAt(0);
        if (!htmlContainer.contains(range.commonAncestorContainer)) return;
        var text = sel.toString();
        if (!text) return;
        var offsets = charOffsetsForRange(htmlContainer, range);
        post({
          type: 'selection',
          text: text,
          cfi: 'html:char-' + offsets.start + '-' + offsets.end
        });
      }, 0);
    });

    // Clicking a highlight reports it (delegated; marks are added later).
    htmlContainer.addEventListener('click', function (ev) {
      var mark = ev.target && ev.target.closest ? ev.target.closest('mark[data-highlight-id]') : null;
      if (mark) {
        post({ type: 'highlightClicked', id: mark.getAttribute('data-highlight-id') });
      }
    });
  }

  window.addEventListener('resize', function () {
    if (kind === 'html') { layoutHtml(); applyHtmlPage(); }
  });

  /* ------------------------------------------------------------------ */
  /* Shared DOM helpers: text-node walking, find, char offsets           */
  /* ------------------------------------------------------------------ */

  function textNodesUnder(root) {
    var nodes = [];
    var walker = root.ownerDocument.createTreeWalker(
      root, NodeFilter.SHOW_TEXT,
      { acceptNode: function (node) {
          if (!node.nodeValue || !node.nodeValue.trim()) return NodeFilter.FILTER_REJECT;
          var parent = node.parentElement;
          if (parent && (parent.tagName === 'SCRIPT' || parent.tagName === 'STYLE')) {
            return NodeFilter.FILTER_REJECT;
          }
          return NodeFilter.FILTER_ACCEPT;
        } });
    var n;
    while ((n = walker.nextNode())) nodes.push(n);
    return nodes;
  }

  function unwrapMarks(root, selector) {
    if (!root) return;
    var marks = root.querySelectorAll(selector);
    marks.forEach(function (mark) {
      var parent = mark.parentNode;
      if (!parent) return;
      while (mark.firstChild) parent.insertBefore(mark.firstChild, mark);
      parent.removeChild(mark);
    });
    if (root.normalize) root.normalize();
  }

  function clearFind() {
    if (findState.root) {
      unwrapMarks(findState.root, 'mark.find-match');
    }
    findState = { query: '', scope: 'book', matches: [], index: -1, root: null, pageKey: '' };
  }

  // Wrap every case-insensitive occurrence of query in the given text
  // nodes with <mark class="find-match">. Returns the mark elements.
  function markMatchesInNodes(nodes, query) {
    var lower = query.toLowerCase();
    var matches = [];
    nodes.forEach(function (node) {
      var text = node.nodeValue;
      var searchFrom = 0;
      // Work on a live node: after each split the remainder is a new node.
      var current = node;
      var offsetInOriginal = 0;
      while (true) {
        var idx = current.nodeValue.toLowerCase().indexOf(lower, searchFrom);
        if (idx === -1) break;
        // Split before the match, then after it, and wrap the middle.
        var before = current.splitText(idx);
        var after = before.splitText(query.length);
        var mark = current.ownerDocument.createElement('mark');
        mark.className = 'find-match';
        mark.textContent = before.nodeValue;
        before.parentNode.replaceChild(mark, before);
        matches.push(mark);
        // Continue searching in `after`; adjust for the consumed text.
        offsetInOriginal += idx + query.length;
        current = after;
        searchFrom = 0;
        if (!current.nodeValue) break;
      }
    });
    return matches;
  }

  // Wrap every case-insensitive occurrence of query in root's text nodes
  // with <mark class="find-match">. Returns the list of mark elements.
  function markMatches(root, query) {
    return markMatchesInNodes(textNodesUnder(root), query);
  }

  function activateMatch(i) {
    findState.matches.forEach(function (m) { m.classList.remove('current'); });
    if (findState.matches.length === 0) return;
    findState.index = ((i % findState.matches.length) + findState.matches.length) %
      findState.matches.length;
    var mark = findState.matches[findState.index];
    mark.classList.add('current');
    jumpToMark(mark);
  }

  function setCurrentMatch(i) {
    activateMatch(i);
    post({ type: 'findResult', count: findState.matches.length, index: findState.index });
  }

  function jumpToMark(mark) {
    if (kind === 'epub' && rendition) {
      // Best effort: turn to the CFI of the match when the rendition can
      // compute one (Contents.cfiFromRange), otherwise scroll it into view
      // inside the section iframe.
      var jumped = false;
      try {
        var contents = epubContents();
        for (var i = 0; i < contents.length; i++) {
          var c = contents[i];
          if (c.document && c.document.contains(mark) &&
              typeof c.cfiFromRange === 'function') {
            var range = c.document.createRange();
            range.selectNode(mark);
            var cfi = c.cfiFromRange(range);
            if (cfi) { rendition.display(cfi); jumped = true; }
            break;
          }
        }
      } catch (e) { jumped = false; }
      if (!jumped) {
        try { mark.scrollIntoView({ block: 'start' }); } catch (e) {}
      }
    } else if (kind === 'html') {
      if (flow === 'paginated' && !htmlVertical) {
        var dims = htmlPageWidth();
        var containerRect = htmlContainer.getBoundingClientRect();
        var rect = mark.getBoundingClientRect();
        var x = rect.left - containerRect.left + htmlContainer.scrollLeft;
        htmlPage = Math.max(0, Math.min(htmlTotalPages - 1,
          Math.floor(x / dims.step / htmlColumnsPerPage)));
        applyHtmlPage();
      } else {
        try { mark.scrollIntoView({ block: 'center' }); } catch (e) {}
      }
    }
  }

  /* ------------------------------------------------------------------ */
  /* Find, scoped: whole book / chapter / current page                   */
  /* ------------------------------------------------------------------ */

  var findToken = 0;
  var bookSearch = { query: '', hits: [], total: 0, hitIdx: -1, matchIdx: -1 };

  function htmlToText(html) {
    try {
      var doc = new DOMParser().parseFromString(html, 'text/html');
      return doc.body ? (doc.body.textContent || '') : '';
    } catch (e) {
      return html.replace(/<[^>]+>/g, ' ');
    }
  }

  function countOccurrences(text, lower) {
    var n = 0, idx = 0;
    if (!lower) return 0;
    while (true) {
      idx = text.indexOf(lower, idx);
      if (idx === -1) break;
      n++;
      idx += lower.length;
    }
    return n;
  }

  // Scan every spine section for the query (EPUB, whole-book scope).
  // Returns { hits: [{spineIndex, href, url, count}], total }.
  async function scanBookFor(query) {
    var lower = query.toLowerCase();
    var hits = [];
    var total = 0;
    var items = (book && book.spine && book.spine.items) ? book.spine.items : [];
    for (var i = 0; i < items.length; i++) {
      var item = items[i];
      var url = item.url || item.href;
      if (!url) continue;
      try {
        var resp = await fetch(url);
        if (!resp.ok) continue;
        var html = await resp.text();
        var count = countOccurrences(htmlToText(html).toLowerCase(), lower);
        if (count > 0) {
          hits.push({
            spineIndex: (item.index != null ? item.index : i),
            href: item.href,
            url: url,
            count: count
          });
          total += count;
        }
      } catch (e) { /* a section that cannot be read is skipped */ }
    }
    return { hits: hits, total: total };
  }

  function currentSpineIndex() {
    try {
      var loc = rendition && rendition.currentLocation();
      if (loc && loc.start && loc.start.cfi && book && book.spine) {
        var item = book.spine.get(loc.start.cfi);
        if (item && item.index != null) return item.index;
      }
    } catch (e) {}
    return 0;
  }

  // Words in a plain-text string (words = whitespace-separated tokens).
  function countWordsInText(text) {
    if (!text) return 0;
    var parts = String(text).split(/\s+/);
    var n = 0;
    for (var i = 0; i < parts.length; i++) if (parts[i].length > 0) n++;
    return n;
  }

  // Count the words in every EPUB spine item (same fetch pattern as
  // scanBookFor). Fills totalWords and spineWordCounts, then re-reports
  // the location so C# learns the totals without waiting for a page turn.
  async function computeEpubWordCounts() {
    totalWords = 0;
    spineWordCounts = [];
    var items = (book && book.spine && book.spine.items) ? book.spine.items : [];
    for (var i = 0; i < items.length; i++) {
      var item = items[i];
      var url = item.url || item.href;
      var words = 0;
      if (url) {
        try {
          var resp = await fetch(url);
          if (resp.ok) words = countWordsInText(htmlToText(await resp.text()));
        } catch (e) { /* a section that cannot be read is skipped */ }
      }
      spineWordCounts.push({ href: item.href || '', words: words });
      totalWords += words;
    }
    reportEpubLocation();
  }

  // Words left in the current chapter, from the book progress and the
  // chapter's share of the book's words. -1 when unknown.
  function epubChapterWordsLeft(progress) {
    if (!spineWordCounts.length || totalWords <= 0) return -1;
    var idx = currentSpineIndex();
    if (idx < 0 || idx >= spineWordCounts.length) return -1;
    var before = 0;
    for (var i = 0; i < idx; i++) before += spineWordCounts[i].words;
    var chapterWords = spineWordCounts[idx].words;
    if (chapterWords <= 0) return -1;
    var chapterStart = before / totalWords;
    var chapterEnd = (before + chapterWords) / totalWords;
    if (chapterEnd <= chapterStart) return -1;
    var inChapter = (progress - chapterStart) / (chapterEnd - chapterStart);
    inChapter = Math.max(0, Math.min(1, inChapter));
    return Math.round(chapterWords * (1 - inChapter));
  }

  // Ordinal (0-based) of the current match across the whole book.
  function bookMatchOrdinal() {
    var ord = 0;
    for (var i = 0; i < bookSearch.hitIdx; i++) ord += bookSearch.hits[i].count;
    return ord + bookSearch.matchIdx;
  }

  // Ensure the current section's matches are marked for the whole-book
  // query, then jump to bookSearch.matchIdx within it. The section must
  // already be displayed.
  function showBookMatch() {
    var hit = bookSearch.hits[bookSearch.hitIdx];
    if (!hit) return;
    var doc = epubDocument();
    if (!doc || !doc.body) return;
    var root = doc.body;
    if (findState.root !== root) {
      if (findState.root) unwrapMarks(findState.root, 'mark.find-match');
      findState.root = root;
      findState.matches = markMatches(root, bookSearch.query);
      findState.index = -1;
    }
    if (findState.matches.length === 0) return;
    if (bookSearch.matchIdx >= findState.matches.length)
      bookSearch.matchIdx = findState.matches.length - 1;
    if (bookSearch.matchIdx < 0) bookSearch.matchIdx = 0;
    activateMatch(bookSearch.matchIdx);
    post({ type: 'findResult', count: bookSearch.total, index: bookMatchOrdinal() });
  }

  async function gotoBookMatch() {
    var hit = bookSearch.hits[bookSearch.hitIdx];
    if (!hit) return;
    if (hit.spineIndex !== currentSpineIndex()) {
      try { await rendition.display(hit.href); }
      catch (e) {
        try { await rendition.display(hit.url); } catch (e2) {}
      }
    }
    showBookMatch();
  }

  async function doFindEpubBook(text, direction, token) {
    if (text !== bookSearch.query) {
      bookSearch = { query: text, hits: [], total: 0, hitIdx: -1, matchIdx: -1 };
      var scan = await scanBookFor(text);
      if (token !== findToken) return; // superseded by a newer search
      bookSearch.hits = scan.hits;
      bookSearch.total = scan.total;
    }
    if (bookSearch.total === 0 || bookSearch.hits.length === 0) {
      post({ type: 'findResult', count: 0, index: -1 });
      return;
    }
    var cur = currentSpineIndex();
    if (direction === 'first') {
      var startIdx = -1;
      for (var i = 0; i < bookSearch.hits.length; i++) {
        if (bookSearch.hits[i].spineIndex >= cur) { startIdx = i; break; }
      }
      if (startIdx === -1) startIdx = 0;
      bookSearch.hitIdx = startIdx;
      bookSearch.matchIdx = 0;
    } else if (direction === 'next') {
      if (bookSearch.hitIdx < 0) {
        bookSearch.hitIdx = 0; bookSearch.matchIdx = 0;
      } else {
        var curHit = bookSearch.hits[bookSearch.hitIdx];
        if (bookSearch.matchIdx + 1 < curHit.count) bookSearch.matchIdx++;
        else {
          bookSearch.hitIdx = (bookSearch.hitIdx + 1) % bookSearch.hits.length;
          bookSearch.matchIdx = 0;
        }
      }
    } else { // 'prev'
      if (bookSearch.hitIdx < 0) {
        bookSearch.hitIdx = bookSearch.hits.length - 1;
        bookSearch.matchIdx = bookSearch.hits[bookSearch.hitIdx].count - 1;
      } else if (bookSearch.matchIdx > 0) {
        bookSearch.matchIdx--;
      } else {
        bookSearch.hitIdx = (bookSearch.hitIdx - 1 + bookSearch.hits.length) % bookSearch.hits.length;
        bookSearch.matchIdx = bookSearch.hits[bookSearch.hitIdx].count - 1;
      }
    }
    await gotoBookMatch();
  }

  // Step through the matches already marked in findState.
  function stepInCurrentMarks(direction) {
    if (findState.matches.length === 0) {
      post({ type: 'findResult', count: 0, index: -1 });
      return;
    }
    if (direction === 'first') setCurrentMatch(0);
    else if (direction === 'prev') setCurrentMatch(findState.index - 1);
    else setCurrentMatch(findState.index + 1);
  }

  // (Re)mark matches in `root` (or in `nodes` when given) if the root
  // changed, then step through them.
  function ensureMarksAndStep(root, nodes, text, direction) {
    if (findState.root !== root) {
      if (findState.root) unwrapMarks(findState.root, 'mark.find-match');
      findState.root = root;
      findState.matches = nodes ? markMatchesInNodes(nodes, text) : markMatches(root, text);
      findState.index = -1;
    }
    stepInCurrentMarks(direction);
  }

  function doFindEpubChapter(text, direction) {
    var doc = epubDocument();
    if (!doc || !doc.body) { post({ type: 'findResult', count: 0, index: -1 }); return; }
    ensureMarksAndStep(doc.body, null, text, direction);
  }

  // Text nodes visible in the current EPUB page (the iframe viewport).
  function visibleTextNodesInDoc(doc) {
    if (!doc || !doc.body) return [];
    var vw = doc.documentElement ? doc.documentElement.clientWidth : 0;
    var vh = doc.documentElement ? doc.documentElement.clientHeight : 0;
    var nodes = textNodesUnder(doc.body);
    if (!vw || !vh) return nodes;
    return nodes.filter(function (node) {
      var el = node.parentElement;
      if (!el || !el.getBoundingClientRect) return false;
      var r = el.getBoundingClientRect();
      return r.right > 0 && r.left < vw && r.bottom > 0 && r.top < vh;
    });
  }

  function doFindEpubPage(text, direction) {
    var doc = epubDocument();
    if (!doc || !doc.body) { post({ type: 'findResult', count: 0, index: -1 }); return; }
    var root = doc.body;
    var key = '';
    try {
      var loc = rendition && rendition.currentLocation();
      if (loc && loc.start && loc.start.cfi) key = loc.start.cfi;
    } catch (e) {}
    if (findState.root !== root || findState.pageKey !== key) {
      if (findState.root) unwrapMarks(findState.root, 'mark.find-match');
      findState.root = root;
      findState.pageKey = key;
      findState.matches = markMatchesInNodes(visibleTextNodesInDoc(doc), text);
      findState.index = -1;
    }
    stepInCurrentMarks(direction);
  }

  function doFindHtmlBook(text, direction) {
    ensureMarksAndStep(htmlContainer, null, text, direction);
  }

  // Text nodes visible in the htmlContainer's current page/viewport.
  function visibleTextNodesInHtml() {
    var cr = htmlContainer.getBoundingClientRect();
    return textNodesUnder(htmlContainer).filter(function (node) {
      var el = node.parentElement;
      if (!el || !el.getBoundingClientRect) return false;
      var r = el.getBoundingClientRect();
      return r.right > cr.left && r.left < cr.right && r.bottom > cr.top && r.top < cr.bottom;
    });
  }

  function doFindHtmlPage(text, direction) {
    var key = String(htmlPage);
    if (findState.root !== htmlContainer || findState.pageKey !== key) {
      if (findState.root) unwrapMarks(findState.root, 'mark.find-match');
      findState.root = htmlContainer;
      findState.pageKey = key;
      findState.matches = markMatchesInNodes(visibleTextNodesInHtml(), text);
      findState.index = -1;
    }
    stepInCurrentMarks(direction);
  }

  // The HTML chapter containing the current scroll position: it runs
  // from one h1/h2 heading to the next. Returns { key, nodes }; with no
  // headings the whole document is one chapter.
  function htmlChapterInfo() {
    var headings = htmlContainer.querySelectorAll('h1, h2');
    if (headings.length === 0)
      return { key: 'all', nodes: textNodesUnder(htmlContainer) };
    var scrollTop = htmlContainer.scrollTop;
    var currentHeading = headings[0];
    headings.forEach(function (h) {
      if (h.offsetTop <= scrollTop + 10) currentHeading = h;
    });
    var end = null, found = false;
    headings.forEach(function (h) {
      if (found && !end) end = h;
      if (h === currentHeading) found = true;
    });
    var range = htmlContainer.ownerDocument.createRange();
    range.setStartBefore(currentHeading);
    if (end) range.setEndBefore(end);
    else if (htmlContainer.lastChild) range.setEndAfter(htmlContainer.lastChild);
    else range.selectNodeContents(htmlContainer);
    var nodes = textNodesUnder(htmlContainer).filter(function (node) {
      try { return range.intersectsNode(node); } catch (e) { return true; }
    });
    return { key: 'h' + currentHeading.offsetTop, nodes: nodes };
  }

  function doFindHtmlChapter(text, direction) {
    var info = htmlChapterInfo();
    if (findState.root !== htmlContainer || findState.pageKey !== info.key) {
      if (findState.root) unwrapMarks(findState.root, 'mark.find-match');
      findState.root = htmlContainer;
      findState.pageKey = info.key;
      findState.matches = markMatchesInNodes(info.nodes, text);
      findState.index = -1;
    }
    stepInCurrentMarks(direction);
  }

  async function doFind(text, direction, scope) {
    if (!text) { post({ type: 'findResult', count: 0, index: -1 }); return; }
    direction = direction || 'first';
    scope = scope || 'book';
    var token = ++findToken;
    if (text !== findState.query || scope !== findState.scope) {
      clearFind();
      findState.query = text;
      findState.scope = scope;
      bookSearch = { query: '', hits: [], total: 0, hitIdx: -1, matchIdx: -1 };
    }
    if (kind === 'epub') {
      if (scope === 'book') await doFindEpubBook(text, direction, token);
      else if (scope === 'page') doFindEpubPage(text, direction);
      else doFindEpubChapter(text, direction);
    } else if (kind === 'html') {
      if (scope === 'page') doFindHtmlPage(text, direction);
      else if (scope === 'chapter') doFindHtmlChapter(text, direction);
      else doFindHtmlBook(text, direction);
    } else {
      post({ type: 'findResult', count: 0, index: -1 });
    }
  }

  // Character offsets of a Range within root's textContent.
  function charOffsetsForRange(root, range) {
    var pre = root.ownerDocument.createRange();
    pre.selectNodeContents(root);
    pre.setEnd(range.startContainer, range.startOffset);
    var start = pre.toString().length;
    return { start: start, end: start + range.toString().length };
  }

  // Wrap the character range [start, end) of root's text in an element.
  // Returns the created elements (one per text node fragment).
  function wrapCharRange(root, start, end, tagName, className, attrs) {
    var created = [];
    var pos = 0;
    textNodesUnder(root).forEach(function (node) {
      var nodeStart = pos;
      var nodeEnd = pos + node.nodeValue.length;
      pos = nodeEnd;
      if (nodeEnd <= start || nodeStart >= end) return;
      var from = Math.max(start, nodeStart) - nodeStart;
      var to = Math.min(end, nodeEnd) - nodeStart;
      var target = node;
      if (from > 0) target = target.splitText(from);
      if (to - from < target.nodeValue.length) target.splitText(to - from);
      var el = root.ownerDocument.createElement(tagName);
      el.className = className;
      if (attrs) {
        var k;
        for (k in attrs) el.setAttribute(k, attrs[k]);
      }
      el.textContent = target.nodeValue;
      target.parentNode.replaceChild(el, target);
      created.push(el);
    });
    return created;
  }

  /* ------------------------------------------------------------------ */
  /* Highlights / annotations                                            */
  /* ------------------------------------------------------------------ */

  function addHighlight(id, cfi, color, note) {
    if (!id || !cfi) return;
    var cls = highlightClass(color);
    highlights[id] = { cfi: cfi, color: color || 'yellow', note: note || '' };
    if (kind === 'html' && !htmlLoaded) {
      // The host re-sends saved highlights on open; in HTML mode they
      // can arrive before the fetch completes, when there is no DOM
      // to wrap yet. Queue them; openHtml flushes the queue.
      pendingHtmlHighlights.push({ id: id, cfi: cfi, color: color, note: note });
      return;
    }
    if (kind === 'epub' && rendition) {
      try {
        rendition.annotations.highlight(cfi, {}, function () {
          post({ type: 'highlightClicked', id: id });
        }, cls);
      } catch (e) {
        postError('Could not add highlight: ' + (e && e.message ? e.message : e));
      }
    } else if (kind === 'html') {
      // HTML-mode CFI: "html:char-<start>-<end>".
      var m = /^html:char-(\d+)-(\d+)$/.exec(cfi);
      if (!m) { postError('HTML highlight needs a cfi like html:char-0-10'); return; }
      wrapCharRange(htmlContainer, parseInt(m[1], 10), parseInt(m[2], 10),
        'mark', cls, { 'data-highlight-id': id, title: note || '' });
    }
  }

  function removeHighlight(id) {
    var entry = highlights[id];
    if (!entry) return;
    delete highlights[id];
    if (kind === 'epub' && rendition) {
      try { rendition.annotations.remove(entry.cfi, 'highlight'); } catch (e) {}
    } else if (kind === 'html') {
      var marks = htmlContainer.querySelectorAll(
        'mark[data-highlight-id="' + id.replace(/"/g, '') + '"]');
      marks.forEach(function (mark) {
        var parent = mark.parentNode;
        if (!parent) return;
        while (mark.firstChild) parent.insertBefore(mark.firstChild, mark);
        parent.removeChild(mark);
      });
      if (htmlContainer.normalize) htmlContainer.normalize();
    }
  }

  /* ------------------------------------------------------------------ */
  /* getText / clearSelection                                             */
  /* ------------------------------------------------------------------ */

  function getText() {
    var text = '';
    if (kind === 'epub') {
      var doc = epubDocument();
      if (doc && doc.body) text = doc.body.innerText || doc.body.textContent || '';
    } else if (kind === 'html') {
      // Full container text (the visible-page slice is not separated in
      // paginated mode; the host can page through and call getText again).
      text = htmlContainer.textContent || '';
    }
    post({ type: 'chapterText', text: text });
  }

  function clearSelection() {
    try {
      var sel = window.getSelection();
      if (sel) sel.removeAllRanges();
    } catch (e) {}
    epubContents().forEach(function (c) {
      try {
        var s = c.window.getSelection();
        if (s) s.removeAllRanges();
      } catch (e) {}
    });
  }

  /* ------------------------------------------------------------------ */
  /* handleMessage — the C# -> page protocol                              */
  /* ------------------------------------------------------------------ */

  function handleMessage(jsonString) {
    var msg;
    try {
      msg = typeof jsonString === 'string' ? JSON.parse(jsonString) : jsonString;
    } catch (e) {
      postError('Bad message JSON: ' + e.message);
      return;
    }
    if (!msg || typeof msg.type !== 'string') {
      postError('Message has no type');
      return;
    }

    try {
      switch (msg.type) {
        case 'openEpub':
          openEpub(msg.url, msg.startCfi || '');
          break;

        case 'openHtml':
          openHtml(msg.url);
          break;

        case 'openPdf':
          // The PDF viewer lives on its own page; if C# navigated to
          // pdf.html it handles openPdf there. If this page receives it,
          // redirect the whole view to pdf.html with the file in the query.
          window.location.href = 'pdf.html?file=' + encodeURIComponent(msg.url || '');
          break;

        case 'setTheme':
          if (msg.theme) {
            // C# sends "Light"/"Sepia"/"Dark"/"Invert" (capitalised, from
            // the combo box); the theme table and the page CSS use
            // lowercase keys, so normalise here or nothing matches.
            theme = String(msg.theme).toLowerCase();
            applyPageTheme();
            if (kind === 'epub') applyEpubTheme();
            else if (kind === 'html') applyHtmlThemeAndFont();
          }
          break;

        case 'setFont':
          if (msg.family) fontSettings.family = msg.family;
          if (typeof msg.size === 'number') fontSettings.size = msg.size;
          if (typeof msg.lineHeight === 'number') fontSettings.lineHeight = msg.lineHeight;
          if (typeof msg.margin === 'number') fontSettings.margin = msg.margin;
          if (msg.align) fontSettings.align = msg.align;
          if (kind === 'epub') applyEpubTheme();
          else if (kind === 'html') applyHtmlThemeAndFont();
          break;

        case 'setMode':
          // C# used to send "Paginated"/"Scrolled" (capitalised); accept both.
          var m = String(msg.mode || 'paginated').toLowerCase();
          if (m === 'paginated' || m === 'scrolled') {
            flow = m;
            if (kind === 'epub') {
              var cfi = currentEpubCfi();
              recreateRendition(cfi);
            } else if (kind === 'html') {
              layoutHtml();
              applyHtmlPage();
              reportHtmlLocation();
            }
          }
          break;

        case 'setLayout': {
          // 'single' | 'two' | 'scrolled'. 'scrolled' is the scrolled flow;
          // 'single'/'two' are paginated, one or two pages per spread.
          var lay = String(msg.layout || 'single').toLowerCase();
          if (lay === 'scrolled') {
            spread = 'single';
            htmlColumnsPerPage = 1;
            flow = 'scrolled';
            if (kind === 'epub') {
              var cfi2 = currentEpubCfi();
              recreateRendition(cfi2);
            } else if (kind === 'html') {
              layoutHtml();
              reportHtmlLocation();
            }
          } else if (lay === 'single' || lay === 'two') {
            spread = lay;
            htmlColumnsPerPage = (lay === 'two') ? 2 : 1;
            var wasScrolled = (flow === 'scrolled');
            flow = 'paginated';
            if (kind === 'epub') {
              applySpread();
              if (wasScrolled) {
                var cfi3 = currentEpubCfi();
                recreateRendition(cfi3);
              }
            } else if (kind === 'html') {
              layoutHtml();
              applyHtmlPage();
              reportHtmlLocation();
            }
          }
          break;
        }

        case 'setHyphenation':
          hyphenation = !!msg.enabled;
          if (kind === 'epub') applyEpubTheme();
          else if (kind === 'html') applyHtmlThemeAndFont();
          break;

        case 'goTo':
          if (kind === 'epub' && msg.cfi) {
            if (!epubDisplayed) {
              // Book still loading: remember the target; openEpub's
              // book.ready chain displays it (as the first display's
              // target, or as a follow-up jump from that display's
              // completion handler) instead of racing it here.
              pendingCfi = msg.cfi;
            } else if (rendition) {
              rendition.display(msg.cfi).catch(function (err) {
                postError('goTo failed: ' + (err && err.message ? err.message : err));
              });
            }
          } else if (kind === 'html' && msg.cfi) {
            if (!htmlLoaded) {
              // Book still loading: remember the target; openHtml
              // applies it once the content is in (B1).
              pendingHtmlLocation = msg.cfi;
            } else if (applyHtmlLocation(msg.cfi)) {
              reportHtmlLocation();
            }
          }
          break;

        case 'seek': {
          // Jump to a progress fraction (0..1). Sent by the progress
          // slider when the user releases it. PDF is a separate page
          // (pdf.js) and handles 'seek' itself.
          var p = (typeof msg.progress === 'number') ? msg.progress : 0;
          p = Math.max(0, Math.min(1, p));
          if (kind === 'epub') seekEpub(p);
          else if (kind === 'html') seekHtml(p);
          break;
        }

        case 'next':
          if (kind === 'epub' && rendition) rendition.next();
          else if (kind === 'html') {
            if (flow === 'paginated' && !htmlVertical) {
              if (htmlPage < htmlTotalPages - 1) { htmlPage++; applyHtmlPage(); reportHtmlLocation(); }
            } else {
              htmlContainer.scrollTop += htmlContainer.clientHeight * 0.9;
            }
          }
          break;

        case 'prev':
          if (kind === 'epub' && rendition) rendition.prev();
          else if (kind === 'html') {
            if (flow === 'paginated' && !htmlVertical) {
              if (htmlPage > 0) { htmlPage--; applyHtmlPage(); reportHtmlLocation(); }
            } else {
              htmlContainer.scrollTop -= htmlContainer.clientHeight * 0.9;
            }
          }
          break;

        case 'goToChapter':
          if (kind === 'epub' && msg.href) {
            if (!epubDisplayed) {
              // Same deferral as goTo: the first display is the one
              // that runs; remember the chapter as its target.
              pendingCfi = msg.href;
            } else if (rendition) {
              var chapterTarget = epubDisplayHref(msg.href);
              if (chapterTarget === null) {
                postError('goToChapter failed: No Section Found');
              } else {
                rendition.display(chapterTarget).catch(function (err) {
                  postError('goToChapter failed: ' + (err && err.message ? err.message : err));
                });
              }
            }
          } else if (kind === 'html' && msg.href) {
            var el = htmlContainer.querySelector('[id="' + String(msg.href).replace(/"/g, '') + '"]');
            if (el) {
              if (flow === 'paginated' && !htmlVertical) {
                var dims = htmlPageWidth();
                var containerRect = htmlContainer.getBoundingClientRect();
                var rect = el.getBoundingClientRect();
                var x = rect.left - containerRect.left + htmlContainer.scrollLeft;
                htmlPage = Math.max(0, Math.min(htmlTotalPages - 1, Math.floor(x / dims.step / htmlColumnsPerPage)));
                applyHtmlPage();
              } else {
                el.scrollIntoView();
              }
              reportHtmlLocation();
            }
          }
          break;

        case 'find':
          doFind(msg.text || '', msg.direction || 'first', msg.scope || 'book');
          break;

        case 'addHighlight':
          addHighlight(msg.id, msg.cfi, msg.color, msg.note);
          break;

        case 'removeHighlight':
          removeHighlight(msg.id);
          break;

        case 'getText':
          getText();
          break;

        case 'clearSelection':
          clearSelection();
          break;

        default:
          // Unknown message types are ignored (forward-compatible).
          break;
      }
    } catch (err) {
      postError('handleMessage failed for ' + msg.type + ': ' +
        (err && err.message ? err.message : err));
    }
  }

  window.Sitka = { handleMessage: handleMessage };

  // Wheel / trackpad scroll turns pages in paginated mode (HTML mode).
  // EPUB content lives in iframes, so those sections get their own
  // listener in attachSectionListeners; this one covers the parent page.
  // { passive: false } so preventDefault() actually stops the scroll.
  document.addEventListener('wheel', onWheelTurnPage, { passive: false });

  sendReady();
  window.addEventListener('load', sendReady);
})();
