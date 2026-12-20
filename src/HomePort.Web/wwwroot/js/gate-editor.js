// Admin > Gate: Escape closes the app editor panel (GateAppEditor.razor), unless it is closing an open menu first.
export function watch(panel, dotnet) {
  const onKey = event => {
    if (event.key !== 'Escape' || event.defaultPrevented || document.querySelector('.mud-popover-open')) {
      return;
    }

    event.preventDefault();
    dotnet.invokeMethodAsync('EscapePressed');
  };

  panel.addEventListener('keydown', onKey);
  return { stop: () => panel.removeEventListener('keydown', onKey) };
}
