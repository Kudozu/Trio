// Dans chaque page (et chaque cadre) : repère les lecteurs audio/vidéo, dit à l'extension s'ils jouent,
// et applique pause / lecture / volume demandés depuis Trio.
// shortcut: le son fait sans balise <audio>/<video> (jeux, Web Audio) n'est pas vu ; seul Firefox peut alors couper l'onglet entier.
(() => {
  const seen = new Set();
  let last = null;     // dernier lecteur qui a joué : c'est lui que « lecture » relance
  let volume = null;   // volume choisi dans Trio pour cet onglet (0 à 1), null = celui de la page

  const all = () => {
    for (const e of document.querySelectorAll("video, audio")) seen.add(e);
    for (const e of seen) if (!e.isConnected && e.paused) seen.delete(e);
    return [...seen];
  };
  const used = () => all().filter(e => !e.paused || e.currentTime > 0);

  let timer = 0;
  const report = () => {
    clearTimeout(timer);
    timer = setTimeout(() => {
      const m = used();
      browser.runtime.sendMessage({ type: "state", has: m.length > 0, playing: m.some(e => !e.paused) }).catch(() => {});
    }, 100);
  };

  for (const ev of ["play", "pause", "ended", "emptied", "loadedmetadata"])
    document.addEventListener(ev, e => {
      const t = e.target;
      if (!(t instanceof HTMLMediaElement)) return;
      seen.add(t);
      if (ev === "play") { last = t; if (volume !== null) t.volume = volume; }
      report();
    }, true);

  browser.runtime.onMessage.addListener(m => {
    const list = used();
    if (m.cmd === "toggle") {
      const playing = list.filter(e => !e.paused);
      if (playing.length) playing.forEach(e => e.pause());
      else (last && last.isConnected ? last : list[0])?.play().catch(() => {});
    } else if (m.cmd === "volume") {
      volume = Math.min(1, Math.max(0, m.volume));
      for (const e of all()) e.volume = volume;
    } else if (m.cmd === "hello") report();
  });

  report();
})();
