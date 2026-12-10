using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

using System.Collections;

namespace GraphSync.Internal;

internal sealed class EntityPropertyAccessor
{
    private readonly DbContext _context;

    internal EntityPropertyAccessor(DbContext context)
    {
        _context = context;
    }

    internal object? GetValue(object entity, IProperty property)
    {
        return _context.Entry(entity).Property(property.Name).CurrentValue;
    }

    internal void SetValue(object entity, IProperty property, object? value)
    {
        _context.Entry(entity).Property(property.Name).CurrentValue = value;
    }

    internal EntityIdentity? GetEntityIdentity(object entity, IEntityType entityType, out bool hasDefaultKey)
    {
        var key = entityType.FindPrimaryKey();
        if (key == null)
        {
            hasDefaultKey = true;
            return null;
        }

        return GetEntityIdentity(entity, key, out hasDefaultKey);
    }

    internal bool AreEqual(EntityIdentity? first, EntityIdentity? second)
    {
        return first?.Equals(second) == true;
    }

    internal EntityIdentity GetEntityIdentity(object entity, IKey key, out bool hasDefaultKey)
    {
        hasDefaultKey = false;
        var values = new object?[key.Properties.Count];

        for (var index = 0; index < key.Properties.Count; index++)
        {
            var property = key.Properties[index];
            values[index] = GetValue(entity, property);
            if (IsDefaultValue(values[index], property.ClrType))
                hasDefaultKey = true;
        }

        return new EntityIdentity(key.DeclaringEntityType.ClrType, values);
    }

    internal static bool IsDefaultValue(object? value, Type type)
    {
        if (value == null) return true;

        var valueType = Nullable.GetUnderlyingType(type) ?? type;
        return valueType.IsValueType && Equals(value, Activator.CreateInstance(valueType));
    }
}

internal sealed class EntityIdentity : IEquatable<EntityIdentity>
{
    private readonly object?[] _values;

    internal EntityIdentity(Type entityType, object?[] values)
    {
        EntityType = entityType;
        _values = values;
    }

    private Type EntityType { get; }

    public bool Equals(EntityIdentity? other)
    {
        return other != null && EntityType == other.EntityType &&
            StructuralComparisons.StructuralEqualityComparer.Equals(_values, other._values);
    }

    public override bool Equals(object? obj) => obj is EntityIdentity other && Equals(other);

    public override int GetHashCode()
    {
        return HashCode.Combine(EntityType, StructuralComparisons.StructuralEqualityComparer.GetHashCode(_values));
    }

    public override string ToString() => $"{EntityType.Name}({string.Join(", ", _values)})";
}
