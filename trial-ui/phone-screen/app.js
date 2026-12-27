import { open } from "./box.js";
import { initPhoneCall } from "./call.js";
import { initPhoneScreen } from "./screen.js";
const $ = id => document.getElementById(id), store = localStorage, get = (k, d) => JSON.parse(store.getItem(k) ?? "null") ?? d, put = (k, v) => store.setItem(k, JSON.stringify(v));

// The pairing link carries the key after "#", which browsers never send to a server. It is then removed from the address.
const given = location.hash.match(/^#k=([A-Za-z0-9_-]{43})$/); if (given) { store.setItem("key", given[1]); history.replaceState(null, "", location.pathname); }
const key = store.getItem("key"), box = key ? await open(key) : null;
const call = (path, o = {}) => fetch(path, { ...o, headers: { authorization: "Bearer " + box.token, "content-type": "application/json" } });
const el = (tag, text, cls) => { const e = document.createElement(tag); if (text) e.textContent = text; if (cls) e.className = cls; return e; };
const ago = t => { const m = Math.round((Date.now() - t) / 60000); return m < 1 ? "just now" : m < 60 ? `${m} min ago` : m < 1440 ? `${Math.round(m / 60)} h ago` : `${Math.round(m / 1440)} days ago`; };
let online = true, lastChat = -1, geminiKey = "";
// Ek hi key: PC encrypted snapshot mein bhejta hai. Key kabhi
// localStorage mein save nahi hoti, sirf yaad mein rehti hai.
store.removeItem("geminiKeyPhone");
{ const old = get("snap", null); if (old && "geminiKey" in old) { delete old.geminiKey; put("snap", old); } }
const snapshot = () => { const s = get("snap", null); return s ? { ...s, geminiKey } : (geminiKey ? { geminiKey } : null); };

function draw() {
  const s = get("snap", null), queue = get("queue", []);
  if (!box) { $("lead").textContent = "Not paired yet"; $("why").textContent = "On your PC, open ITACHI settings, choose Connections, then Phone, and scan the code."; $("dock").hidden = true; $("chatWrap").hidden = true; return; }
  $("state").textContent = (!online ? `Offline.${s ? ` From your PC ${ago(s.at)}.` : ""}` : s ? `From your PC ${ago(s.at)}` : "Waiting for your PC to send the first update.") + (geminiKey ? " · Ek hi PC wali key use ho rahi hai" : "");

  // Approval cards: asal action summary, Approve/Reject exact id ke saath.
  const pending = new Set(queue.concat(get("sent", [])).filter(q => q.kind === "approve" || q.kind === "decline").map(q => q.approval));
  $("approvals").replaceChildren(...(s?.approvals ?? []).filter(a => !pending.has(a.id)).map(a => {
    const card = el("article", null, "approval");
    const chip = el("span", "Approval chahiye", "risk-chip"); card.append(chip, el("h2", "Ye kaam karun?"), el("p", a.summary), el("p", "Hassas kaam hai, is liye pehle tumhari haan chahiye.", "approval-why"));
    if (a.expires) card.append(el("small", "Waqt khatam: " + new Date(a.expires).toLocaleTimeString()));
    const row = el("div", null, "row");
    const yes = el("button", "Haan, kar do", "yes"); yes.onclick = () => add({ kind: "approve", approval: a.id });
    const no = el("button", "Nahi, roko", "no"); no.onclick = () => add({ kind: "decline", approval: a.id });
    row.append(no, yes); card.append(row); return card;
  }));

  // Activity: PC wali wohi list, halat rang se, qadam aur guzra waqt.
  const actItems = s?.activity ?? [];
  const actState = a => a.state === "thinking" ? "Soch raha hai" : a.state === "working" ? "Kaam kar raha hai" : a.state === "waiting" ? "Approval ka intezar" : a.state === "failed" ? "Atak gaya" : a.state === "stopped" ? "Ruk gaya" : "Ho gaya";
  const actElapsed = a => { const end = a.ended > 0 ? a.ended : Date.now(); const sec = Math.max(0, Math.floor((end - a.started) / 1000)); return sec < 60 ? sec + "s" : Math.floor(sec / 60) + "m " + (sec % 60) + "s"; };
  $("activity").replaceChildren(...(actItems.length ? [el("div", "Activity", "act-head"), ...actItems.slice(0, 5).map(a => {
    const card = el("article", null, "act-card " + a.state);
    const top = el("div", null, "act-top");
    const title = el("div", null, "act-title"); title.append(el("span", null, "act-dot"), document.createTextNode((a.state === "done" ? "\u2713 " : "") + a.title));
    top.append(title, el("span", actElapsed(a), "act-time"));
    const step = (a.stepNo > 0 ? "Qadam " + a.stepNo + (a.stepTotal > 0 ? " of " + a.stepTotal : "") + " - " : "") + actState(a) + " - " + a.step;
    card.append(top, el("div", step, "act-step"));
    if (a.goal) card.append(el("div", "Goal: " + a.goal, "act-step"));
    if (a.remaining && (a.state === "thinking" || a.state === "working" || a.state === "waiting")) card.append(el("div", "Baqi: " + a.remaining, "act-step"));
    return card;
  })] : []));
  const hero = $("hero"); if (hero) hero.hidden = (s?.chat?.length || 0) > 0;
  const moodSel = $("callMood"); if (moodSel && s?.mood && moodSel.value !== s.mood) moodSel.value = s.mood;
  // Chat: ek hi guftagu, PC+phone+voice+WhatsApp, aakhri 50 snapshot se.
  // Har message par saaf nishan kahan se aya (PC/Mobile/Call/WhatsApp) aur waqt.
  const msgs = s?.chat ?? [];
  const src = m => m.session === "phone" ? "Mobile" : m.session === "wapzen" ? "WhatsApp" : (m.session === "voice" || m.session === "live" || m.session === "call") ? "Call" : "PC";
  const when = m => { const t = m.at > 1e12 ? m.at : m.at * 1000; return t ? " · " + new Date(t).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" }) : ""; };
  const mine = queue.concat(get("sent", []).filter(x => x.at > (s?.at ?? 0))).filter(q => q.kind === "chat");
  $("chat").replaceChildren(
    ...[],
    ...msgs.map(m => { const b = el("div", null, "msg " + (m.who === "owner" ? "mine" : "dost")); b.append(el("small", (m.who === "owner" ? "Tum" : "Dost") + " · " + src(m) + when(m)), el("p", m.text)); return b; }),
    ...mine.map(q => { const b = el("div", null, "msg mine waiting"); b.append(el("small", "Tum · ja raha hai"), el("p", q.text)); return b; })
  );
  const total = msgs.length + mine.length;
  if (total !== lastChat) { lastChat = total; $("chat").scrollTop = $("chat").scrollHeight; }

  phoneScreen.draw();
  const done = new Set(queue.concat(get("sent", [])).filter(q => q.kind === "done").map(q => q.task));
  const finished = (id, title) => { const b = el("button", "Mark done"); b.onclick = () => add({ kind: "done", task: id, title }); return b; };
  const first = s?.leadId && !done.has(s.leadId); $("lead").textContent = !s ? "" : first || !s.leadId ? s.lead : "Done. Your PC will choose what's next."; $("why").textContent = first ? s.why : ""; $("act").replaceChildren(...(first ? [finished(s.leadId, s.lead)] : []));
  $("next").replaceChildren(...(s?.next ?? []).filter(t => !done.has(t.id)).map(t => { const li = el("li", null, t.late ? "late" : ""); li.append(el("span", t.title), el("small", t.when)); li.append(finished(t.id, t.title)); return li; }));
  $("issues").replaceChildren(...(s?.issues?.length ? [el("h2", "Needs attention"), ...s.issues.map(i => { const p = el("p", i.what + " "); p.append(el("span", i.do ?? "", "warn")); return p; })] : []));
  const label = q => q.kind === "done" ? `Done: ${q.title}` : q.kind === "approve" ? "Approve bhej diya" : q.kind === "decline" ? "Reject bhej diya" : q.kind === "stop" ? "Stop bhej diya" : q.kind === "screen" ? "Screen mangi hai" : q.kind === "mood" ? "Mood PC ko bhej diya" : q.text;
  const wait = queue.concat(get("sent", []).filter(x => x.at > (s?.at ?? 0))).filter(q => q.kind !== "chat");
  $("waiting").replaceChildren(...(wait.length ? [el("h2", "Waiting for your PC"), ...wait.map(q => el("p", label(q)))] : []));
}

async function add(item) { put("queue", [...get("queue", []), { ...item, id: crypto.randomUUID(), at: Date.now() }]); draw(); await sync(); for (let i=0;i<6;i++){ await new Promise(r=>setTimeout(r,1000)); await sync(); } }

let busy = false;
async function sync() {
  if (!box || busy) return; busy = true;
  try {
    for (const q of get("queue", [])) { // kept until the server has it; the id makes a repeat harmless
      const r = await call("/v1/inbox", { method: "POST", body: JSON.stringify({ id: q.id, box: await box.seal("inbox:" + q.id, q) }) }); if (!r.ok) throw new Error((await r.json()).error);
      put("queue", get("queue", []).filter(x => x.id !== q.id)); put("sent", [...get("sent", []), q].slice(-50));
    }
    const r = await call("/v1/snapshot"); online = true;
    if (r.ok) { const d = await r.json(); if (d.seq > (get("snap", null)?.seq ?? 0)) { const s = await box.unseal("snapshot:" + d.seq, d.box); geminiKey = s.geminiKey || ""; const { geminiKey: _k, ...rest } = s; put("snap", { ...rest, seq: d.seq }); put("sent", get("sent", []).filter(x => x.at > s.at)); } }
    else if (r.status === 401) { draw(); $("state").textContent = "This phone's access was withdrawn. Pair it again from the PC."; busy = false; return; }
  } catch { online = false; }
  busy = false; draw();
}

$("chatSay").onsubmit = e => { e.preventDefault(); const t = $("chatText").value.trim(); if (!t) return; $("chatText").value = ""; add({ kind: "chat", text: t }); };
$("stopBtn").onclick = () => add({ kind: "stop" });
$("say").onsubmit = e => { e.preventDefault(); const t = $("text").value.trim(); if (!t) return; $("text").value = ""; add({ kind: document.querySelector("[name=kind]:checked").value, text: t }); };
addEventListener("online", sync); document.addEventListener("visibilitychange", () => { if (!document.hidden) sync(); }); setInterval(() => { if (!document.hidden) sync(); }, 5000);
const phoneScreen = initPhoneScreen({ enqueue: item => add(item), getSnapshot: () => get("snap", null), getPending: () => get("queue", []).concat(get("sent", [])) });
initPhoneCall({ enqueueChat: item => add(item), getSnapshot: snapshot });
draw(); sync(); navigator.serviceWorker?.register("sw.js");

// ChatGPT shakl + ITACHI globe wiring
const _cs = document.getElementById("callSection"), _ct = document.getElementById("chatText"), _comp = document.getElementById("chatSay");
_ct?.addEventListener("input", () => _comp.classList.toggle("typing", _ct.value.trim().length > 0));
document.getElementById("openVoice").onclick = () => _cs.classList.add("open");
document.getElementById("closeVoice").onclick = () => _cs.classList.remove("open");
const _NS = "http://www.w3.org/2000/svg", _ticks = document.getElementById("ticks"), _spokes = document.getElementById("spokes");
if (_ticks) for (let i = 0; i < 120; i++) { const a = i * Math.PI / 60, big = i % 10 === 0, r1 = big ? 172 : 180, l = document.createElementNS(_NS, "line"); l.setAttribute("x1", 200 + r1 * Math.cos(a)); l.setAttribute("y1", 200 + r1 * Math.sin(a)); l.setAttribute("x2", 200 + 188 * Math.cos(a)); l.setAttribute("y2", 200 + 188 * Math.sin(a)); l.setAttribute("stroke", big ? "#7dd3fc" : "#155e75"); l.setAttribute("stroke-width", big ? 2.4 : 1.2); _ticks.appendChild(l); }
if (_spokes) for (let i = 0; i < 72; i++) { const a = i * Math.PI / 36, l = document.createElementNS(_NS, "line"); l.setAttribute("x1", 200 + 36 * Math.cos(a)); l.setAttribute("y1", 200 + 36 * Math.sin(a)); l.setAttribute("x2", 200 + 100 * Math.cos(a)); l.setAttribute("y2", 200 + 100 * Math.sin(a)); l.setAttribute("stroke", i % 3 ? "rgba(125,211,252,.55)" : "rgba(224,242,254,.9)"); l.setAttribute("stroke-width", i % 3 ? 1.4 : 2.2); _spokes.appendChild(l); }
new MutationObserver(() => { const c = document.getElementById("callOrb").className; _cs.dataset.state = c.includes("speaking") ? "speaking" : c.includes("thinking") ? "thinking" : c.includes("working") ? "working" : "listening"; }).observe(document.getElementById("callOrb"), { attributes: true, attributeFilter: ["class"] });
document.querySelectorAll("#quick button").forEach(b => b.onclick = () => {
  if (b.dataset.screen) { document.getElementById("screenSection").scrollIntoView({ behavior: "smooth" }); document.getElementById("screenBtn").click(); }
  else if (b.dataset.cmd) add({ kind: "chat", text: b.dataset.cmd });
});
document.getElementById("screenStopBtn").onclick = () => add({ kind: "stop" });
document.getElementById("tabChat").onclick = () => document.getElementById("main").scrollTo({ top: 0, behavior: "smooth" });
document.getElementById("tabCall").onclick = () => _cs.classList.add("open");
document.getElementById("tabScreen").onclick = () => { document.getElementById("screenSection").scrollIntoView({ behavior: "smooth" }); document.getElementById("screenBtn").click(); };
document.getElementById("tabStop").onclick = () => add({ kind: "stop" });
document.getElementById("menuBtn").onclick = () => { document.getElementById("main").scrollTo({ top: 0, behavior: "smooth" }); sync(); };
document.getElementById("titleBtn").onclick = () => sync();
document.getElementById("newChatBtn").onclick = () => { const c = document.getElementById("chatText"); c.value = ""; c.focus(); };
