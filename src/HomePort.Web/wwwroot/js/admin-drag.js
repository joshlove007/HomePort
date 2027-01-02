// Dragging rows with a finger on admin pages (MudBlazor's drop lists; the rest is in css/admin.css).
(() => {
  'use strict';

  if (window.HomePortDrag) {
    return;
  }
  window.HomePortDrag = true;

  // What was used last, for the styles: kept after the finger leaves, because the server asks where it was after that.
  document.addEventListener('pointerdown', event => {
    document.documentElement.toggleAttribute('data-hp-touch', event.pointerType === 'touch' || event.pointerType === 'pen');
  }, { capture: true, passive: true });

  // A new touch is a new drag, which a cancelled one before it mustn't end.
  let waiting;
  document.addEventListener('touchstart', () => clearTimeout(waiting), { capture: true, passive: true });

  // The phone can take a touch away (a call, a system gesture). MudBlazor doesn't listen for that, so its drag would go
  // on without a finger and the drop strips would keep taking clicks. It does listen for the end of a mouse's drag, which
  // puts the row back when nothing was dropped.
  document.addEventListener('touchcancel', event => {
    const item = event.target instanceof Element ? event.target.closest('.mud-drop-item[draggable="true"]') : null;
    if (!item) {
      return;
    }
    // The server marks the row once the drag has started there; ending it earlier would end nothing.
    const until = Date.now() + 10000;
    const end = () => {
      if (!item.isConnected || Date.now() > until) {
        return;
      }
      if (item.classList.contains('hp-dragging')) {
        // Blazor drops a drag event without a dataTransfer.
        const event = new MouseEvent('dragend', { bubbles: true });
        Object.defineProperty(event, 'dataTransfer', { value: { dropEffect: 'none', effectAllowed: 'none', files: [], items: [], types: [] } });
        item.dispatchEvent(event);
      } else {
        waiting = setTimeout(end, 50);
      }
    };
    end();
  }, { passive: true });
})();
