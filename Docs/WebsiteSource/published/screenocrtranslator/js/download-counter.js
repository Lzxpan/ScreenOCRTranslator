/* 只讀取 GitHub 公開下載統計；不攔截下載、不傳送身分資料或金鑰。 */
(async () => {
  'use strict';
  const groups = [...document.querySelectorAll('[data-download-counts]')];
  if (!groups.length) return;
  const kinds = ['program', 'source'];
  const key = 'screenocr-download-counts';
  const lifetime = 5 * 60 * 1000;
  const valid = n => Number.isSafeInteger(n) && n >= 0;
  function render(counts, state) {
    for (const group of groups) {
      for (let i = 0; i < kinds.length; i++) {
        const node = group.querySelector(`[data-count="${kinds[i]}"]`);
        if (node) node.textContent = valid(counts[i]) ? counts[i].toLocaleString('zh-TW') + ' 次' : '暫時無法讀取';
      }
      group.dataset.state = state;
      group.setAttribute('aria-busy', 'false');
    }
  }
  try {
    const selectors = ['#home-download-exe, #download-exe', '#home-download-source, #download-source'];
    const items = selectors.map((selector, i) => {
      const link = document.querySelector(selector);
      if (!link) throw Error('Missing download link');
      const url = new URL(link.href);
      const path = url.pathname.match(/^\/Lzxpan\/ScreenOCRTranslator\/releases\/download\/([^/]+)\/([^/]+)$/i);
      const name = path && decodeURIComponent(path[2]);
      const allowed = i === 0 ? /^ScreenOCRTranslator.*\.exe$/i : /^ScreenOCRTranslator.*-source\.zip$/i;
      if (url.protocol !== 'https:' || url.hostname !== 'github.com' || url.username || url.password || !path || !allowed.test(name)) throw Error('Unsupported download link');
      url.search = ''; url.hash = '';
      return {url: url.href, api: 'https://api.github.com/repos/Lzxpan/ScreenOCRTranslator/releases/tags/' + encodeURIComponent(decodeURIComponent(path[1]))};
    });
    const urls = items.map(item => item.url);
    try {
      const cached = JSON.parse(sessionStorage.getItem(key));
      const age = Date.now() - cached.at;
      if (Number.isFinite(age) && age >= 0 && age < lifetime && JSON.stringify(cached.urls) === JSON.stringify(urls) && Array.isArray(cached.counts) && cached.counts.length === 2 && cached.counts.every(valid)) {
        render(cached.counts, 'ready'); return;
      }
    } catch { /* 儲存不可用時仍直接讀取公開統計。 */ }
    for (const group of groups) group.setAttribute('aria-busy', 'true');
    const requests = new Map();
    async function release(api) {
      const controller = new AbortController();
      const timer = setTimeout(() => controller.abort(), 8000);
      try {
        const response = await fetch(api, {headers: {Accept: 'application/vnd.github+json'}, credentials: 'omit', referrerPolicy: 'no-referrer', signal: controller.signal});
        if (!response.ok) throw Error('Statistics unavailable');
        const data = await response.json();
        if (!Array.isArray(data.assets)) throw Error('Invalid release metadata');
        return data.assets;
      } finally { clearTimeout(timer); }
    }
    const counts = await Promise.all(items.map(async item => {
      if (!requests.has(item.api)) requests.set(item.api, release(item.api));
      try {
        const assets = await requests.get(item.api);
        const asset = assets.find(asset => asset.browser_download_url === item.url && asset.state === 'uploaded');
        return valid(asset?.download_count) ? asset.download_count : null;
      } catch { return null; }
    }));
    render(counts, counts.every(valid) ? 'ready' : 'unavailable');
    if (counts.every(valid)) {
      try { sessionStorage.setItem(key, JSON.stringify({at: Date.now(), urls, counts})); } catch { /* 不要求啟用瀏覽器儲存。 */ }
    }
  } catch { render([null, null], 'unavailable'); }
})();
