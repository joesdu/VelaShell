using VelaShell.Core.Net;

namespace VelaShell.Core.Tests.Net;

/// <summary>钉住的 TLS 证书指纹:十六进制(冒号 / 空格 / 大小写随意)与 <c>SHA256:</c> 加 Base64 都认,长度不对、字符不对的不认。</summary>
[TestClass]
public sealed class TlsCertificatePinTests
{
    private static readonly byte[] Sample = [.. Enumerable.Range(0, 32).Select(static i => (byte)(i * 7))];

    [TestMethod]
    public void HexAndBase64Forms_ParseToTheSameBytes_AndFormatIsColonSeparatedUpperHex()
    {
        string formatted = TlsCertificatePin.Format(Sample);
        Assert.AreEqual(95, formatted.Length);
        Assert.AreEqual(formatted, formatted.ToUpperInvariant());

        foreach (string text in new[]
                 {
                     formatted,
                     formatted.ToLowerInvariant(),
                     formatted.Replace(":", " "),
                     Convert.ToHexString(Sample),
                     "SHA256:" + Convert.ToBase64String(Sample),
                     "sha256:" + Convert.ToBase64String(Sample).TrimEnd('='),
                     "  " + formatted + "  ",
                 })
        {
            Assert.IsTrue(TlsCertificatePin.TryParse(text, out byte[] hash), text);
            CollectionAssert.AreEqual(Sample, hash, text);
        }
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("AB:CD")]
    [DataRow("SHA256:AAAA")]
    [DataRow("SHA256:@@@@")]
    [DataRow("GG00000000000000000000000000000000000000000000000000000000000000")]
    public void MalformedOrWrongLength_IsRejected(string? text) => Assert.IsFalse(TlsCertificatePin.TryParse(text, out _));
}
