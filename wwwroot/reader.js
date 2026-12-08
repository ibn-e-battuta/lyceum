// Reading lessons: select text to ask the AI about it, and have the page read aloud.
// Works on the lesson frame from outside (it shares Lyceum's origin), so the page itself runs no extra scripts
// and its Content-Security-Policy stays as strict as before.

let dotnet = null;
let aiOn = false;
let askButton = null;
let pendingText = "";

const BLOCKS = "h1,h2,h3,h4,h5,h6,p,li,blockquote,dt,dd,figcaption,th,td,summary";
const SKIP = "pre,nav,header,footer,aside,script,style,noscript,template,button,.crumb,.src";
const HIGHLIGHT = "lyceum-reading";

export function canSpeak() { return "speechSynthesis" in window && typeof SpeechSynthesisUtterance === "function"; }

export function init(ref, ai, label) {
  dotnet = ref;
  aiOn = !!ai;
  if (!askButton) {
    askButton = document.createElement("button");
    askButton.type = "button";
    askButton.className = "ask-float";
    askButton.hidden = true;
    // Keep the selection: a plain click would clear it before the handler runs.
    askButton.addEventListener("mousedown", (e) => e.preventDefault());
    askButton.addEventListener("click", () => {
      const text = pendingText;
      hideAsk();
      if (text && dotnet) dotnet.invokeMethodAsync("AskAbout", text).catch(() => {});
    });
    document.body.appendChild(askButton);
    // The lesson frame's load event doesn't bubble, but it does pass the capture phase.
    document.addEventListener("load", (e) => { if (isLessonFrame(e.target)) hookFrame(e.target); }, true);
    for (const ev of ["mouseup", "keyup", "touchend"]) document.addEventListener(ev, () => setTimeout(() => checkSelection(window, null), 0));
    document.addEventListener("scroll", hideAsk, true);
  }
  askButton.textContent = "✦ " + (label || "Ask AI");
  document.querySelectorAll(".viewer.article iframe").forEach((f) => { if (f.contentDocument?.readyState === "complete") hookFrame(f); });
}

export function dispose() {
  stop();
  hideAsk();
  dotnet = null;
}

function isLessonFrame(el) { return el?.tagName === "IFRAME" && !!el.closest(".viewer.article"); }

function hookFrame(frame) {
  // A new page in the frame: whatever was being read is gone.
  if (speech && speech.frame === frame) stop();
  let doc;
  try { doc = frame.contentDocument; } catch { return; }
  if (!doc || doc.__lyceumReader) return;
  doc.__lyceumReader = true;
  const style = doc.createElement("style");
  style.textContent = `.${HIGHLIGHT}{background:rgba(79,195,192,.2)!important;box-shadow:0 0 0 4px rgba(79,195,192,.2)!important;border-radius:4px}`;
  (doc.head || doc.documentElement).appendChild(style);
  for (const ev of ["mouseup", "keyup", "touchend"]) doc.addEventListener(ev, () => setTimeout(() => checkSelection(frame.contentWindow, frame), 0));
  doc.addEventListener("scroll", hideAsk, true);
  // While listening, a click on a paragraph continues from there (links still work as links).
  doc.addEventListener("click", (e) => {
    if (!speech || speech.frame !== frame || e.target.closest("a[href]")) return;
    if (!doc.getSelection().isCollapsed) return;
    const block = e.target.closest(BLOCKS);
    const i = block ? speech.blocks.indexOf(block) : -1;
    if (i >= 0) { speech.block = i; speech.sentence = 0; speak(); }
  });
}

// ---------- select to ask ----------

function checkSelection(win, frame) {
  if (!aiOn || !askButton) return;
  const sel = win.getSelection();
  const text = sel && !sel.isCollapsed ? sel.toString().replace(/\s+/g, " ").trim() : "";
  if (text.length < 3) { if (win === window || pendingFrame === frame) hideAsk(); return; }
  // In Lyceum's own page, only the lesson's text and transcript offer it.
  if (!frame) {
    const node = sel.anchorNode?.nodeType === 1 ? sel.anchorNode : sel.anchorNode?.parentElement;
    if (!node?.closest("[data-askable]")) { hideAsk(); return; }
  }
  const rect = sel.getRangeAt(0).getBoundingClientRect();
  let x = rect.left + rect.width / 2, y = rect.top;
  if (frame) { const f = frame.getBoundingClientRect(); x += f.left; y += f.top; }
  pendingText = text.slice(0, 2000);
  pendingFrame = frame;
  askButton.hidden = false;
  const w = askButton.offsetWidth, h = askButton.offsetHeight;
  askButton.style.left = Math.min(Math.max(8, x - w / 2), window.innerWidth - w - 8) + "px";
  askButton.style.top = (y - h - 10 < 8 ? y + rect.height + 10 : y - h - 10) + "px";
}
let pendingFrame = null;

function hideAsk() {
  if (askButton) askButton.hidden = true;
  pendingText = "";
  pendingFrame = null;
}

// ---------- listen ----------

let speech = null; // { frame, blocks, block, sentence, sentences, rate, playing, token }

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
  const frame = document.querySelector(".viewer.article iframe");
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

export function pause() {
  if (!speech) return;
  speech.playing = false;
  speech.token++;
  speechSynthesis.cancel(); // pause() is unreliable across browsers; resuming restarts the sentence instead
  report("paused");
}

export function stop() {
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

function speak() {
  const s = speech;
  if (!s) return;
  s.token++;
  const token = s.token;
  speechSynthesis.cancel();
  s.doc.querySelectorAll("." + HIGHLIGHT).forEach((n) => n.classList.remove(HIGHLIGHT));
  if (s.block >= s.blocks.length) { stop(); return; }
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
