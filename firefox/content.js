// Dans chaque page (et chaque cadre) : repère les lecteurs audio/vidéo, dit à l'extension s'ils jouent et à quel volume,
// et applique pause / lecture / volume demandés depuis Trio.
// shortcut: le son fait sans balise <audio>/<video> (jeux, Web Audio) n'est pas vu ; seul Firefox peut alors couper l'onglet entier.
(() => {
  const seen = new Set();
  let last = null; // dernier lecteur qui a joué : c'est lui que « lecture » relance

  const all = () => {
    for (const e of document.querySelectorAll("video, audio")) seen.add(e);
    for (const e of seen) if (!e.isConnected && e.paused) seen.delete(e);
    return [...seen];
  };
  const used = () => all().filter(e => !e.paused || e.currentTime > 0);
  const ready = () => all().filter(e => e.currentSrc || e.readyState > 0); // lecteur chargé, même jamais lancé

  // Les objets posés par la page (lecteur YouTube, curseur de YouTube Music) ne sont visibles qu'à travers wrappedJSObject dans Firefox.
  const page = e => (e && e.wrappedJSObject) || e;
  const yt = () => {
    const p = page(document.getElementById("movie_player"));
    return p && typeof p.getVolume === "function" && typeof p.setVolume === "function" ? p : null;
  };
  // YouTube Music : son curseur n'a pas la même échelle que le lecteur (curseur 50 → lecteur 20) ; c'est lui que l'utilisateur voit.
  const ytmSlider = () => document.querySelector("ytmusic-player-bar #volume-slider");

  const getVolume = () => {
    const p = yt(), s = ytmSlider();
    if (p && p.isMuted()) return 0;
    if (s && typeof page(s).value === "number") return page(s).value / 100;
    if (p) return p.getVolume() / 100;
    const e = last && last.isConnected ? last : used()[0] || ready()[0];
    return e ? (e.muted ? 0 : e.volume) : 1;
  };
  const setVolume = v => {
    const p = yt(), s = ytmSlider();
    if (s && typeof page(s).value === "number") {
      page(s).value = Math.round(v * 100);
      s.dispatchEvent(new Event("change", { bubbles: true }));
    } else if (p) p.setVolume(Math.round(v * 100));
    else for (const e of all()) { e.volume = v; if (v > 0) e.muted = false; }
    if (p && v > 0 && p.isMuted()) p.unMute();
  };

  const play = () => {
    const list = used(), playing = list.filter(e => !e.paused);
    if (playing.length) { playing.forEach(e => e.pause()); return; }
    const p = yt();
    if (p && typeof p.playVideo === "function") { p.playVideo(); return; } // lance aussi une vidéo jamais démarrée
    const e = last && last.isConnected ? last : list[0] || ready()[0];
    e?.play().catch(() => {});
  };

  let timer = 0;
  const report = () => {
    clearTimeout(timer);
    timer = setTimeout(() => {
      const m = used();
      browser.runtime.sendMessage({ type: "state", has: m.length > 0 || ready().length > 0 || !!yt(), playing: m.some(e => !e.paused), volume: getVolume() }).catch(() => {});
    }, 100);
  };

  for (const ev of ["play", "pause", "ended", "emptied", "loadedmetadata", "volumechange"])
    document.addEventListener(ev, e => {
      const t = e.target;
      if (!(t instanceof HTMLMediaElement)) return;
      seen.add(t);
      if (ev === "play") last = t;
      report();
    }, true);

  browser.runtime.onMessage.addListener(m => {
    if (m.cmd === "toggle") play();
    else if (m.cmd === "volume") setVolume(Math.min(1, Math.max(0, m.volume)));
    else if (m.cmd === "hello") report();
  });

  report();
})();
