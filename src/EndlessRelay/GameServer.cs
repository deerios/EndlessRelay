namespace EndlessRelay;

/// <summary>Where a game server listens. The host is in lower case, so that two of the same are equal.</summary>
public sealed record GameServer(string Host, int Port)
{
    /// <summary>Reads a file like <c>servers.txt</c>, in its order.</summary>
    /// <exception cref="FormatException">A line makes no sense. A whitelist with a mistake shouldn't be guessed at.</exception>
    public static IReadOnlyList<ListedServer> ReadList(string text) =>
        [.. text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !line.StartsWith('#'))
            .Select(line => line.Split([' ', '\t'], 2, StringSplitOptions.TrimEntries) is [var address, .. var name]
                && address.Split(':') is [var host, var said] && Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4
                && int.TryParse(said, out var port) && port is > 0 and <= 65535
                    ? new ListedServer(At(host, port), name is [{ Length: > 0 } own] ? own : host)
                    : throw new FormatException($"\"{line}\" is no server. Write it as in example.org:8078 The Old Mill."))
            .DistinctBy(listed => listed.Server)];

    public static GameServer At(string host, int port) => new(host.ToLowerInvariant(), port);

    public override string ToString() => $"{Host}:{Port}";
}

/// <param name="Name">What people call it. Without a name in the list, its host.</param>
public sealed record ListedServer(GameServer Server, string Name);
