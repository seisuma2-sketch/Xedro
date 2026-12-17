using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace _1210M14R10;

public enum TransferDirection
{
    Send,
    Receive,
}

public enum TransferEntryKind
{
    File,
    Image,
    Url,
    Text,
}

/// <summary>送受信ヒストリー台帳の 1 件。</summary>
public sealed class TransferHistoryEntry
{
    public string Id { get; set; } = "";
    public DateTime TimestampUtc { get; set; }
    public TransferDirection Direction { get; set; }
    public string PeerName { get; set; } = "";
    public TransferEntryKind Kind { get; set; }
    public string DisplayName { get; set; } = "";
    public string[]? Paths { get; set; }
    public string? TextContent { get; set; }
    public long SizeBytes { get; set; }
    public string Route { get; set; } = "";
    public bool Succeeded { get; set; } = true;
    public bool Pinned { get; set; }
}

internal sealed class TransferHistoryDocument
{
    public int SchemaVersion { get; set; } = 1;
    public List<TransferHistoryEntry> Entries { get; set; } = new();
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TransferHistoryDocument))]
internal sealed partial class TransferHistoryJsonContext : JsonSerializerContext
{
}

/// <summary>
/// 送受信ヒストリー (永続履歴台帳) とピン留めのストア (提案 6)。
/// - UserData\transfer_history.json へ原子的に保存 (Velopack 更新でも消えない)。
/// - 非ピン留め項目は MaxEntries (既定 200) 件を超えると古いものから自動ローテーションする。
/// - ピン留め項目は常に先頭優先で保持し、ローテーションや「履歴をクリア」で消さない。
/// </summary>
internal sealed class TransferHistoryStore
{
    public const string FileName = "transfer_history.json";
    private const int DefaultMaxEntries = 200;
    private const int MaxStoredTextChars = 4096;

    private readonly string _filePath;
    private readonly int _maxEntries;
    private readonly List<TransferHistoryEntry> _entries = new();

    public TransferHistoryStore(string filePath, int maxEntries = DefaultMaxEntries)
    {
        _filePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
        _maxEntries = Math.Clamp(maxEntries, 10, 5000);
    }

    public event Action? Changed;

    public IReadOnlyList<TransferHistoryEntry> Entries => _entries;

    private const string DpapiPrefix = "dpapi:";

    public void Load()
    {
        _entries.Clear();
        TransferHistoryDocument? doc = TryReadDocument(_filePath) ?? TryReadDocument(_filePath + ".bak");
        if (doc?.Entries == null)
        {
            return;
        }

        for (int i = 0; i < doc.Entries.Count; i++)
        {
            TransferHistoryEntry entry = doc.Entries[i];
            if (entry != null && !string.IsNullOrWhiteSpace(entry.DisplayName))
            {
                if (string.IsNullOrWhiteSpace(entry.Id))
                {
                    entry.Id = Guid.NewGuid().ToString("N");
                }

                if (!string.IsNullOrEmpty(entry.TextContent) &&
                    entry.TextContent.StartsWith(DpapiPrefix, StringComparison.Ordinal))
                {
                    string decrypted = DpapiSecretProtector.UnprotectString(entry.TextContent.Substring(DpapiPrefix.Length));
                    entry.TextContent = string.IsNullOrEmpty(decrypted) ? null : decrypted;
                }

                _entries.Add(entry);
            }
        }

        TrimUnpinned();
    }

    public TransferHistoryEntry Add(
        TransferDirection direction,
        string peerName,
        TransferEntryKind kind,
        string displayName,
        string[]? paths,
        string? textContent,
        long sizeBytes,
        string route,
        bool succeeded)
    {
        string? trimmedText = textContent;
        if (trimmedText != null && trimmedText.Length > MaxStoredTextChars)
        {
            trimmedText = trimmedText[..MaxStoredTextChars];
        }

        var entry = new TransferHistoryEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            TimestampUtc = DateTime.UtcNow,
            Direction = direction,
            PeerName = string.IsNullOrWhiteSpace(peerName) ? "-" : peerName.Trim(),
            Kind = kind,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? "(unnamed)" : displayName.Trim(),
            Paths = paths is { Length: > 0 } ? (string[])paths.Clone() : null,
            TextContent = trimmedText,
            SizeBytes = Math.Max(0, sizeBytes),
            Route = route ?? "",
            Succeeded = succeeded,
            Pinned = false,
        };

        _entries.Insert(0, entry);
        TrimUnpinned();
        Save();
        Changed?.Invoke();
        return entry;
    }

    public bool TogglePin(string id)
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            if (string.Equals(_entries[i].Id, id, StringComparison.Ordinal))
            {
                _entries[i].Pinned = !_entries[i].Pinned;
                Save();
                Changed?.Invoke();
                return true;
            }
        }

        return false;
    }

    public bool Remove(string id)
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            if (string.Equals(_entries[i].Id, id, StringComparison.Ordinal))
            {
                _entries.RemoveAt(i);
                Save();
                Changed?.Invoke();
                return true;
            }
        }

        return false;
    }

    public int ClearUnpinned()
    {
        int removed = _entries.RemoveAll(e => !e.Pinned);
        if (removed > 0)
        {
            Save();
            Changed?.Invoke();
        }

        return removed;
    }

    public List<TransferHistoryEntry> GetPinnedEntries()
    {
        var result = new List<TransferHistoryEntry>();
        for (int i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].Pinned)
            {
                result.Add(_entries[i]);
            }
        }

        return result;
    }

    private void TrimUnpinned()
    {
        int unpinnedCount = 0;
        for (int i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].Pinned)
            {
                continue;
            }

            unpinnedCount++;
            if (unpinnedCount > _maxEntries)
            {
                _entries.RemoveAt(i);
                i--;
            }
        }
    }

    private readonly object _saveGate = new();

    private void Save()
    {
        lock (_saveGate)
        {
            string? tempPath = null;
            try
            {
                string? dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                // クリップボード本文 (パスワード・個人情報等) は DPAPI で暗号化してディスクへ保存する。
                var serializedEntries = new List<TransferHistoryEntry>(_entries.Count);
                for (int i = 0; i < _entries.Count; i++)
                {
                    TransferHistoryEntry src = _entries[i];
                    serializedEntries.Add(new TransferHistoryEntry
                    {
                        Id = src.Id,
                        TimestampUtc = src.TimestampUtc,
                        Direction = src.Direction,
                        PeerName = src.PeerName,
                        Kind = src.Kind,
                        DisplayName = src.DisplayName,
                        Paths = src.Paths,
                        TextContent = string.IsNullOrEmpty(src.TextContent)
                            ? src.TextContent
                            : DpapiPrefix + DpapiSecretProtector.ProtectString(src.TextContent),
                        SizeBytes = src.SizeBytes,
                        Route = src.Route,
                        Succeeded = src.Succeeded,
                        Pinned = src.Pinned,
                    });
                }

                var doc = new TransferHistoryDocument { Entries = serializedEntries };
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(doc, TransferHistoryJsonContext.Default.TransferHistoryDocument);
                tempPath = _filePath + ".tmp." + Guid.NewGuid().ToString("N");
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(json, 0, json.Length);
                    stream.Flush(true);
                }

                if (File.Exists(_filePath))
                {
                    File.Replace(tempPath, _filePath, _filePath + ".bak", ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(tempPath, _filePath, overwrite: true);
                }
                tempPath = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"[ WARN ] Transfer history save failed: {ex.Message}");
                if (tempPath != null)
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }
    }

    private static TransferHistoryDocument? TryReadDocument(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            return JsonSerializer.Deserialize(bytes, TransferHistoryJsonContext.Default.TransferHistoryDocument);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Debug.WriteLine($"[ WARN ] Transfer history read failed ({path}): {ex.Message}");
            return null;
        }
    }
}
