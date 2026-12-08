using Microsoft.EntityFrameworkCore;

using System.Reflection;

using GraphSync.Configuration;

namespace GraphSync.Includes;

internal static class IncludeHelper
{
    internal sealed class IncludeNode
    {
        internal string PropertyName { get; set; } = "";
        internal Dictionary<string, IncludeNode> Children { get; } = new();

        internal IncludeNode AddChild(string name)
        {
            if (!Children.TryGetValue(name, out var node))
                node = Children[name] = new IncludeNode { PropertyName = name };
            return node;
        }
    }

    internal static IncludeNode BuildIncludeTree(Type rootType)
    {
        return BuildIncludeTree(rootType, GraphConfig.Get(rootType));
    }

    internal static IncludeNode BuildIncludeTree(Type rootType, IEntityGraphConfig? config)
    {
        var root = new IncludeNode();
        if (config != null)
            FillIncludeTreeRecursive(root, rootType, config);
        return root;
    }

    private static void FillIncludeTreeRecursive(IncludeNode node, Type type, IEntityGraphConfig config)
    {
        foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var navType = config.GetNavigationType(prop);
            if (navType is EntityNavigationType.Owned or EntityNavigationType.OwnedList)
            {
                var childNode = node.AddChild(prop.Name);
                var nestedConfig = config.GetNestedConfig(prop);
                if (nestedConfig != null)
                {
                    var itemType = GetUnderlyingType(prop.PropertyType);
                    FillIncludeTreeRecursive(childNode, itemType, nestedConfig);
                }
            }
        }
    }

    internal static IQueryable<T> ApplyIncludes<T>(IQueryable<T> query, IncludeNode node) where T : class
    {
        foreach (var child in node.Children.Values)
        {
            query = ApplyIncludeRecursive(query, child, new List<string>());
        }
        return query;
    }

    private static IQueryable<T> ApplyIncludeRecursive<T>(IQueryable<T> query, IncludeNode node, List<string> path) where T : class
    {
        path.Add(node.PropertyName);
        string includePath = string.Join(".", path);
        query = query.Include(includePath);

        foreach (var child in node.Children.Values)
            query = ApplyIncludeRecursive(query, child, new List<string>(path));

        return query;
    }

    private static Type GetUnderlyingType(Type type)
    {
        if (type.IsArray) return type.GetElementType()!;

        var enumerableInterface = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>)
            ? type
            : type.GetInterfaces()
                .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));

        return enumerableInterface?.GetGenericArguments().First() ?? type;
    }
}