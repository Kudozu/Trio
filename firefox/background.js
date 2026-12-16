// Fait le lien entre les onglets de Firefox et Trio (sur cet ordinateur seulement, port 47321).
const PORT = 47321;
const tabs = new Map(); // id d'onglet → { frames: Map(idCadre → {has, playing}), title, volume }
let ws = null;

function entry(id) {
  let t = tabs.get(id);
  if (!t) tabs.set(id, t = { frames: new Map(), title: "", volume: 1 });
  return t;
}

function list() {
  const out = [];
  for (const [id, t] of tabs) {
    const f = [...t.frames.values()];
    if (!f.some(x => x.has)) continue;
    out.push({ id, title: t.title || "Onglet sans titre", playing: f.some(x => x.playing), volume: t.volume });
  }
  return out;
}

let pending = 0;
function send() {
  clearTimeout(pending);
  pending = setTimeout(() => {
    if (ws && ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify({ type: "tabs", tabs: list() }));
  }, 50);
}

browser.runtime.onMessage.addListener((m, sender) => {
  if (m.type !== "state" || !sender.tab) return;
  const t = entry(sender.tab.id);
  t.title = sender.tab.title;
  t.frames.set(sender.frameId, { has: m.has, playing: m.playing });
  send();
});

browser.tabs.onRemoved.addListener(id => { tabs.delete(id); send(); });
browser.tabs.onUpdated.addListener((id, change) => {
  const t = tabs.get(id);
  if (!t) return;
  if (change.status === "loading" && change.url) { t.frames.clear(); t.volume = 1; } // nouvelle page
  if (change.title) t.title = change.title;
  send();
});

function connect() {
  ws = new WebSocket(`ws://127.0.0.1:${PORT}/`);
  ws.onopen = () => {
    // Les pages ouvertes avant l'extension ou avant Trio redisent ce qu'elles jouent.
    browser.tabs.query({}).then(all => all.forEach(t => browser.tabs.sendMessage(t.id, { cmd: "hello" }).catch(() => {})));
    send();
  };
  ws.onmessage = e => {
    let m;
    try { m = JSON.parse(e.data); } catch { return; }
    if (typeof m.tab !== "number") return;
    if (m.cmd === "focus") {
      browser.tabs.update(m.tab, { active: true }).then(t => browser.windows.update(t.windowId, { focused: true })).catch(() => {});
      return;
    }
    if (m.cmd === "volume") { const t = tabs.get(m.tab); if (t) t.volume = m.volume; }
    if (m.cmd === "toggle" || m.cmd === "volume") browser.tabs.sendMessage(m.tab, { cmd: m.cmd, volume: m.volume }).catch(() => {});
  };
  ws.onclose = () => { ws = null; setTimeout(connect, 5000); }; // Trio fermé : on réessaie sans bruit
}

connect();
