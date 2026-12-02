using StackExchange.Redis;

namespace GameHub.Server.Redis;

public class SteamNewsCache
{
    private readonly ConnectionMultiplexer? _connection;
    private readonly TimeSpan _ttl;
    private readonly string _prefix;

    private SteamNewsCache(ConnectionMultiplexer? connection)
    {
        _connection = connection;
        _ttl = TimeSpan.FromMinutes(10);
        _prefix = "gamehub:steam:news";
    }
    
}