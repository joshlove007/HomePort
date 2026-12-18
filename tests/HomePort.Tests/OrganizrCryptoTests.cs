using HomePort.Import;

namespace HomePort.Tests;

public sealed class OrganizrCryptoTests
{
    [Theory]
    [InlineData("made-up-hash-for-tests")] // 16 bytes or more: IV is its first 16 bytes
    [InlineData("short")] // fewer: IV topped up from the fixed string
    [InlineData("häsh-ü-ß")] // non-ASCII: key and IV are worked out on UTF-8 bytes, not characters
    [InlineData("a-made-up-hash-longer-than-thirty-two-bytes")] // key cut to 32 bytes
    public void Decrypts_what_organizr_encrypted(string organizrHash)
    {
        var stored = OrganizrFixture.Encrypt(organizrHash, "pässword with spaces");

        Assert.True(OrganizrCrypto.TryDecrypt(organizrHash, stored, out var plaintext));
        Assert.Equal("pässword with spaces", plaintext);
    }

    [Theory]
    [InlineData("plain text that was never encrypted")]
    [InlineData("YWJj")] // valid Base64, but not a whole cipher block
    [InlineData("")]
    public void Values_that_arent_ciphertext_fail(string stored)
    {
        Assert.False(OrganizrCrypto.TryDecrypt(OrganizrFixture.OrganizrHash, stored, out _));
    }

    [Fact]
    public void The_wrong_hash_fails()
    {
        var stored = OrganizrFixture.Encrypt("one-made-up-hash", "secret value");

        Assert.False(OrganizrCrypto.TryDecrypt("another-made-up-hash", stored, out _));
    }
}
