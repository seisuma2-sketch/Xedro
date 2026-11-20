using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Velopack.Sources;

namespace _1210M14R10;

/// <summary>名前解決の結果。Addresses が空なら失敗で、Detail に段階ごとの理由を入れる (ログ用)。</summary>
internal readonly record struct ResilientDnsResult(IPAddress[] Addresses, string Detail)
{
    public bool Succeeded => Addresses.Length > 0;
}

/// <summary>
/// DNS の応答が遅い / UDP の DNS を捨てるネットワーク (学内・社内の Wi-Fi など) でも、GitHub Releases の確認とダウンロードの名前解決を
/// 通すための名前解決 (2026-11-19。仕様書 8.2)。次の順に試し、最初に答えが返った段階で終える:
/// 1. Windows の通常の名前解決 (Dns.GetHostAddressesAsync。キャッシュを使う)
/// 2. キャッシュを通さない問い合わせ (DnsQuery_W + DNS_QUERY_BYPASS_CACHE): 1 の失敗が否定キャッシュ (「その名前は無い」の記憶) に
///    残っていても、その記憶に当たらずに DNS サーバーへ問い合わせ直す
/// 3. 1 秒あけて、キャッシュを通さず TCP だけで問い合わせる (DNS_QUERY_USE_TCP_ONLY): UDP の DNS だけを捨てるネットワーク向け
/// 各段階は AttemptTimeout (8 秒) で区切る (ネイティブの問い合わせは止められないため、時間切れの段階は裏で終わらせて結果を捨てる)。
/// 外部プロセスは使わない (dnsapi.dll の P/Invoke と .NET 標準 API だけ。CLAUDE.md 5 章)。
/// </summary>
internal static class ResilientDns
{
    /// <summary>1 段階あたりの待ち時間。この PC の環境では、応答の遅い DNS サーバーが 3 秒前後かかる (2026-11-19 実測)。</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(8);
    /// <summary>2 段階目と 3 段階目の間の待ち時間。</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);
    /// <summary>DNS_INFO_NO_RECORDS (名前はあるが IPv4 のアドレスが無い)。</summary>
    private const int DnsInfoNoRecords = 9501;

    /// <summary>host を IPv4 / IPv6 のアドレスへ解決する。呼び出し元の token のキャンセルだけはそのまま投げる。</summary>
    public static async Task<ResilientDnsResult> ResolveAsync(string host, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        if (IPAddress.TryParse(host, out IPAddress? literal))
        {
            return new ResilientDnsResult(new[] { literal }, "literal address");
        }

        var failures = new List<string>(3);
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            timeout.CancelAfter(AttemptTimeout);
            try
            {
                IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, timeout.Token).ConfigureAwait(false);
                if (addresses.Length > 0)
                {
                    return new ResilientDnsResult(addresses, "resolved by the system resolver");
                }

                failures.Add("system: no address");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                failures.Add("system: timed out");
            }
            catch (SocketException ex)
            {
                failures.Add("system: " + ex.SocketErrorCode);
            }
        }

        string? bypassFailure = null;
        IPAddress[] bypass = await QueryAsync(host, NativeMethods.DNS_QUERY_BYPASS_CACHE, failure => bypassFailure = failure, token).ConfigureAwait(false);
        if (bypass.Length > 0)
        {
            return new ResilientDnsResult(bypass, "resolved bypassing the DNS cache (" + string.Join("; ", failures) + ")");
        }

        failures.Add("bypass cache: " + bypassFailure);
        await Task.Delay(RetryDelay, token).ConfigureAwait(false);

        string? tcpFailure = null;
        IPAddress[] tcp = await QueryAsync(host, NativeMethods.DNS_QUERY_BYPASS_CACHE | NativeMethods.DNS_QUERY_USE_TCP_ONLY, failure => tcpFailure = failure, token).ConfigureAwait(false);
        if (tcp.Length > 0)
        {
            return new ResilientDnsResult(tcp, "resolved over TCP DNS (" + string.Join("; ", failures) + ")");
        }

        failures.Add("TCP: " + tcpFailure);
        return new ResilientDnsResult(Array.Empty<IPAddress>(), string.Join("; ", failures));
    }

    /// <summary>
    /// SocketsHttpHandler.ConnectCallback 用: 接続先の名前を ResolveAsync で解決し、得たアドレスへ順に TCP 接続する。
    /// 解決できなければ NameResolutionError、どのアドレスにも接続できなければ ConnectionError の HttpRequestException (AppUpdater はオフラインとして扱う)。
    /// </summary>
    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(context);
        DnsEndPoint endPoint = context.DnsEndPoint;
        ResilientDnsResult resolved = await ResolveAsync(endPoint.Host, token).ConfigureAwait(false);
        if (!resolved.Succeeded)
        {
            throw new HttpRequestException(HttpRequestError.NameResolutionError, "name resolution failed for " + endPoint.Host + " (" + resolved.Detail + ")");
        }

        SocketException? last = null;
        foreach (IPAddress address in resolved.Addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endPoint.Port), token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                last = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException(HttpRequestError.ConnectionError, "could not connect to " + endPoint.Host + ":" + endPoint.Port.ToString(CultureInfo.InvariantCulture), last);
    }

    /// <summary>
    /// DnsQuery_W で IPv4 のアドレスを問い合わせる (スレッドプールで実行し、AttemptTimeout で待つのをやめる)。失敗なら空の配列で、理由を onFailure へ渡す。
    /// </summary>
    private static async Task<IPAddress[]> QueryAsync(string host, uint options, Action<string> onFailure, CancellationToken token)
    {
        // ネイティブの問い合わせは途中で止められないため、キャンセル用のトークンは渡さない (待つのをやめても、終われば一覧は中で解放する)。
        Task<(IPAddress[] Addresses, int Status)> query = Task.Run(() => QueryNative(host, options), CancellationToken.None);
        try
        {
            (IPAddress[] addresses, int status) = await query.WaitAsync(AttemptTimeout, token).ConfigureAwait(false);
            if (addresses.Length == 0)
            {
                onFailure("DNS status " + status.ToString(CultureInfo.InvariantCulture));
            }

            return addresses;
        }
        catch (TimeoutException)
        {
            _ = query.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            onFailure("timed out");
            return Array.Empty<IPAddress>();
        }
    }

    /// <summary>DnsQuery_W を呼び、返った一覧から A レコードのアドレスを取り出して必ず解放する。</summary>
    private static (IPAddress[] Addresses, int Status) QueryNative(string host, uint options)
    {
        int status = NativeMethods.DnsQuery_W(host, NativeMethods.DNS_TYPE_A, options, IntPtr.Zero, out IntPtr list, IntPtr.Zero);
        try
        {
            if (status != 0 || list == IntPtr.Zero)
            {
                return (Array.Empty<IPAddress>(), status != 0 ? status : DnsInfoNoRecords);
            }

            // DNS_RECORD: pNext / pName (ポインター 2 つ) の後に wType (2) / wDataLength (2) / Flags (4) / dwTtl (4) / dwReserved (4)、続いて Data。
            int typeOffset = IntPtr.Size * 2;
            int dataOffset = typeOffset + 16;
            var addresses = new List<IPAddress>(4);
            byte[] bytes = new byte[4];
            for (IntPtr record = list; record != IntPtr.Zero; record = Marshal.ReadIntPtr(record))
            {
                if ((ushort)Marshal.ReadInt16(record, typeOffset) == NativeMethods.DNS_TYPE_A)
                {
                    // IP4_ADDRESS はネットワークのバイト順でメモリに並ぶため、そのままの順でアドレスにする。
                    Marshal.Copy(record + dataOffset, bytes, 0, bytes.Length);
                    addresses.Add(new IPAddress(bytes));
                }
            }

            return addresses.Count > 0 ? (addresses.ToArray(), 0) : (Array.Empty<IPAddress>(), DnsInfoNoRecords);
        }
        finally
        {
            if (list != IntPtr.Zero)
            {
                NativeMethods.DnsRecordListFree(list, NativeMethods.DnsFreeRecordList);
            }
        }
    }
}

/// <summary>
/// Velopack の GitHub Releases の通信 (版の一覧の問い合わせ / ダウンロード) を ResilientDns の名前解決で行う HttpClient を作る。
/// Velopack の既定の設定 (User-Agent / 認証などのヘッダーと時間切れ) は基底クラスの HttpClient から写し、接続だけを ConnectCallback で差し替える。
/// </summary>
internal sealed class ResilientHttpFileDownloader : HttpClientFileDownloader
{
    protected override HttpClient CreateHttpClient(IDictionary<string, string>? headers, double timeout)
    {
        using HttpClient template = base.CreateHttpClient(headers, timeout);
        var handler = new SocketsHttpHandler { ConnectCallback = ResilientDns.ConnectAsync };
        var client = new HttpClient(handler, disposeHandler: true) { Timeout = template.Timeout };
        foreach (KeyValuePair<string, IEnumerable<string>> header in template.DefaultRequestHeaders)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
        }

        return client;
    }
}
