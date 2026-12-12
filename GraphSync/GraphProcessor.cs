using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

using System.Collections;
using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;

using GraphSync.Configuration;
using GraphSync.Includes;
using GraphSync.Internal;

namespace GraphSync;

public class GraphProcessor
{
    private readonly DbContext _context;
    private readonly EntityPropertyAccessor _propertyAccessor;

    // Cache for type properties to avoid repeated reflection
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> _typePropertiesCache = new();

    public GraphProcessor(DbContext context)
    {
        _context = context;
        _propertyAccessor = new EntityPropertyAccessor(context);
    }

    public async Task DeleteGraphAsync<T>(
        T entity,
        Func<EntityGraphConfig<T>, EntityGraphConfig<T>>? configure = null,
        CancellationToken cancellationToken = default) where T : class
    {
        if (entity == null) return;

        var config = resolveConfig(configure);
        var operation = new GraphOperationContext(_context, config, cancellationToken);
        var entityType = _context.Model.FindEntityType(typeof(T))
            ?? throw new InvalidOperationException($"Cannot determine entity type for {typeof(T).Name}.");
        var key = entityType.FindPrimaryKey()
            ?? throw new InvalidOperationException($"Cannot determine key for type {typeof(T).Name}");

        object? target = _context.Entry(entity).State != EntityState.Detached
            ? entity
            : null;

        if (target == null)
        {
            var identity = _propertyAccessor.GetEntityIdentity(entity, entityType, out var hasDefaultKey);
            if (identity == null || hasDefaultKey)
                throw new InvalidOperationException($"Cannot delete {typeof(T).Name} without a complete, non-default primary key.");

            var includeTree = IncludeHelper.BuildIncludeTree(typeof(T), config);
            var query = IncludeHelper.ApplyIncludes(_context.Set<T>().AsTracking().AsQueryable(), includeTree);
            target = await query.FirstOrDefaultAsync(
                buildKeyPredicate<T>(key, key.Properties.Select(property => _propertyAccessor.GetValue(entity, property)).ToArray()),
                operation.CancellationToken);
        }

        if (target != null)
            processDeleteEntity(target, config, operation);
    }

    private void processDeleteEntity(object entity, IEntityGraphConfig? config, GraphOperationContext operation)
    {
        operation.CancellationToken.ThrowIfCancellationRequested();
        if (!operation.VisitedEntities.Add(entity)) return;

        if (config != null)
        {
            foreach (var prop in getCachedProperties(entity.GetType()))
            {
                var navType = config.GetNavigationType(prop);
                if (navType is not (EntityNavigationType.Owned or EntityNavigationType.OwnedList)) continue;

                var value = prop.GetValue(entity);
                if (value == null) continue;

                var nestedConfig = config.GetNestedConfig(prop);
                if (navType == EntityNavigationType.Owned)
                {
                    processDeleteEntity(value, nestedConfig, operation);
                }
                else
                {
                    foreach (var item in (IEnumerable)value)
                        if (item != null)
                            processDeleteEntity(item, nestedConfig, operation);
                }
            }
        }

        var entityType = findEntityType(entity.GetType());
        if (entityType?.FindPrimaryKey() != null && !entityType.IsMappedToJson())
            _context.Entry(entity).State = EntityState.Deleted;
    }

    public async Task<T> SyncGraphAsync<T>(
        T source,
        Func<EntityGraphConfig<T>, EntityGraphConfig<T>>? configure = null,
        CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();

        var config = resolveConfig(configure);
        var operation = new GraphOperationContext(_context, config, cancellationToken);
        normalize(source, operation);
        new ForeignKeyFixer(operation).RepairForeignKeys(source);
        validateOwnedLists(source, config, operation);

        var includeTree = IncludeHelper.BuildIncludeTree(typeof(T), config);
        var query = IncludeHelper.ApplyIncludes(_context.Set<T>().AsTracking().AsQueryable(), includeTree);

        var entityType = _context.Model.FindEntityType(typeof(T))
            ?? throw new InvalidOperationException($"Cannot determine entity type for {typeof(T).Name}.");
        var key = entityType.FindPrimaryKey()
            ?? throw new InvalidOperationException($"Cannot determine key for type {typeof(T).Name}");
        var identity = _propertyAccessor.GetEntityIdentity(source, entityType, out var hasDefaultKey);

        var target = identity == null || hasDefaultKey
            ? null
            : await query.FirstOrDefaultAsync(
                buildKeyPredicate<T>(key, key.Properties.Select(property => _propertyAccessor.GetValue(source, property)).ToArray()),
                operation.CancellationToken);

        normalize(source, operation);

        if (config != null)
            attachAssociatedEntities(source, config, operation);

        if (target == null)
        {
            _context.Add(source);
            return source;
        }

        if (config != null)
        {
            await processEntity(source, target, config, operation);
            return target;
        }

        copyScalarProperties(source, target, findEntityType(source.GetType()) ?? entityType, config);

        return target;
    }

    private IEntityGraphConfig? resolveConfig<T>(Func<EntityGraphConfig<T>, EntityGraphConfig<T>>? configure)
    {
        return configure != null
            ? configure(new EntityGraphConfig<T>()).CreateSnapshot()
            : GraphConfig.Get(typeof(T));
    }

    private Expression<Func<T, bool>> buildKeyPredicate<T>(IKey key, object?[] keyValues)
    {
        var param = Expression.Parameter(typeof(T), "x");
        Expression? predicate = null;

        for (var index = 0; index < key.Properties.Count; index++)
        {
            var property = key.Properties[index];
            var efProperty = typeof(EF).GetMethod(nameof(EF.Property))!
                .MakeGenericMethod(property.ClrType);
            var member = Expression.Call(efProperty, param, Expression.Constant(property.Name));
            var underlyingType = Nullable.GetUnderlyingType(property.ClrType);
            Expression constant = keyValues[index] == null
                ? Expression.Constant(null, property.ClrType)
                : Expression.Constant(keyValues[index], underlyingType ?? property.ClrType);
            if (constant.Type != member.Type)
                constant = Expression.Convert(constant, member.Type);
            var equals = Expression.Equal(member, constant);
            predicate = predicate == null ? equals : Expression.AndAlso(predicate, equals);
        }

        return Expression.Lambda<Func<T, bool>>(predicate!, param);
    }


    private void validateOwnedLists(object entity, IEntityGraphConfig? config, GraphOperationContext operation)
    {
        operation.CancellationToken.ThrowIfCancellationRequested();
        if (config == null || !operation.ValidatedEntities.Add(entity)) return;

        foreach (var prop in getCachedProperties(entity.GetType()))
        {
            var navigationType = config.GetNavigationType(prop);
            if (navigationType == EntityNavigationType.None) continue;

            var value = prop.GetValue(entity);
            if (value == null) continue;

            var nestedConfig = config.GetNestedConfig(prop);
            if (navigationType == EntityNavigationType.Owned)
            {
                validateOwnedLists(value, nestedConfig, operation);
            }
            else if (navigationType == EntityNavigationType.OwnedList)
            {
                var itemType = getUnderlyingType(prop.PropertyType);
                var key = findEntityType(itemType)?.FindPrimaryKey();
                var identities = new HashSet<EntityIdentity>();
                foreach (var item in (IEnumerable)value)
                {
                    if (item == null)
                        throw new InvalidOperationException($"Owned list '{entity.GetType().Name}.{prop.Name}' cannot contain null items.");

                    if (key != null)
                    {
                        var identity = _propertyAccessor.GetEntityIdentity(item, key, out var hasDefaultKey);
                        if (identity != null && !hasDefaultKey && !identities.Add(identity))
                        {
                            throw new InvalidOperationException(
                                $"Owned list '{entity.GetType().Name}.{prop.Name}' contains duplicate primary key '{identity}'.");
                        }
                    }

                    validateOwnedLists(item, nestedConfig, operation);
                }
            }
        }
    }

    private Task processEntity(
        object source,
        object target,
        IEntityGraphConfig config,
        GraphOperationContext operation)
    {
        if (!operation.ActiveEntities.Add(source)) return Task.CompletedTask;

        return processEntityWithCycleGuard(source, target, config, operation);
    }

    private async Task processEntityWithCycleGuard(
        object source,
        object target,
        IEntityGraphConfig config,
        GraphOperationContext operation)
    {
        try
        {
            await processEntityCore(source, target, config, operation);
        }
        finally
        {
            operation.ActiveEntities.Remove(source);
        }
    }

    private async Task processEntityCore(
        object source,
        object target,
        IEntityGraphConfig config,
        GraphOperationContext operation)
    {
        operation.CancellationToken.ThrowIfCancellationRequested();
        if (source == null || target == null) return;

        var type = source.GetType();
        var entityType = findEntityType(type)
            ?? throw new InvalidOperationException($"Cannot determine EF entity type for {type.Name}.");
        copyScalarProperties(source, target, entityType, config);

        var props = getCachedProperties(type);

        // Procesa propiedades de navegación
        foreach (var prop in props)
        {
            var navType = config.GetNavigationType(prop);
            if (navType == EntityNavigationType.None) continue;

            var sourceVal = prop.GetValue(source);
            var targetVal = prop.GetValue(target);
            var nestedConfig = config.GetNestedConfig(prop);

            switch (navType)
            {
                case EntityNavigationType.Owned:
                    if (sourceVal == null)
                    {
                        var referencedOwned = await findOwnedPrincipalByForeignKey(source, prop, operation);
                        if (referencedOwned != null)
                        {
                            prop.SetValue(target, referencedOwned);
                            if (targetVal != null && !ReferenceEquals(targetVal, referencedOwned))
                                removeOwnedEntity(targetVal, nestedConfig, operation);
                        }
                        else
                        {
                            prop.SetValue(target, null);
                            if (targetVal != null)
                                removeOwnedEntity(targetVal, nestedConfig, operation);
                        }
                    }
                    else
                    {
                        await syncOwnedReference(target, prop, sourceVal, targetVal, nestedConfig!, operation);
                    }
                    break;

                case EntityNavigationType.OwnedList:
                    await syncOwnedList(target, prop, sourceVal, targetVal, nestedConfig!, operation);
                    break;

                case EntityNavigationType.Associated:
                case EntityNavigationType.AssociatedList:
                    break;
            }
        }
    }

    private async Task syncOwnedReference(
        object owner,
        PropertyInfo navigationProperty,
        object sourceOwned,
        object? targetOwned,
        IEntityGraphConfig nestedConfig,
        GraphOperationContext operation)
    {
        var existingOwned = targetOwned ?? await findOwnedPrincipalByForeignKey(owner, navigationProperty, operation);
        var ownedType = findEntityType(sourceOwned.GetType());
        var ownedKey = ownedType?.FindPrimaryKey();
        var sourceHasDefaultKey = false;
        var sourceIdentity = ownedType == null || ownedKey == null
            ? null
            : _propertyAccessor.GetEntityIdentity(sourceOwned, ownedType, out sourceHasDefaultKey);
        var sourceIsNew = ownedKey != null && sourceIdentity != null && sourceHasDefaultKey;
        var targetIdentity = ownedKey == null || existingOwned == null
            ? null
            : _propertyAccessor.GetEntityIdentity(existingOwned, ownedKey, out _);

        if (existingOwned == null || sourceIsNew)
        {
            attachAssociatedEntities(sourceOwned, nestedConfig, operation);
            _context.Add(sourceOwned);
            navigationProperty.SetValue(owner, sourceOwned);
            if (existingOwned != null && !ReferenceEquals(existingOwned, sourceOwned))
                removeOwnedEntity(existingOwned, nestedConfig, operation);
            return;
        }

        if (sourceIdentity != null && targetIdentity != null && !_propertyAccessor.AreEqual(sourceIdentity, targetIdentity))
        {
            throw new InvalidOperationException(
                $"Owned reference '{owner.GetType().Name}.{navigationProperty.Name}' cannot change identity from '{targetIdentity}' to '{sourceIdentity}'.");
        }

        navigationProperty.SetValue(owner, existingOwned);
        await processEntity(sourceOwned, existingOwned, nestedConfig, operation);
    }

    private void copyScalarProperties(
        object source,
        object target,
        IEntityType entityType,
        IEntityGraphConfig? config)
    {
        var keyProperties = entityType.FindPrimaryKey()?.Properties
            .Select(property => property.Name)
            .ToHashSet() ?? new HashSet<string>();
        var ownedForeignKeyProperties = config == null
            ? new HashSet<string>()
            : entityType.GetNavigations()
                .Where(navigation => navigation.IsOnDependent && navigation.PropertyInfo != null &&
                    config.GetNavigationType(navigation.PropertyInfo) is EntityNavigationType.Owned or EntityNavigationType.OwnedList)
                .SelectMany(navigation => navigation.ForeignKey.Properties)
                .Select(property => property.Name)
                .ToHashSet();

        foreach (var property in entityType.GetProperties())
        {
            var propertyInfo = property.PropertyInfo;
            var fieldInfo = property.FieldInfo;
            if (property.IsShadowProperty() ||
                keyProperties.Contains(property.Name) ||
                ownedForeignKeyProperties.Contains(property.Name) ||
                property.GetAfterSaveBehavior() == PropertySaveBehavior.Ignore ||
                (propertyInfo?.SetMethod == null && fieldInfo == null))
            {
                continue;
            }

            var sourceValue = _propertyAccessor.GetValue(source, property);
            var targetValue = _propertyAccessor.GetValue(target, property);
            if (!Equals(sourceValue, targetValue))
                _propertyAccessor.SetValue(target, property, sourceValue);
        }
    }

    private async Task<object?> findOwnedPrincipalByForeignKey(
        object owner,
        PropertyInfo navigationProperty,
        GraphOperationContext operation)
    {
        var ownerType = findEntityType(owner.GetType());
        var navigation = ownerType?.FindNavigation(navigationProperty.Name);
        if (navigation == null || !navigation.IsOnDependent)
            return null;

        var principalKeyValues = navigation.ForeignKey.Properties
            .Select(property => _propertyAccessor.GetValue(owner, property))
            .ToArray();
        var hasDefaultKey = principalKeyValues
            .Select((value, index) => EntityPropertyAccessor.IsDefaultValue(value, navigation.ForeignKey.PrincipalKey.Properties[index].ClrType))
            .Any(isDefault => isDefault);
        if (hasDefaultKey)
            return null;

        var principalKey = navigation.ForeignKey.PrincipalKey;
        var queryMethod = typeof(GraphProcessor)
            .GetMethod(nameof(findByPropertiesAsync), BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(navigation.TargetEntityType.ClrType);
        var queryTask = (Task<object?>)queryMethod.Invoke(
            this,
            [principalKey.Properties, principalKeyValues, operation.CancellationToken])!;
        return await queryTask;
    }

    private async Task<object?> findByPropertiesAsync<TEntity>(
        IReadOnlyList<IProperty> properties,
        object?[] values,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        var parameter = Expression.Parameter(typeof(TEntity), "entity");
        Expression? predicate = null;
        for (var index = 0; index < properties.Count; index++)
        {
            var property = properties[index];
            var efProperty = typeof(EF).GetMethod(nameof(EF.Property))!
                .MakeGenericMethod(property.ClrType);
            var member = Expression.Call(efProperty, parameter, Expression.Constant(property.Name));
            var underlyingType = Nullable.GetUnderlyingType(property.ClrType);
            Expression constant = Expression.Constant(values[index], underlyingType ?? property.ClrType);
            if (constant.Type != member.Type)
                constant = Expression.Convert(constant, member.Type);

            var equals = Expression.Equal(member, constant);
            predicate = predicate == null ? equals : Expression.AndAlso(predicate, equals);
        }

        var typedQuery = _context.Set<TEntity>().AsTracking().AsQueryable();
        return await typedQuery.FirstOrDefaultAsync(
            Expression.Lambda<Func<TEntity, bool>>(predicate!, parameter),
            cancellationToken);
    }

    private void removeOwnedEntity(object entity, IEntityGraphConfig? config, GraphOperationContext operation)
    {
        operation.CancellationToken.ThrowIfCancellationRequested();
        if (!operation.RemovedEntities.Add(entity)) return;

        if (config != null)
        {
            foreach (var prop in getCachedProperties(entity.GetType()))
            {
                var navigationType = config.GetNavigationType(prop);
                var value = prop.GetValue(entity);
                if (value == null) continue;

                var nestedConfig = config.GetNestedConfig(prop);
                if (navigationType == EntityNavigationType.Owned)
                {
                    removeOwnedEntity(value, nestedConfig, operation);
                }
                else if (navigationType == EntityNavigationType.OwnedList)
                {
                    foreach (var item in (IEnumerable)value)
                        if (item != null)
                            removeOwnedEntity(item, nestedConfig, operation);
                }
            }
        }

        var entityType = findEntityType(entity.GetType());
        if (entityType?.FindPrimaryKey() != null && !entityType.IsMappedToJson())
            _context.Entry(entity).State = EntityState.Deleted;
    }

    private void attachAssociatedEntities(object entity, IEntityGraphConfig config, GraphOperationContext operation)
    {
        operation.CancellationToken.ThrowIfCancellationRequested();
        if (entity == null || !operation.AttachedEntities.Add(entity)) return;

        var type = entity.GetType();

        var props = getCachedProperties(type);
        foreach (var prop in props)
        {
            var navType = config.GetNavigationType(prop);
            if (navType == EntityNavigationType.None) continue;

            var val = prop.GetValue(entity);
            if (val == null) continue;

            switch (navType)
            {
                case EntityNavigationType.Associated:
                    var associated = attachIfNotTracked(val, operation);
                    if (!ReferenceEquals(associated, val))
                    {
                        if (!prop.CanWrite)
                            throw new InvalidOperationException(
                                $"Associated reference '{type.Name}.{prop.Name}' cannot replace a disconnected instance.");
                        prop.SetValue(entity, associated);
                    }
                    break;

                case EntityNavigationType.AssociatedList:
                    var associatedItems = ((IEnumerable)val).Cast<object>().ToList();
                    var collection = val as IList;
                    var changed = false;
                    for (var index = 0; index < associatedItems.Count; index++)
                    {
                        var associatedItem = attachIfNotTracked(associatedItems[index], operation);
                        if (ReferenceEquals(associatedItem, associatedItems[index])) continue;

                        changed = true;
                        if (collection != null)
                            collection[index] = associatedItem;
                        else
                            associatedItems[index] = associatedItem;
                    }

                    if (changed && collection == null)
                    {
                        if (!prop.CanWrite || !prop.PropertyType.IsAssignableFrom(typeof(List<>).MakeGenericType(getUnderlyingType(prop.PropertyType))))
                            throw new InvalidOperationException(
                                $"Associated collection '{type.Name}.{prop.Name}' cannot replace disconnected instances.");

                        var replacement = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(getUnderlyingType(prop.PropertyType)))!;
                        foreach (var item in associatedItems)
                            replacement.Add(item);
                        prop.SetValue(entity, replacement);
                    }
                    break;

                case EntityNavigationType.Owned:
                    attachAssociatedEntities(val, config.GetNestedConfig(prop)!, operation);
                    break;

                case EntityNavigationType.OwnedList:
                    foreach (var item in (IEnumerable)val)
                        attachAssociatedEntities(item, config.GetNestedConfig(prop)!, operation);
                    break;
            }
        }
    }

    private object attachIfNotTracked(object entity, GraphOperationContext operation)
    {
        if (operation.NormalizedEntities.TryGetValue(entity, out var normalizedEntity))
            entity = normalizedEntity;

        if (_context.Entry(entity).State != EntityState.Detached)
            return entity;

        var entityType = findEntityType(entity.GetType());
        var key = entityType?.FindPrimaryKey();
        if (key == null)
            throw new InvalidOperationException($"Associated entity '{entity.GetType().Name}' has no primary key.");

        var identity = _propertyAccessor.GetEntityIdentity(entity, key, out var hasDefaultKey);
        if (identity == null || hasDefaultKey)
            throw new InvalidOperationException(
                $"Associated entity '{entity.GetType().Name}' must have a complete, non-default primary key.");

        var tracked = _context.ChangeTracker.Entries()
            .FirstOrDefault(entry => entry.Metadata.ClrType == entityType!.ClrType &&
                _propertyAccessor.AreEqual(identity, _propertyAccessor.GetEntityIdentity(entry.Entity, key, out var trackedHasDefaultKey)) &&
                !trackedHasDefaultKey)?.Entity;
        if (tracked != null)
            return tracked;

        _context.Attach(entity);
        return entity;
    }

    private async Task syncOwnedList(
        object targetOwner,
        PropertyInfo prop,
        object? sourceVal,
        object? targetVal,
        IEntityGraphConfig config,
        GraphOperationContext operation)
    {
        operation.CancellationToken.ThrowIfCancellationRequested();
        if (sourceVal == null) return;

        var sourceList = ((IEnumerable)sourceVal).Cast<object>().ToList();
        var itemType = getUnderlyingType(prop.PropertyType);
        var entityType = findEntityType(itemType);
        var key = entityType?.FindPrimaryKey();
        var targetList = targetVal != null && !ReferenceEquals(sourceVal, targetVal)
            ? ((IEnumerable)targetVal).Cast<object>().ToList()
            : new List<object>();
        addTrackedOwnedItems(targetOwner, prop, entityType, targetList);

        var newList = new List<object>(sourceList.Count);
        if (key == null || key.Properties.Any(property => property.Name.StartsWith("__synthesized")))
        {
            foreach (var sourceItem in sourceList)
            {
                attachAssociatedEntities(sourceItem, config, operation);
                newList.Add(sourceItem);
            }
        }
        else
        {
            var targetMap = new Dictionary<EntityIdentity, object>(targetList.Count);
            foreach (var targetItem in targetList)
            {
                var identity = _propertyAccessor.GetEntityIdentity(targetItem, key, out var hasDefaultKey);
                if (identity != null && !hasDefaultKey)
                    targetMap.TryAdd(identity, targetItem);
            }

            var sourceIdentities = new HashSet<EntityIdentity>();
            foreach (var sourceItem in sourceList)
            {
                var identity = _propertyAccessor.GetEntityIdentity(sourceItem, key, out var hasDefaultKey);
                if (identity != null && !hasDefaultKey && !sourceIdentities.Add(identity))
                {
                    throw new InvalidOperationException(
                        $"Owned list '{targetOwner.GetType().Name}.{prop.Name}' contains duplicate primary key '{identity}'.");
                }

                if (identity != null && !hasDefaultKey && targetMap.TryGetValue(identity, out var targetItem))
                {
                    var targetEntry = _context.Entry(targetItem);
                    if (targetEntry.State == EntityState.Deleted)
                        targetEntry.State = EntityState.Unchanged;

                    await processEntity(sourceItem, targetItem, config, operation);
                    newList.Add(targetItem);
                    targetMap.Remove(identity);
                }
                else
                {
                    attachAssociatedEntities(sourceItem, config, operation);
                    if (_context.Entry(sourceItem).State == EntityState.Detached)
                        _context.Add(sourceItem);
                    newList.Add(sourceItem);
                }
            }

            foreach (var item in targetMap.Values)
                removeOwnedEntity(item, config, operation);
        }

        if (prop.CanWrite)
        {
            var replacement = createOwnedCollection(prop.PropertyType, itemType, newList);
            prop.SetValue(targetOwner, replacement);
        }
        else if (prop.GetValue(targetOwner) is { } existingCollection)
        {
            replaceCollectionContents(existingCollection, itemType, newList, targetOwner, prop);
        }
        else
        {
            throw new InvalidOperationException(
                $"Owned collection '{targetOwner.GetType().Name}.{prop.Name}' has no setter and no initialized collection.");
        }
    }

    private static object createOwnedCollection(Type propertyType, Type itemType, List<object> items)
    {
        if (propertyType.IsArray)
        {
            var array = Array.CreateInstance(itemType, items.Count);
            for (var index = 0; index < items.Count; index++)
                array.SetValue(items[index], index);
            return array;
        }

        var listType = typeof(List<>).MakeGenericType(itemType);
        if (propertyType.IsAssignableFrom(listType))
            return createCollection(listType, itemType, items);

        var hashSetType = typeof(HashSet<>).MakeGenericType(itemType);
        if (propertyType.IsAssignableFrom(hashSetType))
            return createCollection(hashSetType, itemType, items);

        if (!propertyType.IsInterface && !propertyType.IsAbstract &&
            propertyType.GetConstructor(Type.EmptyTypes) != null &&
            getCollectionInterface(propertyType, itemType) != null)
        {
            return createCollection(propertyType, itemType, items);
        }

        throw new InvalidOperationException(
            $"Owned collection '{propertyType.Name}' must support List<{itemType.Name}>, HashSet<{itemType.Name}>, arrays, or a constructible ICollection<{itemType.Name}>.");
    }

    private static object createCollection(Type collectionType, Type itemType, List<object> items)
    {
        var collection = Activator.CreateInstance(collectionType)
            ?? throw new InvalidOperationException($"Cannot create owned collection '{collectionType.Name}'.");
        addCollectionItems(collection, itemType, items);
        return collection;
    }

    private static void replaceCollectionContents(
        object collection,
        Type itemType,
        List<object> items,
        object owner,
        PropertyInfo property)
    {
        var collectionInterface = getCollectionInterface(collection.GetType(), itemType);
        if (collectionInterface == null)
        {
            throw new InvalidOperationException(
                $"Owned collection '{owner.GetType().Name}.{property.Name}' without a setter must implement ICollection<{itemType.Name}>.");
        }

        if ((bool)collectionInterface.GetProperty(nameof(ICollection<object>.IsReadOnly))!.GetValue(collection)!)
        {
            throw new InvalidOperationException(
                $"Owned collection '{owner.GetType().Name}.{property.Name}' without a setter must be mutable.");
        }

        collectionInterface.GetMethod(nameof(ICollection<object>.Clear))!.Invoke(collection, null);
        addCollectionItems(collection, itemType, items);
    }

    private static void addCollectionItems(object collection, Type itemType, List<object> items)
    {
        var collectionInterface = getCollectionInterface(collection.GetType(), itemType)
            ?? throw new InvalidOperationException($"Owned collection '{collection.GetType().Name}' must implement ICollection<{itemType.Name}>.");
        var addMethod = collectionInterface.GetMethod(nameof(ICollection<object>.Add))!;
        foreach (var item in items)
            addMethod.Invoke(collection, [item]);
    }

    private static Type? getCollectionInterface(Type type, Type itemType)
    {
        var collectionType = typeof(ICollection<>).MakeGenericType(itemType);
        return collectionType.IsAssignableFrom(type) ? collectionType : null;
    }

    private void addTrackedOwnedItems(object targetOwner, PropertyInfo navigationProperty, IEntityType? itemEntityType, List<object> targetItems)
    {
        if (itemEntityType == null) return;

        var ownerType = findEntityType(targetOwner.GetType());
        var navigation = ownerType?.FindNavigation(navigationProperty.Name);
        if (navigation == null || navigation.IsOnDependent) return;

        var principalValues = navigation.ForeignKey.PrincipalKey.Properties
            .Select(property => _propertyAccessor.GetValue(targetOwner, property))
            .ToArray();

        foreach (var entry in _context.ChangeTracker.Entries()
                     .Where(entry => entry.Metadata.ClrType == itemEntityType.ClrType &&
                         entry.State is EntityState.Unchanged or EntityState.Modified or EntityState.Deleted))
        {
            var belongsToOwner = navigation.ForeignKey.Properties
                .Select((property, index) => Equals(_propertyAccessor.GetValue(entry.Entity, property), principalValues[index]))
                .All(matches => matches);

            if (belongsToOwner && !targetItems.Contains(entry.Entity, ReferenceEqualityComparer.Instance))
                targetItems.Add(entry.Entity);
        }
    }

    private Type getUnderlyingType(Type type)
    {
        if (type.IsArray) return type.GetElementType()!;

        var enumerableInterface = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>)
            ? type
            : type.GetInterfaces()
                .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));

        return enumerableInterface?.GetGenericArguments().First() ?? type;
    }

    private PropertyInfo[] getCachedProperties(Type type)
    {
        return _typePropertiesCache.GetOrAdd(type, t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance));
    }

    internal void normalize<TEntity>(TEntity root)
        where TEntity : class
    {
        var operation = new GraphOperationContext(_context, GraphConfig.Get(typeof(TEntity)), CancellationToken.None);
        normalize(root, operation);
    }

    private void normalize<TEntity>(TEntity root, GraphOperationContext operation)
        where TEntity : class
    {
        operation.CancellationToken.ThrowIfCancellationRequested();
        var autoDetect = operation.DbContext.ChangeTracker.AutoDetectChangesEnabled;
        try
        {
            operation.DbContext.ChangeTracker.AutoDetectChangesEnabled = false;
            operation.BeginNormalizationPass();

            var parents = new Stack<(object parent, PropertyInfo prop, object? container)>();
            normalizeInternal(root, operation.Configuration, false, true, operation, parents);
        }
        finally
        {
            operation.DbContext.ChangeTracker.AutoDetectChangesEnabled = autoDetect;
        }
    }

    private void normalizeInternal(
        object? entity,
        IEntityGraphConfig? config,
        bool resolveIdentity,
        bool traverseChildren,
        GraphOperationContext operation,
        Stack<(object parent, PropertyInfo prop, object? container)> parents)
    {
        if (entity == null) return;

        var sourceEntity = entity;
        var type = entity.GetType();
        var entityType = findEntityType(type);
        var key = entityType?.FindPrimaryKey();
        if (resolveIdentity && key != null)
        {
            var identity = _propertyAccessor.GetEntityIdentity(entity, key, out var hasDefaultKey);
            if (identity != null && !hasDefaultKey)
            {
                if (operation.NormalizedByIdentity.TryGetValue(identity, out var existing))
                {
                    replaceInParents(entity, existing, parents);
                    operation.NormalizedEntities[sourceEntity] = existing;
                    return;
                }

                var tracked = _context.ChangeTracker.Entries()
                    .Select(entry => entry.Entity)
                    .FirstOrDefault(candidate =>
                    {
                        var candidateType = findEntityType(candidate.GetType());
                        var candidateKey = candidateType?.FindPrimaryKey();
                        return candidateType?.ClrType == entityType!.ClrType &&
                            candidateKey != null &&
                            _propertyAccessor.AreEqual(identity, _propertyAccessor.GetEntityIdentity(candidate, candidateKey, out var candidateHasDefaultKey)) &&
                            !candidateHasDefaultKey;
                    });

                if (tracked != null && !ReferenceEquals(tracked, entity))
                {
                    replaceInParents(entity, tracked, parents);
                    entity = tracked;
                }

                operation.NormalizedByIdentity[identity] = entity;
            }
        }

        operation.NormalizedEntities[sourceEntity] = entity;
        if (!operation.NormalizationVisitedEntities.Add(entity) || !traverseChildren || config == null) return;

        foreach (var prop in getCachedProperties(entity.GetType()))
        {
            var navigationType = config.GetNavigationType(prop);
            if (navigationType == EntityNavigationType.None) continue;

            var nestedConfig = config.GetNestedConfig(prop);
            var mergeNestedValues = navigationType is EntityNavigationType.Owned or EntityNavigationType.OwnedList;
            var value = prop.GetValue(entity);

            if (navigationType is EntityNavigationType.OwnedList or EntityNavigationType.AssociatedList)
            {
                if (value is not IEnumerable items) continue;

                var container = value;
                foreach (var item in items.Cast<object>().ToList())
                {
                    if (item == null) continue;
                    parents.Push((entity, prop, container));
                    normalizeInternal(item, nestedConfig, !mergeNestedValues, mergeNestedValues, operation, parents);
                    parents.Pop();
                }
            }
            else
            {
                parents.Push((entity, prop, null));
                normalizeInternal(value, nestedConfig, !mergeNestedValues, mergeNestedValues, operation, parents);
                parents.Pop();
            }
        }
    }

    private IEntityType? findEntityType(Type type)
    {
        return _context.Model.FindEntityType(type)
            ?? _context.Model.GetEntityTypes().FirstOrDefault(entityType => entityType.ClrType.IsAssignableFrom(type));
    }

    private void replaceInParents(object oldEntity, object newEntity, Stack<(object parent, PropertyInfo prop, object? container)> parents)
    {
        if (!parents.Any()) return;

        var (parent, prop, container) = parents.Peek();

        if (container is IList list)
        {
            for (var index = 0; index < list.Count; index++)
            {
                if (ReferenceEquals(list[index], oldEntity))
                {
                    list[index] = newEntity;
                    return;
                }
            }
        }
        else if (container != null)
        {
            var collectionInterface = getCollectionInterface(container.GetType(), getUnderlyingType(prop.PropertyType));
            if (collectionInterface != null &&
                !(bool)collectionInterface.GetProperty(nameof(ICollection<object>.IsReadOnly))!.GetValue(container)!)
            {
                collectionInterface.GetMethod(nameof(ICollection<object>.Remove))!.Invoke(container, [oldEntity]);
                collectionInterface.GetMethod(nameof(ICollection<object>.Add))!.Invoke(container, [newEntity]);
                return;
            }

            throw new InvalidOperationException(
                $"Collection '{parent.GetType().Name}.{prop.Name}' must be mutable to replace normalized entities.");
        }
        else if (prop.CanWrite && ReferenceEquals(prop.GetValue(parent), oldEntity))
        {
            prop.SetValue(parent, newEntity);
        }
    }
}