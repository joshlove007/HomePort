// The drop zone on static pages (Components/Shared/DropZone.razor without OnChange): shows the chosen file's name and
// size, previews a chosen picture, warns about a file that is too big (and stops the form sending it) or of the wrong
// kind, and lights the zone up while a file is dragged over it. Without this script the zone still works as a plain
// file input. Event delegation on document, so it needs no set-up per zone.
(() => {
  const zoneOf = node => node instanceof Element ? node.closest('[data-hp-dropzone]') : null;

  const formatSize = bytes => {
    if (bytes < 1024) return `${bytes} bytes`;
    if (bytes < 1024 * 1024) return `${Math.round(bytes / 1024)} KB`;
    const [value, unit] = bytes < 1024 ** 3 ? [bytes / 1024 ** 2, 'MB'] : [bytes / 1024 ** 3, 'GB'];
    return `${value >= 10 ? Math.round(value) : Math.round(value * 10) / 10} ${unit}`;
  };

  // The browser's own reading of accept="": extensions, exact MIME types and image/*.
  const accepts = (accept, file) => {
    const entries = (accept || '').split(',').map(entry => entry.trim().toLowerCase()).filter(Boolean);
    const name = file.name.toLowerCase();
    const type = (file.type || '').toLowerCase();
    return entries.length === 0 || entries.some(entry =>
      entry.startsWith('.') ? name.endsWith(entry)
        : entry.endsWith('/*') ? type.startsWith(entry.slice(0, -1))
          : type === entry);
  };

  const previews = new WeakMap();

  const show = input => {
    const zone = zoneOf(input);
    const id = input.id;
    const chip = document.getElementById(`${id}-file`);
    const problem = document.getElementById(`${id}-problem`);
    const file = input.files && input.files[0];
    const max = Number(zone.dataset.maxBytes || 0);

    let message = '';
    if (file && max > 0 && file.size > max) {
      message = `${file.name} is ${formatSize(file.size)}; the limit is ${zone.dataset.limit}. Choose a smaller file.`;
    } else if (file && !accepts(input.accept, file)) {
      message = `${file.name} doesn't look like the right kind of file, so it may be refused.`;
    }

    // Only the size stops the form: the server would refuse it anyway, after a long upload.
    input.setCustomValidity(file && max > 0 && file.size > max ? message : '');
    if (problem) {
      problem.textContent = message;
      problem.hidden = message === '';
    }

    if (chip) {
      chip.hidden = !file;
      chip.querySelector('[data-hp-dropzone-name]').textContent = file ? file.name : '';
      chip.querySelector('[data-hp-dropzone-size]').textContent = file ? formatSize(file.size) : '';
    }

    const preview = zone.dataset.preview && document.getElementById(zone.dataset.preview);
    if (preview) {
      if (!previews.has(preview)) {
        previews.set(preview, { src: preview.getAttribute('src'), hidden: preview.hidden });
      }

      const original = previews.get(preview);
      if (preview.dataset.objectUrl) {
        URL.revokeObjectURL(preview.dataset.objectUrl);
        delete preview.dataset.objectUrl;
      }

      if (file && file.type.startsWith('image/') && message === '') {
        preview.dataset.objectUrl = URL.createObjectURL(file);
        preview.src = preview.dataset.objectUrl;
        preview.hidden = false;
      } else if (original.src) {
        preview.src = original.src;
        preview.hidden = original.hidden;
      } else {
        preview.removeAttribute('src');
        preview.hidden = true;
      }
    }
  };

  document.addEventListener('change', event => {
    if (event.target instanceof HTMLInputElement && event.target.type === 'file' && zoneOf(event.target)) {
      delete zoneOf(event.target).dataset.dragging;
      show(event.target);
    }
  });

  document.addEventListener('click', event => {
    const clear = event.target instanceof Element ? event.target.closest('[data-hp-dropzone-clear]') : null;
    const input = clear && document.getElementById(clear.dataset.hpDropzoneClear);
    if (input) {
      input.value = '';
      show(input);
      input.focus();
    }
  });

  document.addEventListener('dragenter', event => {
    const zone = zoneOf(event.target);
    if (zone && !zone.dataset.disabled) zone.dataset.dragging = 'true';
  });

  document.addEventListener('dragleave', event => {
    const zone = zoneOf(event.target);
    if (zone && !zone.contains(event.relatedTarget)) delete zone.dataset.dragging;
  });

  document.addEventListener('drop', event => {
    const zone = zoneOf(event.target);
    if (zone) delete zone.dataset.dragging;
  });
})();
