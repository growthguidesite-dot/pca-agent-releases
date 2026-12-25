/* Phone par PC screen ki tasveer (pehla marhala, live video nahi).
   Mailbox encrypted hai, PC sync 10 second par hai aur snapshot ki
   hadd 256KB hai, is liye smooth live video is rastay se mumkin
   nahi. Rasta ye hai: phone "Screen dikhao" dabaye to queue se
   kind=screen PC ko jata hai, PC usi waqt screenshot lekar chhota
   JPEG bana kar encrypted snapshot ke screen field mein bhejta
   hai, aur yahan tasveer taaza waqt ke saath dikhti hai.
   Screenshot sirf mangne par banta hai, khud bakhud kabhi nahi.

   Tasveer <img> se nahi, canvas se dikhti hai. Wajah asal worker
   ki CSP hai: img-src 'self' data-URI tasveer ko block kar degi.
   Canvas par Blob se bani tasveer us hadd mein nahi aati, is liye
   worker badalna nahi parta.

   Hadd se bari ya kharab tasveer yahan bhi radd hoti hai, chahe
   PC taraf cap laga ho. Purani tasveer par saaf nishan lagta hai
   aur bohat purani tasveer dikhayi hi nahi jati. */

/* PC taraf JPEG cap 90000 bytes hai, base64 mein 120000 harf.
   Phone is se kuch zyada tak qabool karta hai, us se bari radd. */
export const SCREEN_MAX_B64 = 150000;
export const SCREEN_FRESH_MS = 90000;   // is ke andar "taaza"
export const SCREEN_HIDE_MS = 600000;   // 10 min se purani chhupa do
export const SCREEN_WAIT_MS = 60000;    // mang ke baad itna intezar
export const MAILBOX_LIMIT = 256 * 1024;

/* ---------------- pure hisa (node mein verify hota hai) ---------------- */

/* Snapshot ke screen field ki jaanch. Note-only field (inkaar ya
   wajah) bhi jaiz hai, us mein jpeg nahi hota. */
export function validateScreen(s) {
  if (!s || typeof s !== "object") return { ok: false, reason: "none" };
  if (typeof s.at !== "number" || !Number.isFinite(s.at) || s.at <= 0)
    return { ok: false, reason: "bad-at" };
  if (s.jpeg == null)
    return typeof s.note === "string" && s.note
      ? { ok: true, noteOnly: true }
      : { ok: false, reason: "empty" };
  if (typeof s.jpeg !== "string" || !/^[A-Za-z0-9+/]+={0,2}$/.test(s.jpeg))
    return { ok: false, reason: "bad-base64" };
  if (s.jpeg.length > SCREEN_MAX_B64)
    return { ok: false, reason: "too-big" };
  if (!Number.isInteger(s.w) || !Number.isInteger(s.h) ||
      s.w < 16 || s.h < 16 || s.w > 1920 || s.h > 1920)
    return { ok: false, reason: "bad-size" };
  return { ok: true, noteOnly: false };
}

export function formatAge(at, now) {
  const ms = Math.max(0, now - at); // ghari ka farq ho to "abhi" hi
  const sec = Math.floor(ms / 1000);
  if (sec < 5) return "abhi abhi";
  if (sec < 60) return sec + " second pehle";
  const min = Math.floor(sec / 60);
  if (min < 60) return min + " min pehle";
  const h = Math.floor(min / 60);
  return h + " ghante pehle";
}

/* Halat: none / refused / note / fresh / stale / hidden.
   pendingAt woh waqt hai jab phone ne aakhri dafa manga tha aur
   jawab abhi nahi aya (0 = koi mang baqi nahi). */
export function screenState(s, now, pendingAt = 0) {
  const v = validateScreen(s);
  if (!v.ok) {
    if (v.reason === "none" || v.reason === "empty")
      return { kind: pendingAt ? "waiting" : "none" };
    return { kind: "refused", reason: v.reason };
  }
  if (pendingAt && s.at < pendingAt)
    return { kind: "waiting", previous: s };
  if (v.noteOnly) return { kind: "note", note: s.note, at: s.at };
  const age = Math.max(0, now - s.at);
  if (age > SCREEN_HIDE_MS)
    return { kind: "hidden", at: s.at, ageLabel: formatAge(s.at, now) };
  return {
    kind: age <= SCREEN_FRESH_MS ? "fresh" : "stale",
    at: s.at, ageLabel: formatAge(s.at, now), note: s.note || "",
  };
}

/* Mang baqi hai ya nahi: queue/sent mein kind=screen ho aur
   snapshot ki tasveer us mang se purani ho. Waqt guzar jaye to
   mang khatam samjho taake dobara manga ja sakay. */
export function pendingScreenAt(items, snap, now) {
  const asks = (items || []).filter(q => q && q.kind === "screen");
  if (!asks.length) return 0;
  const last = Math.max(...asks.map(q => q.at || 0));
  if (snap?.screen?.at >= last) return 0;      // jawab aa gaya
  if (now - last > SCREEN_WAIT_MS) return 0;   // jawab nahi aya
  return last;
}

export function b64ToBytes(b64) {
  const bin = atob(b64);
  const out = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
  return out;
}

/* Size hisaab: JPEG bytes -> base64 JSON ke andar (+33%), phir
   poora snapshot JSON encrypt hokar base64url box mein (+33%
   dobara, iv 12 + tag 16 bytes saath), phir {seq, box} body.
   Worker body ki hadd 256KB hai, usi se milaya gaya hai. */
export function snapshotBodySize(jpegBytes, otherJsonBytes) {
  const b64 = Math.ceil(jpegBytes / 3) * 4;
  const json = otherJsonBytes + b64 + 80; // screen field ka dhacha
  const box = Math.ceil((json + 28) / 3) * 4;
  return box + 30; // {"seq":...,"box":"..."} ka dhacha
}
export function fitsMailbox(jpegBytes, otherJsonBytes) {
  return snapshotBodySize(jpegBytes, otherJsonBytes) <= MAILBOX_LIMIT;
}

/* ---------------- phone screen par lagne wala hisa ---------------- */

export function initPhoneScreen({ enqueue, getSnapshot, getPending }) {
  const $ = id => document.getElementById(id);
  const section = $("screenSection");
  if (!section) return { draw() {} };
  const btn = $("screenBtn"), status = $("screenStatus"),
    badge = $("screenBadge"), note = $("screenNote"),
    wrap = $("screenWrap"), canvas = $("screenCanvas"),
    zoomBtn = $("screenZoom");
  let drawnKey = "", zoom = false;

  btn.onclick = () => { enqueue({ kind: "screen" }); draw(); };
  zoomBtn.onclick = () => {
    zoom = !zoom;
    wrap.classList.toggle("zoom", zoom);
    zoomBtn.textContent = zoom ? "Chhoti karo" : "Bari karo";
  };

  async function paint(s) {
    const key = s.at + ":" + s.jpeg.length;
    if (key === drawnKey) return;
    drawnKey = key;
    try {
      const bmp = await createImageBitmap(
        new Blob([b64ToBytes(s.jpeg)], { type: "image/jpeg" }));
      canvas.width = bmp.width; canvas.height = bmp.height;
      canvas.getContext("2d").drawImage(bmp, 0, 0);
      bmp.close?.();
      wrap.hidden = false; zoomBtn.hidden = false;
    } catch {
      drawnKey = "";
      wrap.hidden = true; zoomBtn.hidden = true;
      status.textContent = "Tasveer khul nahi saki, dobara mango.";
    }
  }

  function draw() {
    const now = Date.now(), snap = getSnapshot();
    const s = snap?.screen ?? null;
    const pendingAt = pendingScreenAt(getPending(), snap, now);
    const st = screenState(s, now, pendingAt);
    btn.disabled = pendingAt > 0;
    btn.textContent = pendingAt ? "Mang bhej di hai…" : "Screen dikhao";
    badge.hidden = true; note.textContent = "";
    section.classList.remove("stale");

    if (st.kind === "waiting") {
      status.textContent = "PC se tasveer aa rahi hai, sync par " +
        "kuch second lag sakte hain, phir live tasveerein aati rahengi…";
      if (st.previous?.jpeg && validateScreen(st.previous).ok &&
          now - st.previous.at <= SCREEN_HIDE_MS) {
        paint(st.previous);
        badge.hidden = false; badge.className = "screen-badge old";
        badge.textContent = "Ye purani tasveer hai, " +
          formatAge(st.previous.at, now) + " ki. Nayi aa rahi hai.";
        section.classList.add("stale");
      } else { wrap.hidden = true; zoomBtn.hidden = true; }
      return;
    }
    if (st.kind === "none") {
      status.textContent = "Abhi koi tasveer nahi mangi.";
      wrap.hidden = true; zoomBtn.hidden = true; return;
    }
    if (st.kind === "refused") {
      status.textContent = st.reason === "too-big"
        ? "Tasveer hadd se bari thi, phone ne nahi li. Dobara mango."
        : "Tasveer kharab ayi, nahi dikhayi. Dobara mango.";
      wrap.hidden = true; zoomBtn.hidden = true; return;
    }
    if (st.kind === "note") {
      status.textContent = st.note;
      wrap.hidden = true; zoomBtn.hidden = true; return;
    }
    if (st.kind === "hidden") {
      status.textContent = "Aakhri tasveer " + st.ageLabel +
        " ki thi, purani honay par chhupa di hai. Nayi mango.";
      wrap.hidden = true; zoomBtn.hidden = true; drawnKey = "";
      return;
    }
    paint(s);
    note.textContent = st.note || "";
    if (st.kind === "fresh") {
      status.textContent = "PC screen, " + st.ageLabel + " ki tasveer.";
      badge.hidden = false; badge.className = "screen-badge fresh";
      badge.textContent = "Taaza tasveer · " +
        new Date(st.at).toLocaleTimeString();
    } else {
      status.textContent = "PC screen, " + st.ageLabel + " ki tasveer.";
      badge.hidden = false; badge.className = "screen-badge old";
      badge.textContent = "Purani tasveer hai, ab PC ki halat " +
        "mukhtalif ho sakti hai. Nayi ke liye dobara mango.";
      section.classList.add("stale");
    }
  }

  /* Umr aur purana nishan sync ke baghair bhi taza rahe. */
  setInterval(() => { if (!document.hidden) draw(); }, 5000);
  draw();
  return { draw };
}
