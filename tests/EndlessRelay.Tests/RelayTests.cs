using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace EndlessRelay.Tests;

/// <summary>A real relay between a real WebSocket and a real TCP server, all on this computer.</summary>
public sealed class RelayTests : IAsyncLifetime
{
    private readonly TcpListener _server = new(IPAddress.Loopback, 0);
    private readonly string _list = Path.GetTempFileName();
    private readonly CancellationTokenSource _late = new(TimeSpan.FromSeconds(20));
    private WebApplication _relay = null!;
    private int _relayPort;

    private int ServerPort => ((IPEndPoint)_server.LocalEndpoint).Port;

    public async Task InitializeAsync()
    {
        _server.Start();
        File.WriteAllText(_list, $"# for tests\n127.0.0.1:{ServerPort} The Old Mill\n127.0.0.1:1\n");
        _relay = RelayApp.Create(["--PORT=0", $"--SERVERS_FILE={_list}", "--MAX_CONNECTIONS=3", "--MAX_CONNECTIONS_PER_VISITOR=2"]);
        await _relay.StartAsync();
        var address = _relay.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _relayPort = new Uri(address.Replace("[::]", "localhost")).Port;
    }

    public async Task DisposeAsync()
    {
        await _relay.DisposeAsync();
        _server.Stop();
        File.Delete(_list);
        _late.Dispose();
    }

    [Fact]
    public async Task Bytes_go_both_ways_as_they_are()
    {
        var (page, server) = await Join();
        var sent = Enumerable.Range(0, 100_000).Select(i => (byte)(i * 7)).ToArray();

        await page.SendAsync(sent, WebSocketMessageType.Binary, true, _late.Token);
        var arrived = new byte[sent.Length];
        await server.GetStream().ReadExactlyAsync(arrived, _late.Token);
        Assert.Equal(sent, arrived);

        await server.GetStream().WriteAsync(sent, _late.Token);
        Assert.Equal(sent, await Read(page, sent.Length));
    }

    [Fact]
    public async Task The_servers_last_words_arrive_before_the_page_is_closed()
    {
        var (page, server) = await Join();

        await server.GetStream().WriteAsync(new byte[] { 1, 2, 3 }, _late.Token);
        server.Close();

        Assert.Equal([1, 2, 3], await Read(page, 3));
        var end = await page.ReceiveAsync(new byte[1], _late.Token);
        Assert.Equal(WebSocketMessageType.Close, end.MessageType);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, end.CloseStatus);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_server_hears_that_the_page_is_gone(bool saysGoodbye)
    {
        var (page, server) = await Join();

        if (saysGoodbye)
            await page.CloseAsync(WebSocketCloseStatus.NormalClosure, null, _late.Token);
        else
            page.Abort();

        Assert.Equal(0, await server.GetStream().ReadAsync(new byte[1], _late.Token));
    }

    [Theory]
    [InlineData("127.0.0.1", 2)]
    [InlineData("localhost", null)]
    [InlineData("example.org", 80)]
    public async Task Other_servers_are_refused(string host, int? port) =>
        Assert.Equal(HttpStatusCode.Forbidden, await Refusal($"{host}/{port ?? ServerPort}"));

    [Fact]
    public async Task A_server_that_is_down_is_a_bad_gateway() =>
        Assert.Equal(HttpStatusCode.BadGateway, await Refusal("127.0.0.1/1"));

    [Fact]
    public async Task Nobody_takes_all_the_room()
    {
        var (first, _) = await Join("10.0.0.1");
        await Join("10.0.0.1");
        Assert.Equal(HttpStatusCode.TooManyRequests, await Refusal($"127.0.0.1/{ServerPort}", "10.0.0.1"));

        await Join("10.0.0.2");
        Assert.Equal(HttpStatusCode.TooManyRequests, await Refusal($"127.0.0.1/{ServerPort}", "10.0.0.3"));

        await first.CloseAsync(WebSocketCloseStatus.NormalClosure, null, _late.Token);
        // The relay may take a moment to notice.
        while (true)
        {
            try
            {
                await Join("10.0.0.3");
                break;
            }
            catch (WebSocketException) when (!_late.IsCancellationRequested)
            {
                await Task.Delay(20);
            }
        }
    }

    [Fact]
    public async Task A_relay_that_stops_doesnt_wait_for_players()
    {
        await Join();
        await _relay.StopAsync(_late.Token).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task The_front_page_names_the_servers()
    {
        using var http = new HttpClient();
        Assert.Contains($"127.0.0.1:{ServerPort}", await http.GetStringAsync($"http://localhost:{_relayPort}/"));
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync($"http://localhost:{_relayPort}/127.0.0.1/{ServerPort}")).StatusCode);
    }

    [Fact]
    public async Task Any_page_gets_the_list_with_names()
    {
        using var http = new HttpClient();
        var answer = await http.GetAsync($"http://localhost:{_relayPort}/servers.json");
        Assert.Equal("*", Assert.Single(answer.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Equal($$"""[{"name":"The Old Mill","host":"127.0.0.1","port":{{ServerPort}}},{"name":"127.0.0.1","host":"127.0.0.1","port":1}]""",
            await answer.Content.ReadAsStringAsync());
    }

    [Fact]
    public void The_list_is_read_without_regard_to_case()
    {
        var server = new GameServer("example.org", 8078);
        Assert.Equal([new ListedServer(server, "Example.ORG")], GameServer.ReadList("# a note\r\n\r\n  Example.ORG:8078  \r\nexample.org:8078 Twice"));
        Assert.Equal(server, GameServer.At("EXAMPLE.org", 8078));
    }

    [Theory]
    [InlineData("example.org")]
    [InlineData("example.org:0")]
    [InlineData("example.org:65536")]
    [InlineData("*:8078")]
    public void A_mistake_in_the_list_stops_the_relay(string line) =>
        Assert.Throws<FormatException>(() => GameServer.ReadList(line));

    private async Task<(ClientWebSocket Page, TcpClient Server)> Join(string? visitor = null)
    {
        var page = await Connect($"127.0.0.1/{ServerPort}", visitor);
        return (page, await _server.AcceptTcpClientAsync(_late.Token));
    }

    private async Task<ClientWebSocket> Connect(string path, string? visitor)
    {
        var page = new ClientWebSocket();
        page.Options.CollectHttpResponseDetails = true;
        if (visitor is not null)
            page.Options.SetRequestHeader("X-Real-IP", visitor);
        try
        {
            await page.ConnectAsync(new Uri($"ws://localhost:{_relayPort}/{path}"), _late.Token);
            return page;
        }
        catch (WebSocketException e)
        {
            e.Data["status"] = page.HttpStatusCode;
            throw;
        }
    }

    private async Task<HttpStatusCode> Refusal(string path, string? visitor = null) =>
        (HttpStatusCode)(await Assert.ThrowsAsync<WebSocketException>(() => Connect(path, visitor))).Data["status"]!;

    private async Task<byte[]> Read(ClientWebSocket page, int count)
    {
        var (bytes, at) = (new byte[count], 0);
        while (at < count)
            at += (await page.ReceiveAsync(bytes.AsMemory(at), _late.Token)).Count;
        return bytes;
    }
}
