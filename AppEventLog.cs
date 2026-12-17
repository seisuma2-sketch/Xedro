using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace _1210M14R10;

/// <summary>
/// EVENTS 欄と同じ内容を exe と同じフォルダの events.log へ追記する (2 台の PC の経路・失敗理由を後から突き合わせて調べるため)。
/// 書き込みはイベント発生時だけ (周期処理なし)。上限サイズを超えたら events.log.1 へ退避して新しく書き始める。
/// 書き込みに失敗しても (読み取り専用メディアからの起動など) アプリの動作には影響させない。
/// D-04: 呼び出し元 (主に UI スレッド) ではファイルを開かず、行をキューへ積むだけにする。スレッドプールの 1 つの作業が
/// たまった行を 1 回のファイルのオープンでまとめて書く (順序は積んだ順のまま。キューが空になれば作業は終わり、待機も周期処理もしない)。
/// プロセスの終了時 (ProcessExit) と Flush の呼び出しでは、残った行をその場で書き切る。
/// </summary>
internal static class AppEventLog
{
    private const string FileName = "events.log";
    private const string BackupFileName = "events.log.1";
    private const long MaxBytes = 1024 * 1024;
    private const int MaxPendingLines = 4096;

    private static readonly object s_gate = new();
    private static readonly string s_path = Path.Combine(AppPaths.DataDirectory, FileName);
    private static readonly string s_backupPath = Path.Combine(AppPaths.DataDirectory, BackupFileName);
    private static readonly ConcurrentQueue<string> s_pending = new();
    private static readonly StringBuilder s_batch = new(4096);
    private static int s_drainScheduled;

    static AppEventLog()
    {
        AppDomain.CurrentDomain.ProcessExit += static (_, _) => Flush();
    }

    public static void Write(DateTime timestamp, string message)
    {
        // メモリキュー肥大化防止: 上限超過時は古い行を破棄する。
        if (s_pending.Count >= MaxPendingLines)
        {
            s_pending.TryDequeue(out _);
        }

        string line = timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + "  " + message + Environment.NewLine;
        s_pending.Enqueue(line);
        if (Interlocked.Exchange(ref s_drainScheduled, 1) == 0)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static _ => DrainScheduled(), null);
        }
    }

    /// <summary>残った行をその場で書き切る (終了時 / テスト用)。</summary>
    public static void Flush()
    {
        Drain();
    }

    private static void DrainScheduled()
    {
        while (true)
        {
            Drain();
            Volatile.Write(ref s_drainScheduled, 0);
            // 予約を下ろした後に積まれた行があれば、自分で続けて書く (他の作業が予約していなければ)。
            if (s_pending.IsEmpty || Interlocked.Exchange(ref s_drainScheduled, 1) != 0)
            {
                return;
            }
        }
    }

    private static void Drain()
    {
        lock (s_gate)
        {
            s_batch.Clear();
            while (s_pending.TryDequeue(out string? line))
            {
                s_batch.Append(line);
            }

            if (s_batch.Length == 0)
            {
                return;
            }

            try
            {
                var info = new FileInfo(s_path);
                if (info.Exists && info.Length >= MaxBytes)
                {
                    File.Move(s_path, s_backupPath, overwrite: true);
                }

                File.AppendAllText(s_path, s_batch.ToString(), Encoding.UTF8);
            }
            catch (IOException)
            {
                // ログの書き込み失敗は無視する。
            }
            catch (UnauthorizedAccessException)
            {
                // 同上。
            }
        }
    }
}
