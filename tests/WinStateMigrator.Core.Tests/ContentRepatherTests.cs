using System.Text;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class ContentRepatherTests
{
    [Fact]
    public void RewriteText_HandlesBackslashJsonDoubleBackslashAndForwardSlashWithBoundarySafety()
    {
        var sourceTokens = new Dictionary<string, string>
        {
            ["%SYSTEMDRIVE%"] = "C:",
            ["%USERPROFILE%"] = @"C:\Users\Bob",
            ["%APPDATA%"] = @"C:\Users\Bob\AppData\Roaming"
        };

        var targetTokens = new Dictionary<string, string>
        {
            ["%SYSTEMDRIVE%"] = "D:",
            ["%USERPROFILE%"] = @"D:\Users\Alice",
            ["%APPDATA%"] = @"E:\RoamingRedirected"
        };

        var repather = new ContentRepather(sourceTokens, targetTokens);

        var rawConfig = """
            {
              "pluginDir": "C:\\Users\\Bob\\AppData\\Roaming\\obs-studio\\plugins",
              "sshKey": "C:/Users/Bob/.ssh/id_ed25519",
              "iniPath": "C:\Users\Bob\Documents\settings.ini",
              "otherUserMustNotChange": "C:\\Users\\Bobby\\Documents\\keep.txt",
              "macAddressMustNotChange": "MAC:C:00:11"
            }
            """;

        var (rewritten, changed) = repather.RewriteText(rawConfig);

        Assert.True(changed);
        Assert.Contains(@"""E:\\RoamingRedirected\\obs-studio\\plugins""", rewritten);
        Assert.Contains(@"""D:/Users/Alice/.ssh/id_ed25519""", rewritten);
        Assert.Contains(@"D:\Users\Alice\Documents\settings.ini", rewritten);
        // Ensure boundary safety: Bobby and MAC:C: were NOT corrupted
        Assert.Contains(@"C:\\Users\\Bobby\\Documents\\keep.txt", rewritten);
        Assert.Contains("MAC:C:00:11", rewritten);
    }

    [Fact]
    public void TryRewriteConfigBytes_PreservesUtf8BomAndSkipsBinaryBuffers()
    {
        var sourceTokens = new Dictionary<string, string> { ["%USERPROFILE%"] = @"C:\Users\OldName" };
        var targetTokens = new Dictionary<string, string> { ["%USERPROFILE%"] = @"C:\Users\NewName" };
        var repather = new ContentRepather(sourceTokens, targetTokens);

        // UTF-8 with BOM
        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        var inputWithBom = utf8Bom.GetPreamble().Concat(utf8Bom.GetBytes(@"path=C:\Users\OldName\saves")).ToArray();
        var (rewrittenBytes, changed) = repather.TryRewriteConfigBytes(inputWithBom);

        Assert.True(changed);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, rewrittenBytes[..3]);
        Assert.Equal(@"path=C:\Users\NewName\saves", Encoding.UTF8.GetString(rewrittenBytes, 3, rewrittenBytes.Length - 3));

        // Binary payload with NUL bytes must not be altered
        var binaryPayload = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x00, 0x43, 0x3A, 0x5C };
        var (outBin, binChanged) = repather.TryRewriteConfigBytes(binaryPayload);
        Assert.False(binChanged);
        Assert.Equal(binaryPayload, outBin);
    }
}
