// Injected into the panel WebView on Windows. Android turns mouse into touch so #pager
// scroll-snap works; WebView2 does not — this adds click-drag page sliding + wheel.
(() => {
  const boot = () => {
    const pager = document.getElementById('pager');
    if (!pager || pager.dataset.desktopNav === '1') return;
    pager.dataset.desktopNav = '1';

    let dragging = false;
    let startX = 0;
    let startScroll = 0;
    let startPage = 0;
    let moved = false;
    let pointerId = null;

    const pageCount = () => pager.querySelectorAll(':scope > .page').length;
    const pageW = () => pager.clientWidth || window.innerWidth || 1;
    const snapTo = (i, instant) => {
      const n = pageCount();
      if (n < 1) return;
      i = Math.max(0, Math.min(n - 1, i));
      const left = i * pageW();
      if (instant) pager.scrollLeft = left;
      else pager.scrollTo({ left, behavior: 'smooth' });
    };

    pager.addEventListener('pointerdown', (e) => {
      if (e.pointerType === 'touch') return;
      if (e.button !== 0) return;
      if (e.target.closest?.('input, textarea, select, button, a, [contenteditable], .s-list, .vb, .bar, .radio-carousel-track, .ac-dial, .dot, #dots')) return;
      dragging = true;
      moved = false;
      startX = e.clientX;
      startScroll = pager.scrollLeft;
      startPage = Math.round(pager.scrollLeft / pageW());
      pointerId = e.pointerId;
      try { pager.setPointerCapture(e.pointerId); } catch (_) { /* ignore */ }
      pager.style.scrollSnapType = 'none';
      pager.style.cursor = 'grabbing';
    });

    pager.addEventListener('pointermove', (e) => {
      if (!dragging || e.pointerId !== pointerId) return;
      const dx = e.clientX - startX;
      if (Math.abs(dx) > 4) moved = true;
      pager.scrollLeft = startScroll - dx;
    });

    const endDrag = (e) => {
      if (!dragging || (e && pointerId != null && e.pointerId !== pointerId)) return;
      dragging = false;
      pager.style.cursor = '';
      try { if (pointerId != null) pager.releasePointerCapture(pointerId); } catch (_) { /* ignore */ }
      pointerId = null;
      const n = pageCount();
      if (n < 2) {
        pager.style.scrollSnapType = '';
        return;
      }
      const dx = (e?.clientX ?? startX) - startX;
      let page = Math.round(pager.scrollLeft / pageW());
      if (moved && Math.abs(dx) >= 40 && Math.abs(dx) > Math.abs((e?.clientY ?? 0) - 0) * 0.5) {
        if (dx < 0 && startPage >= n - 1) page = 0;
        else if (dx > 0 && startPage <= 0) page = n - 1;
        else if (dx < 0) page = Math.min(n - 1, startPage + 1);
        else page = Math.max(0, startPage - 1);
      }
      pager.style.scrollSnapType = '';
      snapTo(page, false);
    };

    pager.addEventListener('pointerup', endDrag);
    pager.addEventListener('pointercancel', endDrag);
    pager.addEventListener('lostpointercapture', () => {
      if (dragging) {
        dragging = false;
        pager.style.cursor = '';
        pager.style.scrollSnapType = '';
        snapTo(Math.round(pager.scrollLeft / pageW()), false);
      }
    });

    // Horizontal wheel / shift+wheel → flip pages (trackpads often send wheel deltas)
    pager.addEventListener('wheel', (e) => {
      if (pageCount() < 2) return;
      const dx = e.deltaX !== 0 ? e.deltaX : (e.shiftKey ? e.deltaY : 0);
      if (dx === 0) return;
      e.preventDefault();
      const cur = Math.round(pager.scrollLeft / pageW());
      if (dx > 0) snapTo(cur + 1 >= pageCount() ? 0 : cur + 1, false);
      else snapTo(cur - 1 < 0 ? pageCount() - 1 : cur - 1, false);
    }, { passive: false });
  };

  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', () => setTimeout(boot, 0));
  else setTimeout(boot, 0);
  // main.js rebuilds the pager; re-bind shortly after load and when DOM settles
  setInterval(boot, 2000);
})();
