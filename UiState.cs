using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace _1210M14R10;

/// <summary>MiniCapsule のスナップ先 (画面の作業領域 = タスクバーを除いた領域の中央上 / 中央下 / 中央左 / 中央右)。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CapsuleAnchor>))]
public enum CapsuleAnchor
{
    TopCenter,
    TopLeft,
    TopRight,
    BottomLeft,
    BottomCenter,
    BottomRight,
    Free,
    MiddleLeft,
    MiddleRight,
}

/// <summary>
/// 表示位置など、利用者の操作で変わる UI の状態 (ui_state.json、DataDirectory 直下)。
/// settings.json (HotSync で相手と同期する設定) とは分け、この PC だけで保持する。
/// 書き込みはカプセルのドラッグ移動が終わった時だけ行い、周期的な保存はしない。
/// </summary>
public sealed class UiState
{
    public const string FileName = "ui_state.json";

    /// <summary>MiniCapsule のスナップ先。</summary>
    public CapsuleAnchor CapsuleAnchor { get; set; } = CapsuleAnchor.TopCenter;
    /// <summary>カプセル本体 (ピル部分) の左上 (DIP、仮想スクリーン座標)。スナップ時も記録し、どのモニターかの判定に使う。</summary>
    public double CapsuleLeft { get; set; }
    public double CapsuleTop { get; set; }
    /// <summary>CapsuleLeft / CapsuleTop が記録済みか (false なら主モニターの作業領域を使う)。</summary>
    public bool HasCapsulePosition { get; set; }
    /// <summary>前回終了時の表示モード (オーブ / カプセル等)。次回起動時に引き継ぐ。</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<UiMode>))]
    public UiMode LastExitMode { get; set; } = UiMode.MiniCapsule;
    /// <summary>LastExitMode が記録済みか。</summary>
    public bool HasLastExitMode { get; set; }

    public static string FilePath => Path.Combine(AppPaths.DataDirectory, FileName);

    /// <summary>読み込む。ファイルが無い / 壊れている場合は既定値 (上端中央) を返す。</summary>
    public static UiState Load()
    {
        string path = FilePath;
        if (!File.Exists(path))
        {
            return new UiState();
        }

        try
        {
            using FileStream stream = File.OpenRead(path);
            UiState? loaded = JsonSerializer.Deserialize(stream, UiStateJsonContext.Default.UiState);
            if (loaded == null || !double.IsFinite(loaded.CapsuleLeft) || !double.IsFinite(loaded.CapsuleTop))
            {
                return new UiState();
            }

            return loaded;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Debug.WriteLine($"[ WARN ] {FileName} could not be read: {ex.Message}. Using defaults.");
            return new UiState();
        }
    }

    /// <summary>一時ファイルへ書いてから置き換える (書き込み途中で終了しても壊れたファイルを残さない)。失敗は呼び出し側へ返す。</summary>
    public bool TrySave(out string? error)
    {
        string path = FilePath;
        string temp = path + ".tmp";
        try
        {
            using (FileStream stream = File.Create(temp))
            {
                JsonSerializer.Serialize(stream, this, UiStateJsonContext.Default.UiState);
            }

            File.Move(temp, path, overwrite: true);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = ex.Message;
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"[ WARN ] {FileName}.tmp could not be removed: {cleanup.Message}");
            }

            return false;
        }
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    WriteIndented = true)]
[JsonSerializable(typeof(UiState))]
internal sealed partial class UiStateJsonContext : JsonSerializerContext
{
}
