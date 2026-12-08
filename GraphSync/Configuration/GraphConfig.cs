using System.Collections.Concurrent;

namespace GraphSync.Configuration;

public static class GraphConfig
{
    private static readonly ConcurrentDictionary<Type, IEntityGraphConfig> _map = new();

    public static EntityGraphConfig<T> For<T>()
    {
        var config = new EntityGraphConfig<T>();
        _map[typeof(T)] = config;
        return config;
    }

    internal static IEntityGraphConfig? Get(Type type)
    {
        return _map.TryGetValue(type, out var config)
            ? config.CreateSnapshot()
            : null;
    }
}
