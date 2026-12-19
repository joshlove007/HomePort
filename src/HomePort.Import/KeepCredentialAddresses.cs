using System.Text.Json.Nodes;

namespace HomePort.Import;

/// <summary>
/// Keeps a credential HomePort keeps from following an address the import changes: one of <c>storedSecrets</c> (the
/// stored secrets when secrets are skipped, <see cref="ImportOptions.SkipSecrets"/>; none in a full import, where
/// Organizr's replace them) or a credential the section reads from a file (<c>file:/run/secrets/...</c>, which wins over
/// the stored secret at runtime). Given one settings section as saved and as the import would leave it (<c>merged</c>),
/// it puts the saved address and TLS settings back into <c>merged</c> wherever such a credential would otherwise be sent
/// to another address or with weaker TLS, and returns a note for the report about each. HomePort.Web's
/// CredentialBindings knows which settings carry which credential and how each client reads its address.
/// </summary>
public delegate IReadOnlyList<string> KeepCredentialAddresses(string section, JsonObject saved, JsonObject merged, IReadOnlySet<string> storedSecrets);
