// Admin > Portal > Announcements (AnnouncementsPage.razor). A datetime-local input that is only partly filled in
// reports an empty value, which the page would read as "at once" or "no end". This names the fields that hold such
// an unfinished entry, so the page can say so and refuse to save.
export function unfinished(ids) {
  return ids.filter(id => {
    const input = document.getElementById(id);
    return !!input && !!input.validity && input.validity.badInput;
  });
}
