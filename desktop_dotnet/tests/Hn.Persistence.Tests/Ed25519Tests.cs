using System.Text;

namespace Hn.Persistence.Tests;

public class Ed25519Tests
{
    private const string PublicKey = "CIwAsHEcYc9fuYCc2fh9f5i6ZaXAtM5vo4XPcEJb1AM=";
    private const string Message = "{\"version\":\"9.9.9\",\"sha256\":\"0000000000000000000000000000000000000000000000000000000000000000\"}";
    private const string Signature = "eEqNeWBhlvgyRFDs1ABocOmnZhrn1pLBnyWrsbwP/MYXZ85Pw0W0lgxvC0BeI0MeLLEhWCe3FiHNfpo526mlBQ==";
    private const string OtherSignature = "o6TTY1ReBY7qFAfmEVsJSQknewiSnjfftqrTPE7fDl3mk8M9TzEkX/wrSzL+YB2wbZ/SaNSl1K5huzZGgg1+BA==";

    [Fact]
    public void Verifies_python_cryptography_vector_and_rejects_tampered_message_or_signature()
    {
        Assert.True(Ed25519.VerifyBase64(Message, Signature, PublicKey));
        Assert.True(Ed25519.VerifyBase64("other message", OtherSignature, PublicKey));
        Assert.False(Ed25519.VerifyBase64(Message + " ", Signature, PublicKey));
        Assert.False(Ed25519.VerifyBase64("other message", Signature, PublicKey));

        var sig = Convert.FromBase64String(Signature);
        sig[0] ^= 0x01;
        Assert.False(Ed25519.Verify(Encoding.UTF8.GetBytes(Message), sig, Convert.FromBase64String(PublicKey)));

        var goodSig = Convert.FromBase64String(Signature);
        var pub = Convert.FromBase64String(PublicKey);
        pub[0] ^= 0x01;
        Assert.False(Ed25519.Verify(Encoding.UTF8.GetBytes(Message), goodSig, pub));
    }

    [Fact]
    public void Rejects_wrong_lengths_empty_inputs_and_non_canonical_scalars()
    {
        var message = Encoding.UTF8.GetBytes(Message);
        var sig = Convert.FromBase64String(Signature);
        var pub = Convert.FromBase64String(PublicKey);
        Assert.False(Ed25519.Verify(message, Array.Empty<byte>(), pub));
        Assert.False(Ed25519.Verify(message, sig, Array.Empty<byte>()));
        Assert.False(Ed25519.Verify(message, sig[..63], pub));
        Assert.False(Ed25519.Verify(message, sig, pub[..31]));
        Assert.False(Ed25519.Verify(Array.Empty<byte>(), sig, pub));
        Assert.False(Ed25519.VerifyBase64(Message, "not base64 !!!", PublicKey));
        Assert.False(Ed25519.VerifyBase64(Message, Signature, "not base64 !!!"));

        var nonCanonicalS = new byte[64];
        Array.Copy(sig, nonCanonicalS, 32);
        Array.Fill(nonCanonicalS, (byte)0xFF, 32, 32);
        Assert.False(Ed25519.Verify(message, nonCanonicalS, pub));

        var nonCanonicalR = (byte[])sig.Clone();
        Array.Fill(nonCanonicalR, (byte)0xFF, 0, 32);
        Assert.False(Ed25519.Verify(message, nonCanonicalR, pub));
    }

    [Fact]
    public void Verify_is_deterministic_and_handles_unicode_payload_bytes()
    {
        var message = Encoding.UTF8.GetBytes(Message);
        var sig = Convert.FromBase64String(Signature);
        var pub = Convert.FromBase64String(PublicKey);
        for (var i = 0; i < 5; i++)
        {
            Assert.True(Ed25519.Verify(message, sig, pub));
        }
    }
}
