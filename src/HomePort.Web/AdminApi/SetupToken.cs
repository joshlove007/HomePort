using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace HomePort.Web.AdminApi;

/// <summary>
/// The one-time setup token of a fresh install (<c>hps_</c> and 43 random characters): made at startup while no Admin
/// exists, valid for <see cref="Lifetime"/>, good for exactly one successful <c>POST /api/admin/v1/setup</c>. Only its
/// hash is kept, in memory: a restart while there's still no Admin makes a new one, and nothing about it is stored in
/// the database. See docs/admin-api.md#setup-token.
/// </summary>
internal sealed class SetupToken(TimeProvider time)
{
    public const string Prefix = "hps_";

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(60);

    private readonly Lock _lock = new();
    private byte[]? _hash;
    private DateTime _expires;
    private bool _claimed;

    /// <summary>When the current token stops working; null when there is none.</summary>
    public DateTime? Expires
    {
        get
        {
            lock (_lock)
            {
                return _hash is null ? null : _expires;
            }
        }
    }

    /// <summary>Whether there's a token that hasn't run out: when false, setup is closed until a restart makes a new one.</summary>
    public bool IsOpen
    {
        get
        {
            lock (_lock)
            {
                return _hash is not null && time.GetUtcNow().UtcDateTime < _expires;
            }
        }
    }

    /// <summary>Makes a new token (replacing any earlier one) and returns it: the only time it exists in clear.</summary>
    public string Issue()
    {
        var token = Prefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        lock (_lock)
        {
            _hash = Hash(token);
            _expires = time.GetUtcNow().UtcDateTime + Lifetime;
            _claimed = false;
        }

        return token;
    }

    /// <summary>Ends the token for good (setup is done, or an Admin appeared another way).</summary>
    public void Close()
    {
        lock (_lock)
        {
            _hash = null;
            _claimed = false;
        }
    }

    /// <summary>
    /// Claims the token for one setup call: true only for the right token, before it expires, while no other call holds
    /// it. The caller then <see cref="Complete"/>s it (it's dead) or <see cref="Release"/>s it (the setup was refused,
    /// for example a weak password, and may be tried again).
    /// </summary>
    public bool TryClaim(string? presented)
    {
        if (presented is null || !presented.StartsWith(Prefix, StringComparison.Ordinal) || presented.Length > 100)
        {
            return false;
        }

        var hash = Hash(presented);
        lock (_lock)
        {
            if (_hash is null || _claimed || time.GetUtcNow().UtcDateTime >= _expires || !CryptographicOperations.FixedTimeEquals(hash, _hash))
            {
                return false;
            }

            _claimed = true;
            return true;
        }
    }

    public void Complete() => Close();

    public void Release()
    {
        lock (_lock)
        {
            _claimed = false;
        }
    }

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
}
