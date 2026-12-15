// Without JavaScript each screenshot remains an ordinary link to the full image.
if (typeof HTMLDialogElement !== 'undefined' && HTMLDialogElement.prototype.showModal) {
  const viewer = document.createElement('dialog');
  viewer.className = 'viewer';
  viewer.setAttribute('aria-label', '放大實戰圖片');
  const full = document.createElement('button');
  const close = document.createElement('button');
  close.textContent = '關閉 ×';
  const frame = document.createElement('div');
  frame.tabIndex = 0;
  frame.setAttribute('role', 'region');
  frame.setAttribute('aria-label', '圖片檢視區，放大後可捲動');
  const photo = document.createElement('img');
  frame.append(photo);
  viewer.append(full, close, frame);
  document.body.append(viewer);

  function setZoom(large) {
    frame.classList.toggle('full', large);
    full.textContent = large ? '符合視窗' : '放大檢視';
    frame.scrollTo(0, 0);
  }
  const toggle = () => setZoom(!frame.classList.contains('full'));
  full.addEventListener('click', toggle);
  photo.addEventListener('click', toggle);
  close.addEventListener('click', () => viewer.close());
  viewer.addEventListener('click', e => {
    if (e.target === viewer) viewer.close();
  });

  document.querySelectorAll('a[data-zoom]').forEach(link => {
    const label = link.querySelector('img').alt;
    link.setAttribute('aria-label', '放大圖片，' + label);
    link.setAttribute('aria-haspopup', 'dialog');
    link.addEventListener('click', e => {
      if (e.ctrlKey || e.metaKey || e.altKey || e.shiftKey) return;
      e.preventDefault();
      photo.alt = label;
      photo.src = link.href;
      setZoom(false);
      viewer.showModal();
    });
  });
}
