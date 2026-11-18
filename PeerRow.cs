using System.Windows.Media;

namespace _1210M14R10;

/// <summary>
/// ピア一覧の 1 行 (表示専用の不変オブジェクト)。接続状態が変わった時は新しいインスタンスへ差し替える。
/// </summary>
public sealed class PeerRow
{
    public PeerRow(PeerInfo peer, string buttonText, bool buttonEnabled, Brush rowBrush, string rowKey)
    {
        Peer = peer;
        ButtonText = buttonText;
        ButtonEnabled = buttonEnabled;
        RowBrush = rowBrush;
        RowKey = rowKey;
    }

    public PeerInfo Peer { get; }
    public string MachineName => Peer.MachineName;
    public string DisplayLine => Peer.DisplayLine;
    /// <summary>[ 接続 ] / [ 要求中... ] / [ 承認待ち ] / [ 接続中... ] / [ 接続済 ]</summary>
    public string ButtonText { get; }
    public bool ButtonEnabled { get; }
    /// <summary>App.xaml の Frozen ブラシ (未接続 / アンバー / ネオンライム)。カプセルの一覧 (暗い表示) で使う。</summary>
    public Brush RowBrush { get; }
    /// <summary>行の色のリソース キー (BrushText / BrushLinkPending / BrushLinked)。Full の一覧は UI テーマに合わせてこのキーで色を選ぶ。</summary>
    public string RowKey { get; }

    /// <summary>表示内容が同じか (差し替え不要の判定)。</summary>
    public bool SameAs(PeerRow other)
    {
        return ReferenceEquals(Peer, other.Peer) &&
               ButtonText == other.ButtonText &&
               ButtonEnabled == other.ButtonEnabled &&
               ReferenceEquals(RowBrush, other.RowBrush) &&
               string.Equals(RowKey, other.RowKey, System.StringComparison.Ordinal);
    }
}
