using System.Security.Cryptography;
using CsCheck;
using Microsoft.AspNetCore.WebUtilities;
using MusicHoarder.Api.Notifications;

namespace MusicHoarder.Api.Tests.Notifications;

public class WebPushCryptoPropertyTests
{
    // A leading byte in 1..0xFE keeps the scalar nonzero and below the P-256 group order.
    private static readonly Gen<byte[]> Scalar =
        Gen.Select(Gen.Byte[1, 0xFE], Gen.Byte.Array[31], (head, tail) => (byte[])[head, .. tail]);

    [Fact]
    [Trait("Regression", "36bdf795")]
    public void A_private_key_imports_only_beside_its_own_public_key()
    {
        Gen.Select(Scalar, Scalar)
            .Where((own, other) => !own.AsSpan().SequenceEqual(other))
            .Sample((own, other) =>
            {
                var publicKey = PublicKeyOf(own);
                using (WebPushCrypto.ImportVapidKey(publicKey, WebEncoders.Base64UrlEncode(own))) { }
                Assert.ThrowsAny<CryptographicException>(
                    () => WebPushCrypto.ImportVapidKey(publicKey, WebEncoders.Base64UrlEncode(other)).Dispose());
            }, iter: 50);
    }

    private static string PublicKeyOf(byte[] scalar)
    {
        using var key = ECDsa.Create();
        key.ImportParameters(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = scalar });
        var q = key.ExportParameters(includePrivateParameters: false).Q;
        return WebEncoders.Base64UrlEncode([0x04, .. q.X!, .. q.Y!]);
    }
}
