using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace _1210M14R10.Tests;

/// <summary>セキュリティ・信頼性監査で修正した項目の回帰テスト。</summary>
public sealed class AuditSecurityFixesTests
{
    [Fact]
    public void P2PFileReceiver_GetHotSyncPath_RejectsPathTraversal()
    {
        Assert.Throws<ArgumentException>(() => P2PFileReceiver.GetHotSyncPath(@"..\evil.txt"));
        Assert.Throws<ArgumentException>(() => P2PFileReceiver.GetHotSyncPath("sub/evil.txt"));
        Assert.Throws<ArgumentException>(() => P2PFileReceiver.GetHotSyncPath(@"C:\Windows\win.ini"));
        Assert.Throws<ArgumentException>(() => P2PFileReceiver.GetHotSyncPath(".."));
        Assert.Throws<ArgumentException>(() => P2PFileReceiver.GetHotSyncPath("file.txt:ads"));

        string valid = P2PFileReceiver.GetHotSyncPath("vision_engine.py");
        Assert.EndsWith("vision_engine.py", valid, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DropShelfStore_ForcedUrlKind_DoesNotUpgradeUnsafeTextToUrl()
    {
        string dir = Path.Combine(Path.GetTempPath(), "XedroShelfTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new DropShelfStore(dir);
            ShelfItem? item = store.AddTextOrUrl("file:///C:/Windows/System32/calc.exe", forcedKind: ShelfItemKind.Url);
            Assert.NotNull(item);
            Assert.Equal(ShelfItemKind.Text, item!.Kind);
            Assert.EndsWith(".txt", item.FilePath, StringComparison.OrdinalIgnoreCase);
            store.Clear();
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TransferHistoryStore_EncryptsTextContentWithDpapiOnDisk_AndRoundTrips()
    {
        string dir = Path.Combine(Path.GetTempPath(), "XedroTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string historyPath = Path.Combine(dir, "transfer_history.json");
            const string secretText = "SuperSecretPassword-12345!";

            var store = new TransferHistoryStore(historyPath);
            store.Add(
                TransferDirection.Send,
                "PeerA",
                TransferEntryKind.Text,
                "Clipboard text",
                null,
                secretText,
                secretText.Length,
                "LAN",
                true);

            // ディスク上の JSON には平文が含まれず dpapi: プレフィックスで暗号化されていること
            string rawJson = File.ReadAllText(historyPath, Encoding.UTF8);
            Assert.DoesNotContain(secretText, rawJson, StringComparison.Ordinal);
            Assert.Contains("dpapi:", rawJson, StringComparison.Ordinal);

            // 再読み込みで元の平文に復号されること
            var reloaded = new TransferHistoryStore(historyPath);
            reloaded.Load();
            Assert.Single(reloaded.Entries);
            Assert.Equal(secretText, reloaded.Entries[0].TextContent);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SmartZipPolicy_SkipsAdsAndReservedDeviceNames()
    {
        string dir = Path.Combine(Path.GetTempPath(), "XedroZipTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string zipPath = Path.Combine(dir, "test.zip");
            using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                WriteEntry(archive, "safe.txt", "ok");
                WriteEntry(archive, "evil.txt:Zone.Identifier", "ads");
                WriteEntry(archive, "CON.txt", "reserved");
                WriteEntry(archive, "sub/NUL", "reserved2");
            }

            SmartZipPolicy.ZipExtractResult result = SmartZipPolicy.ExtractZipSafely(zipPath);

            Assert.Equal(1, result.ExtractedFiles);
            Assert.True(result.SkippedEntries >= 3);
            Assert.True(File.Exists(Path.Combine(result.OutputDirectory, "safe.txt")));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static void WriteEntry(ZipArchive archive, string name, string content)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
        writer.Write(content);
    }
}
