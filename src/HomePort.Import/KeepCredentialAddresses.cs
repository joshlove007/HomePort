using System.Text.Json.Nodes;

namespace HomePort.Import;

/// <summary>
/// Keeps a credential HomePort keeps from following an address the import changes: one of <c>storedSecrets</c> (the
/// stored secrets when secrets are skipped, <see cref="ImportOptions.SkipSecrets"/>; none in a full import, where
/// Organizr's replace them) or a credential the section reads from a file (<c>file:/run/secrets/...</c>, which wins over
/// the stored secret at runtime). Given one settings section as saved and as the import would leave it (<c>merged</c>),
/// it puts the saved address and TLS settings back into <c>merged</c> wherever such a credential would otherwise be sent
/// to another address or with weaker TLS, and returns what it kept. HomePort.Web's CredentialBindings knows which
/// settings carry which credential and how each client reads its address.
/// </summary>
public delegate IReadOnlyList<KeptAddress> KeepCredentialAddresses(string section, JsonObject saved, JsonObject merged, IReadOnlySet<string> storedSecrets);

/// <summary>
/// Switches off in <c>merged</c> what an Admin trusted a single sign-on provider with, when the import gives it another
/// address, tenant or client than the <c>saved</c> one, and returns the note for the report; null when nothing went off.
/// HomePort.Web knows what that is, as on the provider's page, and notes there that the connection changed <c>now</c> (<see cref="ProviderConnection"/>).
/// </summary>
public delegate string? ForgetProviderTrust(string section, JsonObject saved, JsonObject merged, DateTime now);

/// <summary>
/// Called in the import's transaction before any setting changes. What it returns is called once they're all written: it holds back
/// every group mapping that has to wait for an Admin, as a save in HomePort does, and returns the notes for the report.
/// HomePort.Web knows which ones those are. An <see cref="ImportException"/> when it can't tell.
/// </summary>
public delegate Task<Func<CancellationToken, Task<IReadOnlyList<string>>>> HoldBackMappings(ImportOptions options, CancellationToken cancellationToken);

/// <summary>
/// One saved address the import kept: the note for the report, and every secret sent to that address. The import
/// neither replaces nor removes those secrets, since Organizr's credentials belong to Organizr's address.
/// </summary>
public sealed record KeptAddress(string Note, IReadOnlyList<string> Secrets);
