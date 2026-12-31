using System.Net.Sockets;
using System.Net.WebSockets;

namespace EndlessRelay;

public static class RelayApp
{
    private static readonly TimeSpan
        LongestConnecting = TimeSpan.FromSeconds(10),
        LongestGoodbye = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Settings, from the command line or the environment: <c>PORT</c>, <c>SERVERS_FILE</c>, <c>MAX_CONNECTIONS</c> and
    /// <c>MAX_CONNECTIONS_PER_VISITOR</c>.
    /// </summary>
    public static WebApplication Create(string[] args)
    {
        var builder = WebApplication.CreateSlimBuilder(args);
        var settings = builder.Configuration;
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenAnyIP(settings.GetValue("PORT", 8080)));
        // Requests would be logged with their addresses otherwise.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

        var listed = GameServer.ReadList(File.ReadAllText(settings["SERVERS_FILE"] ?? Path.Combine(AppContext.BaseDirectory, "servers.txt")));
        var servers = listed.Select(one => one.Server).ToHashSet();
        var visitors = new Visitors(settings.GetValue("MAX_CONNECTIONS", 200), settings.GetValue("MAX_CONNECTIONS_PER_VISITOR", 4));

        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions
        {
            // Finds pages that are gone without a word, such as those of a laptop that was closed.
            KeepAliveInterval = TimeSpan.FromSeconds(20),
            KeepAliveTimeout = TimeSpan.FromSeconds(20),
        });
        app.MapGet("/", () => $"EndlessRelay leads to:\n{string.Join('\n', servers)}\n");
        app.MapGet("/servers.json", (HttpContext context) =>
        {
            // Any page may show the list.
            context.Response.Headers.AccessControlAllowOrigin = "*";
            context.Response.Headers.CacheControl = "no-cache";
            return Results.Json(listed.Select(one => new { one.Name, one.Server.Host, one.Server.Port }));
        });
        app.Map("/{host}/{port:int}", (HttpContext context, string host, int port) =>
            Serve(context, GameServer.At(host, port), servers, visitors, app.Logger, app.Lifetime.ApplicationStopping));
        return app;
    }

    // A page isn't told why it was refused. The status is for people who look with other tools.
    private static async Task Serve(
        HttpContext context, GameServer server, HashSet<GameServer> servers, Visitors visitors, ILogger log, CancellationToken stopping)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (!servers.Contains(server))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        // Railway's proxy says here who it speaks for, and replaces what a visitor claims.
        var visitor = context.Request.Headers["X-Real-IP"].FirstOrDefault() ?? $"{context.Connection.RemoteIpAddress}";
        if (!visitors.TryEnter(visitor))
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }
        try
        {
            using var over = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
            using var connection = new TcpClient { NoDelay = true };
            if (!await Connect(connection, server, log, over.Token))
            {
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }

            using var page = await context.WebSockets.AcceptWebSocketAsync();
            log.LogInformation("{Server}: connected", server);
            await Carry(page, connection, over);
            log.LogInformation("{Server}: closed", server);
        }
        finally
        {
            visitors.Leave(visitor);
        }
    }

    private static async Task<bool> Connect(TcpClient connection, GameServer server, ILogger log, CancellationToken stop)
    {
        using var late = CancellationTokenSource.CreateLinkedTokenSource(stop);
        late.CancelAfter(LongestConnecting);
        try
        {
            await connection.ConnectAsync(server.Host, server.Port, late.Token);
            return true;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException)
        {
            log.LogWarning("{Server}: {Problem}", server, e.Message);
            return false;
        }
    }

    /// <summary>Carries bytes both ways until one side ends, and then ends the other.</summary>
    private static async Task Carry(WebSocket page, TcpClient connection, CancellationTokenSource over)
    {
        await using var bytes = WebSocketStream.Create(page, WebSocketMessageType.Binary, ownsWebSocket: false);
        var server = connection.GetStream();
        var toServer = bytes.CopyToAsync(server, over.Token);
        var toPage = server.CopyToAsync(bytes, over.Token);
        try
        {
            if (await Task.WhenAny(toServer, toPage) == toPage)
            {
                // The page has everything the server said, also its last words. Now it hears that this was all.
                await toPage;
                over.CancelAfter(LongestGoodbye);
                await page.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, over.Token);
                await toServer;
            }
            else
            {
                await toServer;
                over.CancelAfter(LongestGoodbye);
                await page.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, over.Token);
            }
        }
        catch (Exception e) when (e is IOException or WebSocketException or OperationCanceledException)
        {
            // One side is gone, which is all there is to say.
        }

        over.Cancel();
        await Task.WhenAll(toServer, toPage).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
