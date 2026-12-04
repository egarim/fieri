using System.Security.Cryptography;
using Fieri.Core;
using Xunit;

// T-FIE-17: the signing primitive is Ed25519 as specified by RFC 8032. These tests use the
// published test vectors, so a signing/verification bug cannot be hidden by the code under test
// agreeing with itself.
public sealed class Ed25519Tests
{
    static byte[] Hex(string value) => Convert.FromHexString(value);

    // RFC 8032 section 7.1, tests 1-3: seed, public key, message and the expected signature.
    [Theory]
    [InlineData(
        "9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60",
        "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a",
        "",
        "e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b")]
    [InlineData(
        "4ccd089b28ff96da9db6c346ec114e0f5b8a319f35aba624da8cf6ed4fb8a6fb",
        "3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c",
        "72",
        "92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00")]
    [InlineData(
        "c5aa8df43f9f837bedb7442f31dcb7b166d38535076f094b85ce3a2e0b4458f7",
        "fc51cd8e6218a1a38da47ed00230f0580816ed13ba3303ac5deb911548908025",
        "af82",
        "6291d657deec24024827e69c3abe01a30ce548a284743a445e3680d7db5ac3ac18ff9b538d16f290ae67f760984dc6594a7c15e9716ed28dc027beceea1ec40a")]
    public void Rfc8032Vectors_DeriveSignAndVerify(string seedHex, string publicHex, string messageHex, string signatureHex)
    {
        var seed = Hex(seedHex);
        var message = Hex(messageHex);
        var publicKey = Hex(publicHex);
        var expected = Hex(signatureHex);

        Assert.Equal(publicKey, Ed25519.PublicKeyFromSeed(seed));
        Assert.Equal(expected, Ed25519.Sign(message, seed, publicKey));
        Assert.True(Ed25519.Verify(message, expected, publicKey));
    }

    [Fact]
    public void TamperedMessageOrSignature_IsRejected()
    {
        var seed = RandomNumberGenerator.GetBytes(32);
        var publicKey = Ed25519.PublicKeyFromSeed(seed);
        var message = "From intention to actuality"u8.ToArray();
        var signature = Ed25519.Sign(message, seed, publicKey);

        Assert.True(Ed25519.Verify(message, signature, publicKey));
        var changedMessage = message.ToArray();
        changedMessage[0] ^= 0x01;
        Assert.False(Ed25519.Verify(changedMessage, signature, publicKey));
        var changedSignature = signature.ToArray();
        changedSignature[0] ^= 0x01;
        Assert.False(Ed25519.Verify(message, changedSignature, publicKey));
        Assert.False(Ed25519.Verify(message, signature, Ed25519.PublicKeyFromSeed(RandomNumberGenerator.GetBytes(32))));
    }
}
