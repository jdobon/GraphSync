using System.Linq.Expressions;
using System.Reflection;

namespace GraphSync.Configuration;

public class EntityGraphConfig<T> : IEntityGraphConfig
{
    private readonly object _gate = new();
    private readonly Dictionary<PropertyInfo, (EntityNavigationType Type, IEntityGraphConfig? Config)> _navigations;
    private readonly bool _readOnly;

    public EntityGraphConfig()
    {
        _navigations = new Dictionary<PropertyInfo, (EntityNavigationType, IEntityGraphConfig?)>();
    }

    private EntityGraphConfig(
        Dictionary<PropertyInfo, (EntityNavigationType Type, IEntityGraphConfig? Config)> navigations,
        bool readOnly)
    {
        _navigations = navigations;
        _readOnly = readOnly;
    }

    public EntityGraphConfig<T> Owned<TProperty>(Expression<Func<T, TProperty>> selector, Action<EntityGraphConfig<TProperty>>? nested = null)
    {
        var prop = GetProperty(selector);
        var config = new EntityGraphConfig<TProperty>();
        nested?.Invoke(config);
        setNavigation(prop, EntityNavigationType.Owned, config);
        return this;
    }

    public EntityGraphConfig<T> OwnedList<TProperty>(Expression<Func<T, IEnumerable<TProperty>>> selector, Action<EntityGraphConfig<TProperty>>? nested = null)
    {
        var prop = GetProperty(selector);
        var config = new EntityGraphConfig<TProperty>();
        nested?.Invoke(config);
        setNavigation(prop, EntityNavigationType.OwnedList, config);
        return this;
    }

    public EntityGraphConfig<T> Associated<TProperty>(Expression<Func<T, TProperty>> selector)
    {
        setNavigation(GetProperty(selector), EntityNavigationType.Associated, null);
        return this;
    }

    public EntityGraphConfig<T> AssociatedList<TProperty>(Expression<Func<T, IEnumerable<TProperty>>> selector)
    {
        setNavigation(GetProperty(selector), EntityNavigationType.AssociatedList, null);
        return this;
    }

    EntityNavigationType IEntityGraphConfig.GetNavigationType(PropertyInfo property)
    {
        lock (_gate)
            return _navigations.TryGetValue(property, out var tuple) ? tuple.Type : EntityNavigationType.None;
    }

    IEntityGraphConfig? IEntityGraphConfig.GetNestedConfig(PropertyInfo property)
    {
        lock (_gate)
            return _navigations.TryGetValue(property, out var tuple) ? tuple.Config : null;
    }

    internal IEntityGraphConfig CreateSnapshot()
    {
        lock (_gate)
        {
            var snapshot = _navigations.ToDictionary(
                entry => entry.Key,
                entry => (entry.Value.Type, entry.Value.Config?.CreateSnapshot()));
            return new EntityGraphConfig<T>(snapshot, true);
        }
    }

    IEntityGraphConfig IEntityGraphConfig.CreateSnapshot() => CreateSnapshot();

    private void setNavigation(PropertyInfo property, EntityNavigationType type, IEntityGraphConfig? config)
    {
        lock (_gate)
        {
            if (_readOnly)
                throw new InvalidOperationException("A graph configuration snapshot cannot be modified.");

            _navigations[property] = (type, config);
        }
    }

    private static PropertyInfo GetProperty<TProp>(Expression<Func<T, TProp>> expression)
    {
        if (expression.Body is MemberExpression member && member.Member is PropertyInfo prop)
            return prop;

        throw new ArgumentException("Invalid expression");
    }
}
