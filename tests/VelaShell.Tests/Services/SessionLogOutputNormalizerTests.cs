using System.Text;
using VelaShell.Services;

namespace VelaShell.Tests.Services;

[TestClass]
public sealed class SessionLogOutputNormalizerTests
{
    [TestMethod]
    public void RendersSplitAnsiAndReadlineOutputAsPlainText()
    {
        var written = new List<byte[]>();
        using var normalizer = new SessionLogOutputNormalizer(Encoding.UTF8, chunk => written.Add(chunk));
        string raw = "\x1b]0;user@hosta:~\x07[prompt]$ echo ''\bX'\x1b[1C\r\n\x1b[31m中\x1b[0m文\r\n";

        foreach (byte value in Encoding.UTF8.GetBytes(raw))
        {
            normalizer.Write([value]);
        }

        string result = Encoding.UTF8.GetString([.. written.SelectMany(chunk => chunk)]);
        Assert.AreEqual("[prompt]$ echo 'X'\n中文\n", result);
        Assert.DoesNotContain('\x1b', result);
        Assert.DoesNotContain('\b', result);
    }

    [TestMethod]
    public void AppliesEraseAndConcealBeforeWritingTheTranscript()
    {
        var written = new List<byte[]>();
        using var normalizer = new SessionLogOutputNormalizer(Encoding.UTF8, chunk => written.Add(chunk));
        normalizer.Write(Encoding.UTF8.GetBytes("stale\r\x1b[2Kfinal\r\n\x1b[8mhidden\x1b[0mvisible\r\n"));

        string result = Encoding.UTF8.GetString([.. written.SelectMany(chunk => chunk)]);
        Assert.AreEqual("final\nvisible\n", result);
    }
}
