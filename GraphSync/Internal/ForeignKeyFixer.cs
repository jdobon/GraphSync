using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

using System.Collections;

using GraphSync.Configuration;

namespace GraphSync.Internal;

internal sealed class ForeignKeyFixer
{
    private readonly GraphOperationContext _operation;
    private readonly EntityPropertyAccessor _propertyAccessor;

    internal ForeignKeyFixer(GraphOperationContext operation)
    {
        _operation = operation;
        _propertyAccessor = new EntityPropertyAccessor(operation.DbContext);
    }

    internal void RepairForeignKeys(object root)
    {
        repairRecursive(root, _operation.Configuration, _operation.Configuration != null);
    }

    private void repairRecursive(object? entity, IEntityGraphConfig? config, bool configurationScoped)
    {
        _operation.CancellationToken.ThrowIfCancellationRequested();
        if (entity == null || !_operation.ForeignKeyVisitedEntities.Add(entity)) return;
        if (configurationScoped && config == null) return;

        var entityType = _operation.DbContext.Model.FindEntityType(entity.GetType())
            ?? _operation.DbContext.Model.GetEntityTypes().FirstOrDefault(candidate => candidate.ClrType.IsAssignableFrom(entity.GetType()));
        if (entityType == null) return;

        foreach (var navigation in entityType.GetNavigations())
        {
            var property = navigation.PropertyInfo;
            if (config != null && (property == null || config.GetNavigationType(property) == EntityNavigationType.None))
                continue;

            var navValue = property?.GetValue(entity);
            if (navValue == null) continue;
            var nestedConfig = property == null ? null : config?.GetNestedConfig(property);

            if (navigation.IsCollection)
            {
                foreach (var item in (IEnumerable)navValue)
                {
                    if (item == null) continue;
                    repairForeignKeyForNavigation(entity, item, navigation);
                    repairRecursive(item, nestedConfig, configurationScoped);
                }
            }
            else
            {
                repairForeignKeyForNavigation(entity, navValue, navigation);
                repairRecursive(navValue, nestedConfig, configurationScoped);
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
