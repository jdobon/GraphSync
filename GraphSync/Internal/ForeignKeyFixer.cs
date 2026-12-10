using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

using System.Collections;

namespace GraphSync.Internal;

internal sealed class ForeignKeyFixer
{
    private readonly DbContext _context;
    private readonly EntityPropertyAccessor _propertyAccessor;

    internal ForeignKeyFixer(DbContext context)
    {
        _context = context;
        _propertyAccessor = new EntityPropertyAccessor(context);
    }

    internal void RepairForeignKeys(object root)
    {
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        repairRecursive(root, visited);
    }

    private void repairRecursive(object? entity, HashSet<object> visited)
    {
        if (entity == null || !visited.Add(entity)) return;

        var entityType = _context.Model.FindEntityType(entity.GetType())
            ?? _context.Model.GetEntityTypes().FirstOrDefault(candidate => candidate.ClrType.IsAssignableFrom(entity.GetType()));
        if (entityType == null) return;

        foreach (var navigation in entityType.GetNavigations())
        {
            var navValue = navigation.PropertyInfo?.GetValue(entity);
            if (navValue == null) continue;

            if (navigation.IsCollection)
            {
                foreach (var item in (IEnumerable)navValue)
                {
                    if (item == null) continue;
                    repairForeignKeyForNavigation(entity, item, navigation);
                    repairRecursive(item, visited);
                }
            }
            else
            {
                repairForeignKeyForNavigation(entity, navValue, navigation);
                repairRecursive(navValue, visited);
            }
        }
    }

    private void repairForeignKeyForNavigation(object owner, object navValue, INavigation navigation)
    {
        var foreignKey = navigation.ForeignKey;
        var dependent = navigation.IsOnDependent ? owner : navValue;
        var principal = navigation.IsOnDependent ? navValue : owner;
        foreach (var (fkProp, pkProp) in foreignKey.Properties.Zip(foreignKey.PrincipalKey.Properties))
        {
            var currentFkVal = _propertyAccessor.GetValue(dependent, fkProp);
            var principalKeyValue = _propertyAccessor.GetValue(principal, pkProp);

            var fkIsDefault = EntityPropertyAccessor.IsDefaultValue(currentFkVal, fkProp.ClrType);
            var principalKeyIsDefault = EntityPropertyAccessor.IsDefaultValue(principalKeyValue, pkProp.ClrType);

            if (fkIsDefault && !principalKeyIsDefault)
            {
                _propertyAccessor.SetValue(dependent, fkProp, principalKeyValue);
            }
            else if (!fkIsDefault && principalKeyIsDefault &&
                (pkProp.IsShadowProperty() || pkProp.PropertyInfo?.CanWrite == true))
            {
                _propertyAccessor.SetValue(principal, pkProp, currentFkVal);
            }
            else if (!fkIsDefault && !principalKeyIsDefault && !Equals(currentFkVal, principalKeyValue))
            {
                throw new InvalidOperationException(
                    $"Foreign key '{fkProp.Name}' value '{currentFkVal}' conflicts with principal key '{pkProp.Name}' value '{principalKeyValue}'.");
            }
        }
    }

}
