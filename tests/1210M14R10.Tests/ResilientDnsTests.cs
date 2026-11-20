using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Velopack.Sources;
using Xunit;

namespace _1210M14R10.Tests;

/// <summary>ResilientDns / ResilientHttpFileDownloader: ネットワークに依存しない範囲 (アドレスの直接指定、localhost、ローカルの HTTP サーバー)。</summary>
public sealed class ResilientDnsTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("192.168.137.1")]
    public async Task ResolveAsync_ReturnsLiteralAddressWithoutQuery(string text)
    {
        ResilientDnsResult result = await ResilientDns.ResolveAsync(text, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(new[] { IPAddress.Parse(text) }, result.Addresses);
        Assert.Equal("literal address", result.Detail);
    }

    [Fact]
    public async Task ResolveAsync_ResolvesLocalhost()
    {
        ResilientDnsResult result = await ResilientDns.ResolveAsync("localhost", CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Contains(result.Addresses, IPAddress.IsLoopback);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ResolveAsync_RejectsEmptyHost(string host)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => ResilientDns.ResolveAsync(host, CancellationToken.None));
    }

    [Fact]
    public async Task ResolveAsync_HonorsCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ResilientDns.ResolveAsync("example.invalid", cts.Token));
    }

    [Fact]
    public async Task ConnectAsync_ServesHttpThroughConnectCallback()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task server = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            NetworkStream stream = client.GetStream();
            byte[] buffer = new byte[4096];
            int read = await stream.ReadAsync(buffer);
            Assert.Contains("GET /ping", Encoding.ASCII.GetString(buffer, 0, read), StringComparison.Ordinal);
            byte[] response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 4\r\nConnection: close\r\n\r\npong");
            await stream.WriteAsync(response);
        });

        try
        {
            using var handler = new SocketsHttpHandler { ConnectCallback = ResilientDns.ConnectAsync, UseProxy = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };

            string body = await http.GetStringAsync("http://localhost:" + port + "/ping");

            Assert.Equal("pong", body);
            await server;
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task ConnectAsync_ReportsConnectionErrorWhenNothingListens()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        using var handler = new SocketsHttpHandler { ConnectCallback = ResilientDns.ConnectAsync, UseProxy = false };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetStringAsync("http://127.0.0.1:" + port + "/"));
        Assert.Equal(HttpRequestError.ConnectionError, ex.HttpRequestError);
    }

    [Fact]
    public void Downloader_CopiesVelopackHeadersAndTimeout()
    {
        MethodInfo create = typeof(HttpClientFileDownloader).GetMethod("CreateHttpClient", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var headers = new Dictionary<string, string> { ["Authorization"] = "Bearer test-token", ["X-Test"] = "1" };

        using var expected = (HttpClient)create.Invoke(new HttpClientFileDownloader(), new object?[] { headers, 30.0 })!;
        using var actual = (HttpClient)create.Invoke(new ResilientHttpFileDownloader(), new object?[] { headers, 30.0 })!;

        Assert.Equal(expected.Timeout, actual.Timeout);
        Assert.Equal(
            expected.DefaultRequestHeaders.Select(h => h.Key + "=" + string.Join(",", h.Value)).OrderBy(s => s, StringComparer.Ordinal),
            actual.DefaultRequestHeaders.Select(h => h.Key + "=" + string.Join(",", h.Value)).OrderBy(s => s, StringComparer.Ordinal));
        Assert.Contains(actual.DefaultRequestHeaders, h => h.Key == "Authorization");
    }
}
