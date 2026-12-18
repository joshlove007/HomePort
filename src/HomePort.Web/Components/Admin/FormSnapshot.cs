using System.Text.Json;

namespace HomePort.Web.Components.Admin;

/// <summary>
/// What a settings form held when it was loaded or last saved, so the page knows whether it has unsaved changes
/// (<see cref="UnsavedChangesBar"/>) and can put them back. It compares the form as JSON, so every value the form
/// edits counts, nested settings classes included.
/// </summary>
internal sealed class FormSnapshot
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private string? _saved;

    /// <summary>Remembers <paramref name="form"/> as saved: call it after loading and after a successful save.</summary>
    public void Take(object form) => _saved = Serialize(form);

    /// <summary>Whether <paramref name="form"/> differs from what was saved. False before anything was taken.</summary>
    public bool IsDirty(object? form) => _saved is not null && form is not null && Serialize(form) != _saved;

    /// <summary>A fresh copy of the saved form, for Discard.</summary>
    public T Restore<T>()
        where T : class =>
        JsonSerializer.Deserialize<T>(_saved ?? throw new InvalidOperationException("Nothing was saved yet."), Json)!;

    /// <summary>
    /// A deep copy of <paramref name="form"/> as it is now, for a save: the page stays editable while it saves, so
    /// write the copy and <see cref="Take"/> it afterwards; anything edited meanwhile then still counts as unsaved.
    /// </summary>
    public static T Copy<T>(T form)
        where T : class =>
        (T)JsonSerializer.Deserialize(Serialize(form), form.GetType(), Json)!;

    private static string Serialize(object form) => JsonSerializer.Serialize(form, form.GetType(), Json);
}
