// Reading lessons: select text to ask the AI about it or highlight it, have the page read aloud (carrying on into
// the next lesson), and count the time spent reading. Works on the lesson frame from outside (it shares Lyceum's
// origin), so the page itself runs no extra scripts and its Content-Security-Policy stays as strict as before.

let dotnet = null;
let aiOn = false;
let bar = null, askBtn = null, markBtn = null, noteBtn = null, unmarkBtn = null;
let pendingText = "";
let pendingFrame = null;
let pendingMark = null; // the highlight clicked on the page, offered for removal

const BLOCKS = "h1,h2,h3,h4,h5,h6,p,li,blockquote,dt,dd,figcaption,th,td,summary";
const SKIP = "pre,nav,header,footer,aside,script,style,noscript,template,button,.crumb,.src";
const HIGHLIGHT = "lyceum-reading";
const MARK = "lyceum-hl";

export function canSpeak() { return "speechSynthesis" in window && typeof SpeechSynthesisUtterance === "function"; }

export function init(ref, ai, labels) {
  dotnet = ref;
  aiOn = !!ai;
  if (!bar) {
    bar = document.createElement("div");
    bar.className = "ask-float";
    bar.hidden = true;
    askBtn = document.createElement("button");
    markBtn = document.createElement("button");
    noteBtn = document.createElement("button");
    unmarkBtn = document.createElement("button");
    for (const b of [askBtn, markBtn, noteBtn, unmarkBtn]) {
      b.type = "button";
      // Keep the selection: a plain click would clear it before the handler runs.
      b.addEventListener("mousedown", (e) => e.preventDefault());
      bar.appendChild(b);
    }
    askBtn.addEventListener("click", () => {
      const text = pendingText;
      hideBar();
      if (text && dotnet) dotnet.invokeMethodAsync("AskAbout", text).catch(() => {});
    });
    markBtn.addEventListener("click", () => {
      const text = pendingText, frame = pendingFrame;
      if (!text || !frame || !dotnet) return;
      const at = selectionAt(frame);
      frame.contentWindow.getSelection().removeAllRanges();
      hideBar();
      dotnet.invokeMethodAsync("AddHighlight", text, at).catch(() => {});
    });
    noteBtn.addEventListener("click", () => {
      const text = pendingText, frame = pendingFrame;
      if (!text || !dotnet) return;
      const at = frame ? selectionAt(frame) : 0;
      hideBar();
      dotnet.invokeMethodAsync("NoteAbout", text, at).catch(() => {});
    });
    unmarkBtn.addEventListener("click", () => {
      const id = pendingMark;
      hideBar();
      if (id && dotnet) dotnet.invokeMethodAsync("RemoveHighlight", id).catch(() => {});
    });
    document.body.appendChild(bar);
    // The lesson frame's load event doesn't bubble, but it does pass the capture phase.
    document.addEventListener("load", (e) => { if (isLessonFrame(e.target)) hookFrame(e.target); }, true);
    for (const ev of ["mouseup", "keyup", "touchend"]) document.addEventListener(ev, () => setTimeout(() => checkSelection(window, null), 0));
    document.addEventListener("scroll", hideBar, true);
    document.addEventListener("mousedown", (e) => { if (pendingMark && !bar.contains(e.target)) hideBar(); }, true);
    for (const ev of ["mousemove", "keydown", "scroll", "wheel", "touchstart", "pointerdown"]) document.addEventListener(ev, active, { capture: true, passive: true });
    document.addEventListener("visibilitychange", () => { if (document.visibilityState === "hidden") flush(); });
    window.addEventListener("pagehide", flush);
    setInterval(tick, 1000);
  }
  const l = typeof labels === "string" ? { ask: labels } : (labels || {});
  label(askBtn, "sparkles", l.ask || "Ask AI");
  label(markBtn, "highlighter", l.highlight || "Highlight");
  label(noteBtn, "sticky-note", l.note || "Note");
  label(unmarkBtn, "x", l.unmark || "Remove highlight");
  document.querySelectorAll(".viewer.article iframe").forEach((f) => { if (f.contentDocument?.readyState === "complete") hookFrame(f); });
}

/** A button's icon (from the app's Lucide sprite) and text. */
function label(button, icon, text) {
  const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
  svg.setAttribute("class", "icon");
  svg.setAttribute("aria-hidden", "true");
  const use = document.createElementNS("http://www.w3.org/2000/svg", "use");
  use.setAttribute("href", `icons.svg#${icon}`);
  svg.appendChild(use);
  button.replaceChildren(svg, document.createTextNode(text));
}

export function dispose() {
  flush();
  track = null;
  stop();
  hideBar();
  dotnet = null;
}

/** Where the selection is on the page (0–1), to list highlights and notes in reading order. */
function selectionAt(frame) {
  try {
    const sel = frame.contentWindow.getSelection();
    const top = sel.getRangeAt(0).getBoundingClientRect().top + frame.contentWindow.scrollY;
    return Math.min(1, Math.max(0, top / Math.max(1, frame.contentDocument.documentElement.scrollHeight)));
  } catch { return 0; }
}

function isLessonFrame(el) { return el?.tagName === "IFRAME" && !!el.closest(".viewer.article"); }
function lessonFrame() { return document.querySelector(".viewer.article iframe"); }
function frameShows(frame, lessonId) { return !!frame && !!lessonId && (frame.getAttribute("src") || "").includes(`/lesson/${lessonId}/`); }

function hookFrame(frame) {
  // A new page in the frame: whatever was being read is gone.
  if (speech && speech.frame === frame) stop();
  let doc;
  try { doc = frame.contentDocument; } catch { return; }
  if (!doc || doc.__lyceumReader) return;
  doc.__lyceumReader = true;
  const style = doc.createElement("style");
  style.textContent = `.${HIGHLIGHT}{background:rgba(79,195,192,.2)!important;box-shadow:0 0 0 4px rgba(79,195,192,.2)!important;border-radius:4px}`
    + `mark.${MARK}{background:rgba(255,200,60,.38);color:inherit;border-radius:2px;padding:0 1px}`
    + `mark.${MARK}.flash{outline:2px solid rgba(255,170,0,.9);outline-offset:2px}`;
  (doc.head || doc.documentElement).appendChild(style);
  for (const ev of ["mouseup", "keyup", "touchend"]) doc.addEventListener(ev, () => setTimeout(() => checkSelection(frame.contentWindow, frame), 0));
  doc.addEventListener("scroll", hideBar, true);
  doc.addEventListener("mousedown", () => { if (pendingMark) hideBar(); }, true);
  for (const ev of ["mousemove", "keydown", "scroll", "wheel", "touchstart", "pointerdown"]) doc.addEventListener(ev, active, { capture: true, passive: true });
  // While listening, a click on a paragraph continues from there (links still work as links).
  doc.addEventListener("click", (e) => {
    if (e.target.closest("a[href]") || !doc.getSelection().isCollapsed) return;
    const mark = e.target.closest(`mark.${MARK}`);
    if (mark && !speech) { offerUnmark(frame, mark); return; }
    if (!speech || speech.frame !== frame) return;
    const block = e.target.closest(BLOCKS);
    const i = block ? speech.blocks.indexOf(block) : -1;
    if (i >= 0) { speech.block = i; speech.sentence = 0; speak(); }
  });
  if (frameShows(frame, marks.lessonId)) applyHighlights(doc);
  if (track && frameShows(frame, track.lessonId)) track.minSeconds = null;
  if (pendingPlay && frameShows(frame, pendingPlay.lessonId)) {
    const rate = pendingPlay.rate;
    pendingPlay = null;
    setTimeout(() => play(rate), 400);
  }
}

// ---------- select to ask or highlight ----------

function checkSelection(win, frame) {
  if (!bar || !dotnet) return;
  const canMark = !!frame && !!marks.lessonId && frameShows(frame, marks.lessonId);
  const sel = win.getSelection();
  const text = sel && !sel.isCollapsed ? sel.toString().replace(/\s+/g, " ").trim() : "";
  if (text.length < 3) { if ((win === window || pendingFrame === frame) && !pendingMark) hideBar(); return; }
  // In Lyceum's own page, only the lesson's text and transcript offer it.
  if (!frame) {
    const node = sel.anchorNode?.nodeType === 1 ? sel.anchorNode : sel.anchorNode?.parentElement;
    if (!node?.closest("[data-askable]")) { hideBar(); return; }
  }
  askBtn.hidden = !aiOn;
  markBtn.hidden = !canMark;
  noteBtn.hidden = false;
  unmarkBtn.hidden = true;
  pendingMark = null;
  const rect = sel.getRangeAt(0).getBoundingClientRect();
  let x = rect.left + rect.width / 2, y = rect.top;
  if (frame) { const f = frame.getBoundingClientRect(); x += f.left; y += f.top; }
  pendingText = text.slice(0, 2000);
  pendingFrame = frame;
  bar.hidden = false;
  const w = bar.offsetWidth, h = bar.offsetHeight;
  bar.style.left = Math.min(Math.max(8, x - w / 2), window.innerWidth - w - 8) + "px";
  bar.style.top = (y - h - 10 < 8 ? y + rect.height + 10 : y - h - 10) + "px";
}

function hideBar() {
  if (bar) bar.hidden = true;
  pendingText = "";
  pendingFrame = null;
  pendingMark = null;
}

/** A click on a highlight on the page offers to remove it. */
function offerUnmark(frame, mark) {
  const id = Number(mark.dataset.id);
  if (!id || !bar) return;
  askBtn.hidden = markBtn.hidden = noteBtn.hidden = true;
  unmarkBtn.hidden = false;
  pendingText = "";
  pendingFrame = frame;
  bar.hidden = false;
  const r = mark.getBoundingClientRect(), f = frame.getBoundingClientRect();
  const w = bar.offsetWidth, h = bar.offsetHeight;
  const x = f.left + r.left + r.width / 2, y = f.top + r.top;
  bar.style.left = Math.min(Math.max(8, x - w / 2), window.innerWidth - w - 8) + "px";
  bar.style.top = (y - h - 10 < 8 ? y + r.height + 10 : y - h - 10) + "px";
  pendingMark = id;
}

// ---------- highlights ----------

const marks = { lessonId: null, list: [] }; // list: [{ id, text }]

/** The highlights of the lesson on screen; drawn now if its page is loaded, otherwise once it loads. */
export function setHighlights(lessonId, list) {
  marks.lessonId = lessonId;
  marks.list = list || [];
  const frame = lessonFrame();
  if (frameShows(frame, lessonId) && frame.contentDocument?.readyState === "complete") applyHighlights(frame.contentDocument);
}

export function scrollToHighlight(id) {
  const doc = lessonFrame()?.contentDocument;
  const m = doc?.querySelector(`mark.${MARK}[data-id="${id}"]`);
  if (!m) return false;
  m.scrollIntoView({ block: "center", behavior: "smooth" });
  doc.querySelectorAll(`mark.${MARK}[data-id="${id}"]`).forEach((n) => {
    n.classList.add("flash");
    setTimeout(() => n.classList.remove("flash"), 1600);
  });
  return true;
}

function applyHighlights(doc) {
  // Start from the clean page.
  doc.querySelectorAll(`mark.${MARK}`).forEach((m) => {
    const p = m.parentNode;
    while (m.firstChild) p.insertBefore(m.firstChild, m);
    p.removeChild(m);
    p.normalize();
  });
  if (!marks.list.length || !doc.body) return;
  // The page's text without any whitespace, each character mapped back to its text node: a selection's text
  // (which has line breaks between blocks) is found the same way, however the page spaces it.
  const nodes = [], offsets = [];
  let flat = "";
  const walker = doc.createTreeWalker(doc.body, NodeFilter.SHOW_TEXT, {
    acceptNode: (n) => n.parentElement?.closest("script,style,noscript,template,textarea") ? NodeFilter.FILTER_REJECT : NodeFilter.FILTER_ACCEPT,
  });
  for (let n; (n = walker.nextNode());) {
    const t = n.data;
    for (let i = 0; i < t.length; i++) {
      if (!/\s/.test(t[i])) { flat += t[i]; nodes.push(n); offsets.push(i); }
    }
  }
  // Pieces to wrap, per text node.
  const pieces = new Map();
  for (const h of marks.list) {
    const q = (h.text || "").replace(/\s+/g, "");
    const at = q ? flat.indexOf(q) : -1;
    if (at < 0) continue;
    for (let k = at; k < at + q.length;) {
      const node = nodes[k];
      const start = offsets[k];
      while (k + 1 < at + q.length && nodes[k + 1] === node) k++;
      const end = offsets[k] + 1;
      k++;
      if (!pieces.has(node)) pieces.set(node, []);
      pieces.get(node).push({ start, end, id: h.id });
    }
  }
  for (const [node, list] of pieces) {
    // Back to front, so splitting the node keeps the earlier offsets valid; overlaps are merged.
    list.sort((a, b) => b.start - a.start);
    let limit = Infinity;
    for (const p of list) {
      const end = Math.min(p.end, limit);
      if (end <= p.start) continue;
      const r = doc.createRange();
      r.setStart(node, p.start);
      r.setEnd(node, end);
      const m = doc.createElement("mark");
      m.className = MARK;
      m.dataset.id = p.id;
      try { r.surroundContents(m); } catch { continue; }
      limit = p.start;
    }
  }
}

// ---------- reading time and finishing a lesson ----------

let track = null; // { lessonId, isPage, seconds (not yet reported), total, fraction, ended, minSeconds }
let lastActive = Date.now();
function active() { lastActive = Date.now(); }

/** Counts time on a reading lesson (null for none). Reported every 30 seconds and when leaving it. */
export function trackLesson(lessonId, isPage) {
  flush();
  track = lessonId ? { lessonId, isPage: !!isPage, seconds: 0, total: 0, fraction: 0, ended: false, endSent: false, minSeconds: null } : null;
  active();
}

function tick() {
  const t = track;
  if (!t || document.visibilityState !== "visible") return;
  const listening = !!speech?.playing;
  // A PDF's own viewer swallows the mouse and keys, so focus inside it counts as reading for a while longer.
  const inFrame = document.hasFocus() && document.activeElement?.tagName === "IFRAME";
  const idleLimit = !t.isPage && inFrame ? 10 * 60_000 : 2 * 60_000;
  if (!listening && Date.now() - lastActive > idleLimit) return;
  t.seconds++;
  t.total++;
  if (t.isPage && !t.ended) checkEnd(t);
  if (t.seconds >= 30 || (t.ended && !t.endSent)) flush();
}

function checkEnd(t) {
  const frame = lessonFrame();
  if (!frameShows(frame, t.lessonId)) return;
  let win, doc;
  try { win = frame.contentWindow; doc = frame.contentDocument; } catch { return; }
  if (!doc?.body || doc.readyState !== "complete") return;
  // Only the lesson's own page: in a multi-page book, the end of chapter one isn't the end of the lesson.
  try { if (decodeURIComponent(win.location.pathname) !== decodeURIComponent(new URL(frame.src).pathname)) return; } catch { return; }
  const el = doc.scrollingElement || doc.documentElement;
  const fraction = Math.min(1, (el.scrollTop + win.innerHeight) / Math.max(1, el.scrollHeight));
  t.fraction = Math.max(t.fraction, fraction);
  // Long enough to have read it: a quarter of the time at 250 words a minute, between 10 seconds and 2 minutes.
  if (t.minSeconds == null) t.minSeconds = Math.min(120, Math.max(10, (doc.body.innerText || "").length / 5 / 250 * 60 * 0.25));
  if (el.scrollHeight - (el.scrollTop + win.innerHeight) < 48 && t.total >= t.minSeconds) t.ended = true;
}

/** The page was read to the end (listening finished it). */
function markEnded() { if (track) { track.ended = true; flush(); } }

function flush() {
  const t = track;
  if (!t || !dotnet) return;
  const sendEnd = t.ended && !t.endSent;
  if (t.seconds <= 0 && !sendEnd) return;
  const seconds = t.seconds;
  t.seconds = 0;
  if (sendEnd) t.endSent = true;
  // ReportPosition marks a lesson complete at 92%: the end counts, a partly scrolled page stays below it.
  const position = sendEnd ? 1 : Math.min(t.fraction, 0.9);
  dotnet.invokeMethodAsync("ReportPosition", t.lessonId, position, 1, seconds).catch(() => {});
}

// ---------- listen ----------

let speech = null; // { frame, blocks, block, sentence, sentences, rate, playing, token }
let pendingPlay = null; // { lessonId, rate }: start reading this lesson as soon as its page loads

function readableBlocks(doc) {
  const root = doc.querySelector("main, article") || doc.body;
  if (!root) return [];
  return [...root.querySelectorAll(BLOCKS)].filter((b) =>
    !b.closest(SKIP) && !b.querySelector(BLOCKS) && b.getClientRects().length > 0 && textOf(b).length > 0);
}

function textOf(block) {
  const copy = block.cloneNode(true);
  copy.querySelectorAll("pre, script, style, sup").forEach((n) => n.remove());
  return copy.textContent.replace(/\s+/g, " ").trim();
}

function sentencesOf(text, lang) {
  if (typeof Intl !== "undefined" && Intl.Segmenter) {
    return [...new Intl.Segmenter(lang || undefined, { granularity: "sentence" }).segment(text)].map((s) => s.segment.trim()).filter(Boolean);
  }
  return text.match(/[^.!?]+(?:[.!?]+["')\]]*|$)/g)?.map((s) => s.trim()).filter(Boolean) ?? [text];
}

let lastState = "idle";
function report(state) {
  if (state === lastState) return;
  lastState = state;
  dotnet?.invokeMethodAsync("OnReaderState", state).catch(() => {});
}

function pickVoice(lang) {
  const voices = speechSynthesis.getVoices();
  const base = (lang || navigator.language || "en").toLowerCase().split("-")[0];
  const matching = voices.filter((v) => v.lang.toLowerCase().startsWith(base));
  const nice = /natural|enhanced|premium|neural|google/i;
  return matching.find((v) => nice.test(v.name) && v.localService)
    || matching.find((v) => v.default)
    || matching.find((v) => nice.test(v.name))
    || matching[0] || null;
}

/** Starts reading the lesson page (from the first paragraph in view), or resumes it. */
export function play(rate) {
  if (!canSpeak()) return;
  if (speech) { speech.rate = rate || speech.rate; speak(); return; }
  const frame = lessonFrame();
  let doc;
  try { doc = frame?.contentDocument; } catch { doc = null; }
  if (!doc) return;
  const blocks = readableBlocks(doc);
  if (blocks.length === 0) return;
  // Start where the reader is looking.
  const top = blocks.findIndex((b) => b.getBoundingClientRect().bottom > 0);
  const lang = doc.documentElement.lang || navigator.language;
  speech = { frame, doc, blocks, block: Math.max(0, top), sentence: 0, rate: rate || 1, lang, voice: pickVoice(lang), playing: false, token: 0, failures: 0 };
  speak();
}

/** Starts reading the given lesson once its page has loaded (listening carries on into the next lesson). */
export function playWhenLoaded(lessonId, rate) {
  pendingPlay = { lessonId, rate };
  const frame = lessonFrame();
  if (frameShows(frame, lessonId) && frame.contentDocument?.readyState === "complete" && frame.contentDocument.__lyceumReader) {
    pendingPlay = null;
    play(rate);
  }
}

export function pause() {
  if (!speech) return;
  speech.playing = false;
  speech.token++;
  speechSynthesis.cancel(); // pause() is unreliable across browsers; resuming restarts the sentence instead
  report("paused");
}

export function stop() {
  pendingPlay = null;
  if (!speech) return;
  speech.token++;
  speechSynthesis.cancel();
  speech.blocks[speech.block]?.classList.remove(HIGHLIGHT);
  speech = null;
  report("idle");
}

export function setRate(rate) {
  if (!speech) return;
  speech.rate = rate;
  if (speech.playing) speak();
}

function finished() {
  speech.token++;
  speech = null;
  markEnded();
  // "ended" tells the page to carry on with the next lesson; the state is idle again after it.
  lastState = "ended";
  dotnet?.invokeMethodAsync("OnReaderState", "ended").catch(() => {});
  lastState = "idle";
}

function speak() {
  const s = speech;
  if (!s) return;
  s.token++;
  const token = s.token;
  speechSynthesis.cancel();
  s.doc.querySelectorAll("." + HIGHLIGHT).forEach((n) => n.classList.remove(HIGHLIGHT));
  if (s.block >= s.blocks.length) { finished(); return; }
  const block = s.blocks[s.block];
  if (s.sentence === 0 || !s.sentences) s.sentences = sentencesOf(textOf(block), s.lang);
  if (s.sentence >= s.sentences.length) { s.block++; s.sentence = 0; s.sentences = null; speak(); return; }
  block.classList.add(HIGHLIGHT);
  const r = block.getBoundingClientRect(), view = s.frame.contentWindow.innerHeight;
  if (r.top < 0 || r.bottom > view) block.scrollIntoView({ block: "center", behavior: "smooth" });

  const u = new SpeechSynthesisUtterance(s.sentences[s.sentence]);
  u.rate = s.rate;
  u.lang = s.lang;
  if (s.voice) u.voice = s.voice;
  u.onend = () => {
    if (speech !== s || s.token !== token) return;
    s.failures = 0;
    s.sentence++;
    speak();
  };
  u.onerror = (e) => {
    if (speech !== s || s.token !== token || e.error === "interrupted" || e.error === "canceled") return;
    // One bad sentence is skipped; a browser that can't speak at all stops instead of racing through the page.
    if (++s.failures >= 3) { stop(); return; }
    s.sentence++;
    speak();
  };
  s.playing = true;
  // Chrome sometimes ignores a speak() right after cancel(); a tick later it doesn't.
  setTimeout(() => { if (speech === s && s.token === token) speechSynthesis.speak(u); }, 30);
  report("playing");
}

// Voices load asynchronously in Chrome: pick one again once they're known.
if ("speechSynthesis" in window) speechSynthesis.addEventListener?.("voiceschanged", () => { if (speech && !speech.voice) speech.voice = pickVoice(speech.lang); });
