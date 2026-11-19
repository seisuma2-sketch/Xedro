using System;
using System.IO;
using Xunit;

namespace _1210M14R10.Tests;

public sealed class TransferHistoryStoreTests
{
    [Fact]
    public void AddAndLoad_PersistsAndRotatesUnpinnedOnly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "1210M14R10_HistTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string path = Path.Combine(tempDir, TransferHistoryStore.FileName);
            var store = new TransferHistoryStore(path, maxEntries: 10);

            TransferHistoryEntry pinned = store.Add(TransferDirection.Send, "PC-A", TransferEntryKind.File, "template.docx", new[] { @"C:\tmp\template.docx" }, null, 1024, "WFD", true);
            Assert.True(store.TogglePin(pinned.Id));

            for (int i = 0; i < 12; i++)
            {
                store.Add(TransferDirection.Receive, "PC-B", TransferEntryKind.Text, "msg-" + i, null, "body-" + i, 10, "HANDOFF", true);
            }

            // ピン留め 1 件 + 非ピン留め上限 10 件 = 計 11 件。
            Assert.Equal(11, store.Entries.Count);
            Assert.Single(store.GetPinnedEntries());

            var reloaded = new TransferHistoryStore(path, maxEntries: 10);
            reloaded.Load();
            Assert.Equal(11, reloaded.Entries.Count);
            Assert.Single(reloaded.GetPinnedEntries());

            int cleared = reloaded.ClearUnpinned();
            Assert.Equal(10, cleared);
            Assert.Single(reloaded.Entries);
            Assert.Equal("template.docx", reloaded.Entries[0].DisplayName);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
