// Fait le lien entre les onglets de Firefox et Trio (sur cet ordinateur seulement, port 47321).
const PORT = 47321;
const frames = new Map(); // id d'onglet → Map(idCadre → {has, playing, volume})
const wantPlay = new Set(); // onglets pas encore chargés qu'on a demandé de lancer
let ws = null;

// Sites de musique et de vidéo : toujours listés, même pas chargés (onglet restauré) ou rien lancé.
const MEDIA = /(^|\.)(youtube\.com|youtu\.be|spotify\.com|deezer\.com|soundcloud\.com|twitch\.tv|netflix\.com|dailymotion\.com|vimeo\.com)$/;
const isMedia = url => { try { return MEDIA.test(new URL(url).hostname); } catch { return false; } };

async function list() {
  const out = [];
  for (const tab of await browser.tabs.query({})) {
    const f = [...(frames.get(tab.id)?.values() ?? [])];
    if (!f.some(x => x.has) && !isMedia(tab.url)) continue;
    const src = f.find(x => x.playing) || f.find(x => x.has); // volume du cadre qui joue (celui de la page)
    out.push({ id: tab.id, title: tab.title || "Onglet sans titre", playing: f.some(x => x.playing), volume: src?.volume ?? 1 });
  }
  return out;
}

let pending = 0;
function send() {
  clearTimeout(pending);
  pending = setTimeout(async () => {
    if (ws && ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify({ type: "tabs", tabs: await list() }));
  }, 50);
}

browser.runtime.onMessage.addListener((m, sender) => {
  if (m.type !== "state" || !sender.tab) return;
  const id = sender.tab.id;
  if (!frames.has(id)) frames.set(id, new Map());
  frames.get(id).set(sender.frameId, { has: m.has, playing: m.playing, volume: m.volume });
  if (m.has && !m.playing && wantPlay.delete(id)) browser.tabs.sendMessage(id, { cmd: "toggle" }).catch(() => {}); // chargé : on lance
  send();
});

browser.tabs.onRemoved.addListener(id => { frames.delete(id); wantPlay.delete(id); send(); });
browser.tabs.onUpdated.addListener((id, change) => {
  if (change.status === "loading" && change.url) frames.delete(id); // nouvelle page
  if ("title" in change || "url" in change || "discarded" in change || "status" in change) send();
});

function toggle(id) {
  const f = [...(frames.get(id)?.values() ?? [])];
  if (f.some(x => x.has)) { browser.tabs.sendMessage(id, { cmd: "toggle" }).catch(() => {}); return; }
  wantPlay.add(id); // pas encore chargé : on le charge, puis on lance dès que le lecteur est là
  browser.tabs.get(id).then(t => t.discarded ? browser.tabs.reload(id) : browser.tabs.sendMessage(id, { cmd: "hello" })).catch(() => {});
  setTimeout(() => wantPlay.delete(id), 30000);
}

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
    if (m.cmd === "list") { send(); return; } // panneau de Trio ouvert : liste à jour tout de suite
    if (typeof m.tab !== "number") return;
    if (m.cmd === "focus") {
      browser.tabs.update(m.tab, { active: true }).then(t => browser.windows.update(t.windowId, { focused: true })).catch(() => {});
      return;
    }
    if (m.cmd === "toggle") toggle(m.tab);
    else if (m.cmd === "volume") browser.tabs.sendMessage(m.tab, { cmd: "volume", volume: m.volume }).catch(() => {});
  };
  ws.onclose = () => { ws = null; setTimeout(connect, 2000); }; // Trio fermé ou relancé : on réessaie sans bruit
}

connect();
