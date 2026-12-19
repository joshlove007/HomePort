using System.Text.Json.Nodes;

namespace HomePort.Import;

/// <summary>
/// For an import that skips secrets (<see cref="ImportOptions.SkipSecrets"/>), where the credentials HomePort already
/// stores stay: given one settings section as saved and as the import would leave it (<c>merged</c>), puts the saved
/// connection settings back into <c>merged</c> wherever a stored credential (its name in <c>storedSecrets</c>) would
/// otherwise be sent to another address or with a weaker certificate check, and returns a note for the report about each.
/// HomePort.Web's CredentialBindings knows which settings carry which credential and how each client reads its URL.
/// </summary>
public delegate IReadOnlyList<string> KeepCredentialAddresses(string section, JsonObject saved, JsonObject merged, IReadOnlySet<string> storedSecrets);
