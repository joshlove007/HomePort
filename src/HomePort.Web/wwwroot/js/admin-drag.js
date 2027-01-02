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

  // A row, not the strip over a list's first one.
  const rowOf = event => event.target instanceof Element
    ? event.target.closest('.mud-drop-item[draggable="true"]:not(.mud-drop-item-preview-start)') : null;

  // A cancelled touch whose drag is still to be ended. Only a new drag makes that unnecessary, and only a finger on a row
  // or a dragstart is one: a tap anywhere else, or a mouse or pen that is just pressed, leaves the old one to end.
  let waiting;
  // The browser's own drag, which a long press on a row starts on phones and tablets too. It takes the touch for that, so a
  // touchcancel comes with it, but the drag goes on to a drop and a dragend of its own.
  let browserDrags = false;
  document.addEventListener('dragstart', event => {
    if (rowOf(event)) {
      browserDrags = true;
      clearTimeout(waiting);
    }
  }, { capture: true, passive: true });
  document.addEventListener('dragend', () => { browserDrags = false; }, { capture: true, passive: true });
  document.addEventListener('touchstart', event => {
    if (event.touches.length === 1) {
      browserDrags = false;
    }
    if (rowOf(event)) {
      clearTimeout(waiting);
    }
  }, { capture: true, passive: true });

  // The phone can take a touch away (a call, a system gesture). MudBlazor doesn't listen for that, so its drag would go
  // on without a finger and the drop strips would keep taking clicks. It does listen for the end of a mouse's drag, which
  // puts the row back when nothing was dropped.
  document.addEventListener('touchcancel', event => {
    const item = rowOf(event);
    if (!item || browserDrags) {
      return;
    }
    // Counted in tries, not time: a call can stop the whole page for longer than any wait here, and the server's answer may
    // only get in after that.
    let tries = 200;
    const end = () => {
      if (!item.isConnected) {
        return;
      }
      // The server marks the row once the drag has started there; ending it earlier would end nothing.
      if (item.classList.contains('hp-dragging')) {
        // Blazor drops a drag event without a dataTransfer.
        const event = new MouseEvent('dragend', { bubbles: true });
        Object.defineProperty(event, 'dataTransfer', { value: { dropEffect: 'none', effectAllowed: 'none', files: [], items: [], types: [] } });
        item.dispatchEvent(event);
      } else if (tries-- > 0) {
        waiting = setTimeout(end, 50);
      }
    };
    // Not at once: the browser's dragstart may come just after.
    clearTimeout(waiting);
    waiting = setTimeout(end, 250);
  }, { passive: true });
})();
