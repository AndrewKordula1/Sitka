/* Sitka — pdf.js (PDF viewer page, ES module).
 *
 * Uses PDF.js 4.10.38 (pdf.min.mjs, local). The PDF URL comes from the
 * query string (?file=/book/book.pdf) or from an openPdf message via
 * window.Sitka.handleMessage. The C# host may use either route.
 *
 * PDF.js API surface used (PDF.js 4.x, documented API only):
 *   pdfjsLib.getDocument(url).promise, pdf.getPage(n),
 *   page.getViewport({ scale }), page.render({ canvasContext, viewport }),
 *   page.getTextContent(). Replies follow the same message protocol as
 *   reader.js: {"type":"ready"}, {"type":"location","cfi":"page-N",
 *   "progress":page/total,...}, {"type":"chapterText",...},
 *   {"type":"error",...}. Every postMessage is guarded so the page also
 *   works in a plain browser.
 */

import * as pdfjsLib from './pdf.min.mjs';

pdfjsLib.GlobalWorkerOptions.workerSrc = 'pdf.worker.min.mjs';

var canvas = document.getElementById('pdf-canvas');
var container = document.getElementById('pdf-container');
var pageIndicator = document.getElementById('page-indicator');
var zoomLevel = document.getElementById('zoom-level');
var prevButton = document.getElementById('prev-page');
var nextButton = document.getElementById('next-page');
var zoomOutButton = document.getElementById('zoom-out');
var zoomInButton = document.getElementById('zoom-in');

var pdfDoc = null;
var pageNum = 1;
var zoom = 1;               // extra zoom multiplier on top of fit-to-width
var pageRendering = false;
var pendingPageNum = null;
var currentUrl = '';
// A goTo target that arrived before the document loaded (this page
// posts 'ready' immediately, so the host's restore goTo always races
// the load). loadPdf renders it first instead of page 1 (B2).
var pendingPage = null;
// Find state: the page number of every match in the document, in
// order, plus the index of the current one. Cached per query.
var pdfFind = { query: '', pages: [], index: -1 };
var findToken = 0;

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
  postError(ev.message || 'Unknown PDF page error');
});

function reportLocation() {
  if (!pdfDoc) return;
  post({
    type: 'location',
    cfi: 'page-' + pageNum,
    progress: pageNum / pdfDoc.numPages,
    chapterTitle: 'Page ' + pageNum,
    chapterHref: ''
  });
}

function updateChrome() {
  if (pageIndicator) {
    pageIndicator.textContent = pdfDoc
      ? 'Page ' + pageNum + ' / ' + pdfDoc.numPages
      : 'Page — / —';
  }
  if (zoomLevel) zoomLevel.textContent = Math.round(zoom * 100) + '%';
  if (prevButton) prevButton.disabled = !pdfDoc || pageNum <= 1;
  if (nextButton) nextButton.disabled = !pdfDoc || pageNum >= pdfDoc.numPages;
}

function renderPage(num) {
  if (!pdfDoc) return;
  pageRendering = true;
  pageNum = num;
  updateChrome();
  pdfDoc.getPage(num).then(function (page) {
    // Fit to the container width, then apply the zoom multiplier.
    // devicePixelRatio-aware: the backing store is scaled by dpr and the
    // context transform compensates, so the canvas stays sharp on HiDPI.
    var containerWidth = Math.max(50, container.clientWidth - 24); // minus padding
    var unscaled = page.getViewport({ scale: 1 });
    var baseScale = containerWidth / unscaled.width;
    var scale = baseScale * zoom;
    var viewport = page.getViewport({ scale: scale });
    var dpr = window.devicePixelRatio || 1;
    var ctx = canvas.getContext('2d');
    canvas.height = Math.floor(viewport.height * dpr);
    canvas.width = Math.floor(viewport.width * dpr);
    canvas.style.width = Math.floor(viewport.width) + 'px';
    canvas.style.height = Math.floor(viewport.height) + 'px';
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    var renderTask = page.render({ canvasContext: ctx, viewport: viewport });
    return renderTask.promise;
  }).then(function () {
    pageRendering = false;
    updateChrome();
    reportLocation();
    if (pendingPageNum !== null) {
      var next = pendingPageNum;
      pendingPageNum = null;
      renderPage(next);
    }
  }).catch(function (err) {
    pageRendering = false;
    postError('Could not render PDF page ' + num + ': ' +
      (err && err.message ? err.message : err));
  });
}

function queueRenderPage(num) {
  if (!pdfDoc) return;
  num = Math.max(1, Math.min(pdfDoc.numPages, num));
  if (pageRendering) {
    pendingPageNum = num;
  } else {
    renderPage(num);
  }
}

function goToPage(num) { queueRenderPage(num); }
function nextPage() { if (pdfDoc && pageNum < pdfDoc.numPages) queueRenderPage(pageNum + 1); }
function prevPage() { if (pdfDoc && pageNum > 1) queueRenderPage(pageNum - 1); }

function setZoom(newZoom) {
  zoom = Math.max(0.5, Math.min(4, newZoom));
  if (pdfDoc) renderPage(pageNum);
  else updateChrome();
}

function loadPdf(url) {
  if (!url) { postError('openPdf: no URL given'); return; }
  currentUrl = url;
  // On a replacement load, a restore target queued for the previous
  // document must not leak into this one. (On the first load pdfDoc
  // is null, and a queued target is exactly what we want to keep.)
  if (pdfDoc) pendingPage = null;
  var loadingTask = pdfjsLib.getDocument(url);
  loadingTask.promise.then(function (pdf) {
    pdfDoc = pdf;
    pdfFind = { query: '', pages: [], index: -1 };
    // A goTo that arrived while the document was loading is the
    // restore target: render it first, so the first location report
    // carries the restored page instead of page 1 overwriting the
    // saved progress in the host (B2).
    var startPage = pendingPage !== null ? pendingPage : 1;
    pendingPage = null;
    pageNum = startPage;
    updateChrome();
    goToPage(startPage);
  }).catch(function (err) {
    postError('Could not load PDF: ' + (err && err.message ? err.message : err));
  });
}

function getText() {
  if (!pdfDoc) { post({ type: 'chapterText', text: '' }); return; }
  pdfDoc.getPage(pageNum).then(function (page) {
    return page.getTextContent();
  }).then(function (content) {
    var text = content.items.map(function (item) { return item.str; }).join(' ');
    post({ type: 'chapterText', text: text });
  }).catch(function (err) {
    postError('Could not extract PDF text: ' +
      (err && err.message ? err.message : err));
  });
}

// Find in the document text (B4). Same protocol as reader.js: the
// host sends {type:'find', text, direction, scope} and expects
// {type:'findResult', count, index} back. A PDF is one document, so
// the scope is ignored and every page is searched. Matches are not
// marked in the page (PDF.js renders to a canvas); stepping jumps to
// the page holding the match. The scan is cached per query.
async function doFindPdf(text, direction) {
  var token = ++findToken;
  if (!pdfDoc || !text) {
    post({ type: 'findResult', count: 0, index: -1 });
    return;
  }
  if (text !== pdfFind.query) {
    var pages = [];
    var lower = text.toLowerCase();
    for (var p = 1; p <= pdfDoc.numPages; p++) {
      var page = await pdfDoc.getPage(p);
      if (token !== findToken) return; // superseded by a newer search
      var content = await page.getTextContent();
      var hay = content.items.map(function (item) { return item.str; })
        .join(' ').toLowerCase();
      var idx = 0;
      while (true) {
        idx = hay.indexOf(lower, idx);
        if (idx === -1) break;
        pages.push(p);
        idx += lower.length;
      }
    }
    if (token !== findToken) return; // superseded by a newer search
    pdfFind = { query: text, pages: pages, index: -1 };
  }
  if (pdfFind.pages.length === 0) {
    post({ type: 'findResult', count: 0, index: -1 });
    return;
  }
  if (direction === 'next') {
    pdfFind.index = (pdfFind.index + 1) % pdfFind.pages.length;
  } else if (direction === 'prev') {
    pdfFind.index = (pdfFind.index - 1 + pdfFind.pages.length) % pdfFind.pages.length;
  } else {
    pdfFind.index = 0;
  }
  goToPage(pdfFind.pages[pdfFind.index]);
  post({ type: 'findResult', count: pdfFind.pages.length, index: pdfFind.index });
}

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
      case 'openPdf':
        loadPdf(msg.url || '');
        break;
      case 'next':
        nextPage();
        break;
      case 'prev':
        prevPage();
        break;
      case 'goTo': {
        // Accepts the same "page-N" CFI this page reports in location.
        var m = /^page-(\d+)$/.exec(String(msg.cfi || ''));
        if (m) {
          var targetPage = parseInt(m[1], 10);
          // The restore goTo races the document load (this page posts
          // 'ready' before loading), and queueRenderPage drops the
          // jump while pdfDoc is null. Remember it instead; loadPdf
          // renders it first (B2).
          if (pdfDoc) goToPage(targetPage);
          else pendingPage = targetPage;
        }
        break;
      }
      case 'find':
        doFindPdf(msg.text || '', msg.direction || 'first').catch(function (err) {
          postError('PDF find failed: ' +
            (err && err.message ? err.message : err));
          // Never leave the host sitting on "Searching…".
          post({ type: 'findResult', count: 0, index: -1 });
        });
        break;
      case 'seek': {
        // Jump to a progress fraction (0..1), from the progress slider.
        if (pdfDoc) {
          var p = (typeof msg.progress === 'number') ? msg.progress : 0;
          p = Math.max(0, Math.min(1, p));
          goToPage(Math.max(1, Math.round(p * pdfDoc.numPages)));
        }
        break;
      }
      case 'setTheme':
        // The host sends the theme capitalised ("Light", "Nord", …)
        // and pdf.html's CSS selectors are lower-case, so normalise
        // here exactly as reader.js does, or no rule ever matches (F3).
        if (msg.theme) document.body.setAttribute('data-theme', String(msg.theme).toLowerCase());
        break;
      case 'getText':
        getText();
        break;
      case 'clearSelection':
        try {
          var sel = window.getSelection();
          if (sel) sel.removeAllRanges();
        } catch (e) {}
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

if (prevButton) prevButton.addEventListener('click', prevPage);
if (nextButton) nextButton.addEventListener('click', nextPage);
if (zoomOutButton) zoomOutButton.addEventListener('click', function () { setZoom(zoom / 1.25); });
if (zoomInButton) zoomInButton.addEventListener('click', function () { setZoom(zoom * 1.25); });
// Keyboard shortcuts while this page has focus. The WebView2 handles
// keys itself, so the host's XAML key handler never sees them; the
// page posts them and the host performs the same actions — the same
// set reader.js forwards (F6). Escape exits fullscreen; without the
// post, none of these keys would do anything while a PDF has focus.
document.addEventListener('keydown', function (ev) {
  if (ev.key === 'Escape') {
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
window.addEventListener('resize', function () {
  if (pdfDoc && !pageRendering) renderPage(pageNum);
});

post({ type: 'ready' });

// Entry point: ?file=/book/book.pdf
var params = new URLSearchParams(window.location.search);
var file = params.get('file');
if (file) loadPdf(file);
