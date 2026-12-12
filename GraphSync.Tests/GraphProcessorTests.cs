using GraphSync;
using GraphSync.Configuration;
using GraphSync.Data.Models;
using GraphSync.Internal;
using Microsoft.EntityFrameworkCore;

namespace GraphSync.Tests;

[TestClass]
[DoNotParallelize]
public sealed class GraphProcessorTests
{
    [TestMethod]
    public async Task SyncGraph_NewArticle_AddsOwnedGraphAndKeepsAssociatedEntitiesUnchanged()
    {
        using var context = CreateContext();
        var section = new Seccion
        {
            SeccionId = 42,
            Descripcion = "Electrónica",
            Abreviatura = "ELEC"
        };
        context.Attach(section);

        var language = new Idioma
        {
            IdiomaId = 17,
            Descripcion = "Español",
            TipoIdiomaId = 3
        };
        var article = new Articulo
        {
            Seccion = section,
            Stock = new Stock { Cantidad = 12 },
            MetaData = new MetaData { MetaStr = "Ficha", MetaInt = 7 },
            Precios = [new Precio { Valor = 19.99m }],
            Idiomas = [new IdiomaArticulo { IdiomaId = 17, Idioma = language, Descripcion = "Descripción" }]
        };

        var result = await new GraphProcessor(context).SyncGraphAsync(article, ConfigureArticleGraph());

        Assert.AreSame(article, result);
        Assert.AreEqual(42, article.SeccionId);
        Assert.AreEqual(EntityState.Added, context.Entry(article).State);
        Assert.AreEqual(EntityState.Added, context.Entry(article.Stock).State);
        Assert.AreEqual(EntityState.Added, context.Entry(article.Precios[0]).State);
        Assert.AreEqual(EntityState.Added, context.Entry(article.Idiomas[0]).State);
        Assert.AreEqual(EntityState.Unchanged, context.Entry(section).State);
        Assert.AreEqual(EntityState.Unchanged, context.Entry(language).State);
    }

    [TestMethod]
    public async Task SyncGraph_ExistingArticle_ReconcilesScalarsAndOwnedCollections()
    {
        var databaseName = CreateDatabaseName();
        SeedArticle(databaseName);

        using (var context = CreateContext(databaseName))
        {
            context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
            var newPrice = new Precio { Valor = 30m };

            var source = new Articulo
            {
                ArticuloId = 1,
                SeccionId = 42,
                StockId = 8,
                Referencia = "REF-UPDATED",
                Descripcion = "Artículo actualizado",
                Stock = new Stock { StockId = 8, Cantidad = 25 },
                MetaData = new MetaData { MetaStr = "Meta actualizada", MetaInt = 9 },
                Precios =
                [
                    new Precio { PrecioId = 11, ArticuloId = 1, Valor = 15m },
                    newPrice
                ],
                Idiomas = []
            };

            var result = await new GraphProcessor(context).SyncGraphAsync(source, ConfigureArticleGraph());

            Assert.AreEqual(EntityState.Modified, context.Entry(result).State);
            Assert.AreEqual(EntityState.Modified, context.Entry(result.Stock).State);
            Assert.AreEqual(EntityState.Modified, context.Entry(result.Precios.Single(price => price.PrecioId == 11)).State);
            Assert.AreEqual(EntityState.Added, context.Entry(newPrice).State);
            Assert.AreEqual(EntityState.Deleted, context.Entry(context.ChangeTracker.Entries<Precio>().Single(entry => entry.Entity.PrecioId == 12).Entity).State);
            Assert.AreEqual(EntityState.Deleted, context.ChangeTracker.Entries<IdiomaArticulo>().Single().State);
            Assert.AreEqual("REF-UPDATED", result.Referencia);
            Assert.AreEqual("Artículo actualizado", result.Descripcion);

            context.SaveChanges();
        }

        using var verification = CreateContext(databaseName);
        var saved = verification.Articulos.Include(article => article.Stock)
            .Include(article => article.Precios)
            .Include(article => article.Idiomas)
            .Single();
        Assert.AreEqual(25, saved.Stock.Cantidad);
        Assert.AreEqual("Meta actualizada", saved.MetaData.MetaStr);
        Assert.AreEqual(9, saved.MetaData.MetaInt);
        Assert.AreEqual("REF-UPDATED", saved.Referencia);
        Assert.AreEqual("Artículo actualizado", saved.Descripcion);
        Assert.HasCount(2, saved.Precios);
        Assert.AreEqual(15m, saved.Precios.Single(price => price.PrecioId == 11).Valor);
        Assert.AreEqual(30m, saved.Precios.Single(price => price.PrecioId != 11).Valor);
        Assert.IsEmpty(saved.Idiomas);
        Assert.AreEqual(1, verification.Idiomas.Count());
    }

    [TestMethod]
    public async Task SyncGraph_ExistingArticleWithNullOwnedReferenceAndForeignKey_PreservesPersistedReference()
    {
        var databaseName = CreateDatabaseName();
        SeedArticle(databaseName);

        using var context = CreateContext(databaseName);
        var source = new Articulo { ArticuloId = 1, StockId = 8, Stock = null! };

        var result = await new GraphProcessor(context).SyncGraphAsync(source, ConfigureArticleGraph());

        Assert.IsNotNull(result.Stock);
        Assert.AreEqual(8, result.Stock.StockId);
        Assert.AreEqual(EntityState.Unchanged, context.Entry(result.Stock).State);
        Assert.AreEqual(10, result.Stock.Cantidad);
    }

    [TestMethod]
    public void ForeignKeyFixer_RepairsOnlyNavigationsInConfiguredGraph()
    {
        using var context = CreateContext();
        var section = new Seccion { SeccionId = 42, Descripcion = "Section", Abreviatura = "SEC" };
        var article = new Articulo { Seccion = section };
        var ownedOnlyConfiguration = new EntityGraphConfig<Articulo>()
            .Owned(entity => entity.Stock)
            .CreateSnapshot();
        var unconfiguredOperation = new GraphOperationContext(context, ownedOnlyConfiguration, CancellationToken.None);

        new ForeignKeyFixer(unconfiguredOperation).RepairForeignKeys(article);

        Assert.AreEqual(0, article.SeccionId);

        var associatedConfiguration = new EntityGraphConfig<Articulo>()
            .Associated(entity => entity.Seccion)
            .CreateSnapshot();
        var configuredOperation = new GraphOperationContext(context, associatedConfiguration, CancellationToken.None);

        new ForeignKeyFixer(configuredOperation).RepairForeignKeys(article);

        Assert.AreEqual(42, article.SeccionId);
    }

    [TestMethod]
    public async Task SyncGraph_RepairsShadowAlternatePrincipalKeyFromForeignKey()
    {
        using var context = CreateContext();
        var principal = new AlternateKeyPrincipal { AlternateKeyPrincipalId = 2, Name = "Referenced" };
        var dependent = new AlternateKeyDependent
        {
            AlternateKeyDependentId = 6,
            PrincipalCode = 42,
            Reference = principal
        };
        var configure = (EntityGraphConfig<AlternateKeyDependent> config) => config
            .Owned(entity => entity.Reference);

        var result = await new GraphProcessor(context).SyncGraphAsync(dependent, configure);

        Assert.AreSame(dependent, result);
        Assert.AreEqual(42, context.Entry(principal).Property<int>("AlternateCode").CurrentValue);
        Assert.AreEqual(EntityState.Added, context.Entry(principal).State);
    }

    [TestMethod]
    public async Task SyncGraph_NullOwnedReference_ResolvesShadowAlternatePrincipalKey()
    {
        using var context = CreateContext();
        var principal = new AlternateKeyPrincipal { AlternateKeyPrincipalId = 1, Name = "Referenced" };
        var dependent = new AlternateKeyDependent
        {
            AlternateKeyDependentId = 5,
            PrincipalCode = 42,
            Reference = principal
        };
        context.Entry(principal).Property<int>("AlternateCode").CurrentValue = 42;
        context.AlternateKeyDependents.Add(dependent);
        context.SaveChanges();
        context.ChangeTracker.Clear();
        context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;

        var source = new AlternateKeyDependent
        {
            AlternateKeyDependentId = 5,
            PrincipalCode = 42,
            Reference = null
        };
        var configure = (EntityGraphConfig<AlternateKeyDependent> config) => config
            .Owned(entity => entity.Reference);

        var result = await new GraphProcessor(context).SyncGraphAsync(source, configure);

        Assert.IsNotNull(result.Reference);
        Assert.AreEqual(1, result.Reference.AlternateKeyPrincipalId);
        Assert.AreEqual(42, context.Entry(result.Reference).Property<int>("AlternateCode").CurrentValue);
        Assert.AreEqual(EntityState.Unchanged, context.Entry(result.Reference).State);
        Assert.AreEqual(0, context.ChangeTracker.Entries<AlternateKeyPrincipal>()
            .Count(entry => entry.State == EntityState.Deleted));
    }

    [TestMethod]
    public async Task SyncGraph_ExistingArticleWithNullOwnedReferenceAndNoForeignKey_DeletesOwnedReference()
    {
        var databaseName = CreateDatabaseName();
        SeedArticle(databaseName);

        using var context = CreateContext(databaseName);
        var source = new Articulo { ArticuloId = 1, StockId = 0, Stock = null! };

        var result = await new GraphProcessor(context).SyncGraphAsync(source, ConfigureArticleGraph());

        Assert.IsNull(result.Stock);
        Assert.AreEqual(EntityState.Deleted, context.ChangeTracker.Entries<Stock>().Single().State);
    }

    [TestMethod]
    public async Task SyncGraph_ExistingArticleWithUnloadedOwnedReference_UpdatesRecoveredMatchingIdentity()
    {
        var databaseName = CreateDatabaseName();
        SeedArticle(databaseName);

        using var context = CreateContext(databaseName);
        var article = context.Articulos.Include(value => value.Stock).Single(value => value.ArticuloId == 1);
        var previousStock = article.Stock;
        article.Stock = null!;
        article.StockId = previousStock.StockId;
        context.Entry(article).Reference(value => value.Stock).IsLoaded = true;
        var source = new Articulo
        {
            ArticuloId = 1,
            StockId = previousStock.StockId,
            Stock = new Stock { StockId = previousStock.StockId, Cantidad = 42 }
        };

        var result = await new GraphProcessor(context).SyncGraphAsync(source, ConfigureArticleGraph());

        Assert.AreSame(previousStock, result.Stock);
        Assert.AreEqual(42, result.Stock.Cantidad);
        Assert.AreEqual(EntityState.Modified, context.Entry(previousStock).State);
        Assert.AreEqual(1, context.ChangeTracker.Entries<Stock>().Count());
    }

    [TestMethod]
    public async Task SyncGraph_ExistingArticleWithUnloadedOwnedReferenceAndDifferentIdentity_Throws()
    {
        var databaseName = CreateDatabaseName();
        SeedArticle(databaseName);

        using var context = CreateContext(databaseName);
        var article = context.Articulos.Include(value => value.Stock).Single(value => value.ArticuloId == 1);
        var previousStock = article.Stock;
        article.Stock = null!;
        article.StockId = previousStock.StockId;
        context.Entry(article).Reference(value => value.Stock).IsLoaded = true;
        var source = new Articulo
        {
            ArticuloId = 1,
            StockId = 99,
            Stock = new Stock { StockId = 99, Cantidad = 42 }
        };

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await new GraphProcessor(context).SyncGraphAsync(source, ConfigureArticleGraph()));

        Assert.Contains("cannot change identity", exception.Message);
        Assert.AreEqual(10, previousStock.Cantidad);
        Assert.AreEqual(EntityState.Unchanged, context.Entry(previousStock).State);
        Assert.AreEqual(EntityState.Detached, context.Entry(source.Stock).State);
        Assert.AreEqual(1, context.ChangeTracker.Entries<Stock>().Count());
    }

    [TestMethod]
    public async Task SyncGraph_ExistingArticleWithDifferentOwnedReferenceIdentity_Throws()
    {
        var databaseName = CreateDatabaseName();
        SeedArticle(databaseName);

        using var context = CreateContext(databaseName);
        var source = new Articulo
        {
            ArticuloId = 1,
            Stock = new Stock { StockId = 99, Cantidad = 50 }
        };

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await new GraphProcessor(context).SyncGraphAsync(source, ConfigureArticleGraph()));

        Assert.Contains("cannot change identity", exception.Message);
        Assert.AreEqual(EntityState.Unchanged, context.ChangeTracker.Entries<Stock>().Single(entry => entry.Entity.StockId == 8).State);
        Assert.AreEqual(50, source.Stock.Cantidad);
    }

    [TestMethod]
    public async Task SyncGraph_NonexistentArticleWithSpecifiedKey_AddsNewGraph()
    {
        using var context = CreateContext();
        var source = new Articulo
        {
            ArticuloId = 501,
            Referencia = "REF-501",
            Descripcion = "Nuevo con clave explícita",
            Stock = new Stock { StockId = 501, Cantidad = 4 },
            StockId = 501,
            Precios = [new Precio { PrecioId = 501, Valor = 12m }]
        };

        var result = await new GraphProcessor(context).SyncGraphAsync(source, ConfigureArticleGraph());

        Assert.AreSame(source, result);
        Assert.AreEqual(EntityState.Added, context.Entry(source).State);
        Assert.AreEqual(EntityState.Added, context.Entry(source.Stock).State);
        Assert.AreEqual(EntityState.Added, context.Entry(source.Precios[0]).State);
    }

    [TestMethod]
    public async Task SyncGraph_NullOwnedListItem_ThrowsBeforeTrackingGraph()
    {
        using var context = CreateContext();
        var article = new Articulo { Precios = [null!] };

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await new GraphProcessor(context).SyncGraphAsync(article, ConfigureArticleGraph()));

        Assert.Contains("Precios", exception.Message);
        Assert.AreEqual(0, context.ChangeTracker.Entries().Count());
    }

    [TestMethod]
    public async Task SyncGraph_DuplicateOwnedListKey_ThrowsBeforeTrackingGraph()
    {
        using var context = CreateContext();
        var article = new Articulo
        {
            Precios =
            [
                new Precio { PrecioId = 8, Valor = 10m },
                new Precio { PrecioId = 8, Valor = 15m }
            ]
        };

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await new GraphProcessor(context).SyncGraphAsync(article, ConfigureArticleGraph()));

        Assert.Contains("duplicate primary key", exception.Message);
        Assert.AreEqual(0, context.ChangeTracker.Entries().Count());
    }

    [TestMethod]
    public async Task SyncGraph_ConflictingForeignKeyAndNavigation_ThrowsBeforeTrackingGraph()
    {
        using var context = CreateContext();
        var article = new Articulo
        {
            SeccionId = 12,
            Seccion = new Seccion { SeccionId = 42, Descripcion = "Electrónica", Abreviatura = "ELEC" }
        };

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await new GraphProcessor(context).SyncGraphAsync(article, ConfigureArticleGraph()));

        Assert.Contains("SeccionId", exception.Message);
        Assert.AreEqual(0, context.ChangeTracker.Entries().Count());
    }

    [TestMethod]
    public async Task SyncGraph_AssociatedEntityWithDefaultKey_ThrowsWithoutAddingGraph()
    {
        using var context = CreateContext();
        var article = new Articulo
        {
            Seccion = new Seccion { Descripcion = "Electrónica", Abreviatura = "ELEC" }
        };

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await new GraphProcessor(context).SyncGraphAsync(article, ConfigureArticleGraph()));

        Assert.Contains("complete, non-default primary key", exception.Message);
        Assert.AreEqual(0, context.ChangeTracker.Entries().Count());
    }

    [TestMethod]
    public async Task SyncGraph_DisconnectedAssociatedReferenceWithExistingKey_IsAttachedUnchanged()
    {
        var databaseName = CreateDatabaseName();
        SeedArticle(databaseName);

        using var context = CreateContext(databaseName);
        var detachedSection = new Seccion
        {
            SeccionId = 42,
            Descripcion = "Instancia desconectada",
            Abreviatura = "DESC"
        };
        var article = new Articulo { Seccion = detachedSection };

        await new GraphProcessor(context).SyncGraphAsync(article, ConfigureArticleGraph());

        Assert.AreSame(detachedSection, article.Seccion);
        Assert.AreEqual(EntityState.Unchanged, context.Entry(detachedSection).State);
        Assert.AreEqual(EntityState.Added, context.Entry(article).State);
        Assert.AreEqual(42, article.SeccionId);
    }

    [TestMethod]
    public async Task SyncGraph_AssociatedList_DoesNotMarkAssociatedEntitiesForDeletion()
    {
        var databaseName = CreateDatabaseName();
        SeedArticle(databaseName);

        using var context = CreateContext(databaseName);
        var trackedArticle = context.Articulos.Single(article => article.ArticuloId == 1);
        GraphConfig.For<Seccion>().AssociatedList(section => section.Articulos);
        var source = new Seccion
        {
            SeccionId = 42,
            Descripcion = "Electrónica actualizada",
            Abreviatura = "ELEC",
            Articulos = [new Articulo { ArticuloId = 1, SeccionId = 42 }]
        };

        var result = await new GraphProcessor(context).SyncGraphAsync(source);

        var article = context.ChangeTracker.Entries<Articulo>().Single();
        Assert.AreEqual("Electrónica actualizada", result.Descripcion);
        Assert.AreSame(trackedArticle, article.Entity);
        Assert.AreEqual(EntityState.Unchanged, article.State);
        Assert.AreEqual("REF-ORIGINAL", article.Entity.Referencia);
        Assert.AreEqual(1, context.Articulos.Count());
    }

    [TestMethod]
    public async Task SyncGraph_NullPrincipalKeyWithPopulatedForeignKey_RepairsPrincipalBeforeAttach()
    {
        using var context = CreateContext();
        var section = new Seccion { Descripcion = "Electrónica", Abreviatura = "ELEC" };
        var article = new Articulo
        {
            SeccionId = 42,
            Seccion = section,
            Stock = new Stock { StockId = 42, Cantidad = 5 },
            StockId = 42
        };

        await new GraphProcessor(context).SyncGraphAsync(article, ConfigureArticleGraph());

        Assert.AreEqual(42, section.SeccionId);
        Assert.AreEqual(42, article.SeccionId);
        Assert.AreEqual(EntityState.Unchanged, context.Entry(section).State);
        Assert.AreEqual(EntityState.Added, context.Entry(article).State);
    }

    [TestMethod]
    public async Task SyncGraph_ChildForeignKeyRepairsDefaultRootKeyAndFindsPersistedEntity()
    {
        var databaseName = CreateDatabaseName();
        SeedArticle(databaseName);

        using var context = CreateContext(databaseName);
        var source = new Articulo
        {
            SeccionId = 42,
            StockId = 8,
            Precios = [new Precio { PrecioId = 11, ArticuloId = 1, Valor = 55m }]
        };

        var result = await new GraphProcessor(context).SyncGraphAsync(source, ConfigureArticleGraph());

        Assert.AreNotSame(source, result);
        Assert.AreEqual(1, source.ArticuloId);
        Assert.AreEqual(1, result.ArticuloId);
        Assert.AreEqual(55m, result.Precios.Single(price => price.PrecioId == 11).Valor);
    }

    [TestMethod]
    public async Task SyncGraph_DuplicateCompositeOwnedListKey_ThrowsBeforeTrackingGraph()
    {
        using var context = CreateContext();
        var article = new Articulo
        {
            ArticuloId = 1,
            Idiomas =
            [
                new IdiomaArticulo { ArticuloId = 1, IdiomaId = 17, Descripcion = "Primera" },
                new IdiomaArticulo { ArticuloId = 1, IdiomaId = 17, Descripcion = "Duplicada" }
            ]
        };

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await new GraphProcessor(context).SyncGraphAsync(article, ConfigureArticleGraph()));

        Assert.Contains("duplicate primary key", exception.Message);
        Assert.AreEqual(0, context.ChangeTracker.Entries().Count());
    }

    [TestMethod]
    public async Task SyncGraph_ExistingArticleWithMissingOwnedReference_AddsReference()
    {
        var databaseName = CreateDatabaseName();
        using (var seed = CreateContext(databaseName))
        {
            seed.Articulos.Add(new Articulo
            {
                ArticuloId = 2,
                StockId = 0,
                Stock = null!,
                Referencia = "REF-NO-STOCK",
                Descripcion = "Sin stock",
                MetaData = new MetaData { MetaStr = "Meta", MetaInt = 1 }
            });
            seed.SaveChanges();
        }

        using var context = CreateContext(databaseName);
        var stock = new Stock { StockId = 200, Cantidad = 17 };
        var source = new Articulo { ArticuloId = 2, Stock = stock };

        var result = await new GraphProcessor(context).SyncGraphAsync(source, ConfigureArticleGraph());

        Assert.AreSame(stock, result.Stock);
        Assert.AreEqual(200, result.StockId);
        Assert.AreEqual(17, result.Stock.Cantidad);
        Assert.AreEqual(EntityState.Added, context.Entry(stock).State);
    }

    [TestMethod]
    public async Task SyncGraph_ExplicitConfigurationOverridesStaticRegistration()
    {
        var databaseName = CreateDatabaseName();
        SeedArticle(databaseName);
        GraphConfig.For<Articulo>();

        using var context = CreateContext(databaseName);
        var source = new Articulo
        {
            ArticuloId = 1,
            SeccionId = 42,
            StockId = 8,
            Referencia = "REF-ORIGINAL",
            Descripcion = "Artículo original",
            Stock = new Stock { StockId = 8, Cantidad = 10 },
            MetaData = new MetaData { MetaStr = "Meta original", MetaInt = 1 },
            Precios = [],
            Idiomas = [new IdiomaArticulo { ArticuloId = 1, IdiomaId = 17, Descripcion = "Descripción original" }]
        };

        var result = await new GraphProcessor(context).SyncGraphAsync(source, ConfigureArticleGraph());

        Assert.AreEqual(0, result.Precios.Count);
        Assert.AreEqual(2, context.ChangeTracker.Entries<Precio>().Count(entry => entry.State == EntityState.Deleted));
    }
    [TestMethod]
    public async Task SyncGraph_ReconcilesHashSetAndReadOnlyICollectionOwnedLists()
    {
        using var context = CreateContext();
        var existing = new CollectionSyncEntity
        {
            CollectionSyncEntityId = 1,
            HashItems = [
                new HashCollectionItem { HashCollectionItemId = 11, Value = "original" },
                new HashCollectionItem { HashCollectionItemId = 12, Value = "removed" }
            ],
            ReadOnlyItems = {
                new ReadOnlyCollectionItem { ReadOnlyCollectionItemId = 21, Value = "keep" },
                new ReadOnlyCollectionItem { ReadOnlyCollectionItemId = 22, Value = "remove" }
            }
        };
        context.CollectionSyncEntities.Add(existing);
        context.SaveChanges();
        var readOnlyCollection = existing.ReadOnlyItems;

        var source = new CollectionSyncEntity
        {
            CollectionSyncEntityId = 1,
            HashItems = [
                new HashCollectionItem { HashCollectionItemId = 11, Value = "updated" },
                new HashCollectionItem { HashCollectionItemId = 13, Value = "added" }
            ],
            ReadOnlyItems = {
                new ReadOnlyCollectionItem { ReadOnlyCollectionItemId = 21, Value = "updated" },
                new ReadOnlyCollectionItem { ReadOnlyCollectionItemId = 23, Value = "added" }
            }
        };
        var configure = (EntityGraphConfig<CollectionSyncEntity> config) => config
            .OwnedList(entity => entity.HashItems)
            .OwnedList(entity => entity.ReadOnlyItems);

        var result = await new GraphProcessor(context).SyncGraphAsync(source, configure);

        Assert.AreSame(existing, result);
        Assert.IsInstanceOfType<HashSet<HashCollectionItem>>(result.HashItems);
        Assert.AreEqual(2, result.HashItems.Count);
        Assert.AreEqual("updated", result.HashItems.Single(item => item.HashCollectionItemId == 11).Value);
        Assert.AreEqual("added", result.HashItems.Single(item => item.HashCollectionItemId == 13).Value);
        Assert.AreSame(readOnlyCollection, result.ReadOnlyItems);
        Assert.AreEqual(2, result.ReadOnlyItems.Count);
        Assert.AreEqual("updated", result.ReadOnlyItems.Single(item => item.ReadOnlyCollectionItemId == 21).Value);
        Assert.AreEqual("added", result.ReadOnlyItems.Single(item => item.ReadOnlyCollectionItemId == 23).Value);
        Assert.AreEqual(EntityState.Deleted, context.ChangeTracker.Entries<HashCollectionItem>()
            .Single(entry => entry.Entity.HashCollectionItemId == 12).State);
        Assert.AreEqual(EntityState.Deleted, context.ChangeTracker.Entries<ReadOnlyCollectionItem>()
            .Single(entry => entry.Entity.ReadOnlyCollectionItemId == 22).State);
    }

    [TestMethod]
    public async Task SyncGraph_NormalizeReplacesAssociatedEntityInsideHashSet()
    {
        using var context = CreateContext();
        var trackedItem = new HashCollectionItem { HashCollectionItemId = 41, Value = "tracked" };
        context.Attach(trackedItem);
        var disconnectedItem = new HashCollectionItem { HashCollectionItemId = 41, Value = "disconnected" };
        var source = new CollectionSyncEntity { HashItems = [disconnectedItem] };
        var configure = (EntityGraphConfig<CollectionSyncEntity> config) => config
            .AssociatedList(entity => entity.HashItems);

        var result = await new GraphProcessor(context).SyncGraphAsync(source, configure);

        Assert.AreSame(source, result);
        Assert.AreEqual(1, result.HashItems.Count);
        Assert.AreSame(trackedItem, result.HashItems.Single());
    }

    [TestMethod]
    public async Task SyncGraph_CyclicOwnedReferencesAreProcessedOncePerActivePath()
    {
        var databaseName = CreateDatabaseName();
        using (var seed = CreateContext(databaseName))
        {
            var first = new CycleSyncNode { CycleSyncNodeId = 1, Name = "First original", NextId = 2 };
            var second = new CycleSyncNode { CycleSyncNodeId = 2, Name = "Second original", NextId = 1 };
            first.Next = second;
            second.Next = first;
            seed.CycleSyncNodes.Add(first);
            seed.SaveChanges();
        }

        using var context = CreateContext(databaseName);
        var sourceFirst = new CycleSyncNode { CycleSyncNodeId = 1, Name = "First updated", NextId = 2 };
        var sourceSecond = new CycleSyncNode { CycleSyncNodeId = 2, Name = "Second updated", NextId = 1 };
        sourceFirst.Next = sourceSecond;
        sourceSecond.Next = sourceFirst;
        var configure = (EntityGraphConfig<CycleSyncNode> config) => config
            .Owned(node => node.Next, next => next.Owned(node => node.Next));

        var result = await new GraphProcessor(context).SyncGraphAsync(sourceFirst, configure);

        Assert.AreEqual("First updated", result.Name);
        Assert.AreSame(result, result.Next!.Next);
        Assert.AreEqual("Second updated", result.Next.Name);
        Assert.AreEqual(EntityState.Modified, context.Entry(result).State);
        Assert.AreEqual(EntityState.Modified, context.Entry(result.Next).State);
    }

    [TestMethod]
    public async Task SyncGraph_CyclicGraphWithDefaultKeysIsAddedOncePerReference()
    {
        using var context = CreateContext();
        var first = new CycleSyncNode { Name = "First" };
        var second = new CycleSyncNode { Name = "Second" };
        first.Next = second;
        second.Next = first;
        var configure = (EntityGraphConfig<CycleSyncNode> config) => config
            .Owned(node => node.Next, next => next.Owned(node => node.Next));

        var result = await new GraphProcessor(context).SyncGraphAsync(first, configure);

        Assert.AreSame(first, result);
        Assert.AreSame(first, result.Next!.Next);
        Assert.AreEqual(2, context.ChangeTracker.Entries<CycleSyncNode>().Count());
        Assert.IsTrue(context.ChangeTracker.Entries<CycleSyncNode>()
            .All(entry => entry.State == EntityState.Added));
    }

    [TestMethod]
    public async Task SyncGraph_WithoutGraphConfiguration_UpdatesMappedScalars()
    {
        using var context = CreateContext();
        var tracked = new TipoIdioma { TipoIdiomaId = 3, Descripcion = "Original" };
        context.TiposIdiomas.Add(tracked);
        context.SaveChanges();

        var source = new TipoIdioma { TipoIdiomaId = 3, Descripcion = "Actualizado" };
        var result = await new GraphProcessor(context).SyncGraphAsync(source);

        Assert.AreSame(tracked, result);
        Assert.AreEqual(3, result.TipoIdiomaId);
        Assert.AreEqual("Actualizado", result.Descripcion);
        Assert.AreEqual(EntityState.Modified, context.Entry(result).State);
    }
    [TestMethod]
    public async Task SyncGraph_UsesEfMetadataForConfiguredScalarAndOwnedCollectionSync()
    {
        using var context = CreateContext();
        var existing = new ScalarSyncEntity
        {
            ScalarSyncEntityId = 7,
            Payload = [1],
            NotMappedValue = "target-only",
            ComputedValue = 5,
            Children = [
                new ScalarSyncChild { ScalarSyncChildId = 11, Value = "original" },
                new ScalarSyncChild { ScalarSyncChildId = 12, Value = "removed" }
            ]
        };
        context.ScalarSyncEntities.Add(existing);
        context.SaveChanges();

        var source = new ScalarSyncEntity
        {
            ScalarSyncEntityId = 7,
            Payload = [2],
            NotMappedValue = "source-only",
            ComputedValue = 99,
            Children = [
                new ScalarSyncChild { ScalarSyncChildId = 11, Value = "updated" },
                new ScalarSyncChild { ScalarSyncChildId = 13, Value = "added" }
            ]
        };
        var configure = (EntityGraphConfig<ScalarSyncEntity> config) => config
            .OwnedList(entity => entity.Children);

        var result = await new GraphProcessor(context).SyncGraphAsync(source, configure);

        Assert.AreSame(existing, result);
        CollectionAssert.AreEqual(new byte[] { 2 }, result.Payload);
        Assert.AreEqual("target-only", result.NotMappedValue);
        Assert.AreEqual(5, result.ComputedValue);
        Assert.AreEqual(2, result.Children.Count);
        Assert.AreEqual("updated", result.Children.Single(child => child.ScalarSyncChildId == 11).Value);
        Assert.AreEqual("added", result.Children.Single(child => child.ScalarSyncChildId == 13).Value);
        Assert.AreEqual(EntityState.Deleted, context.Entry(context.ChangeTracker.Entries<ScalarSyncChild>()
            .Single(entry => entry.Entity.ScalarSyncChildId == 12).Entity).State);
    }

    [TestMethod]
    public async Task SyncGraph_WithoutGraphConfiguration_CopiesOnlyMappedModifiableProperties()
    {
        using var context = CreateContext();
        var existing = new ScalarSyncEntity
        {
            ScalarSyncEntityId = 8,
            Payload = [1],
            NotMappedValue = "target-only",
            ComputedValue = 5,
            Children = [new ScalarSyncChild { ScalarSyncChildId = 21, Value = "preserved" }]
        };
        context.ScalarSyncEntities.Add(existing);
        context.SaveChanges();
        var existingCollection = existing.Children;

        var source = new ScalarSyncEntity
        {
            ScalarSyncEntityId = 8,
            Payload = [2],
            NotMappedValue = "source-only",
            ComputedValue = 99,
            Children = [new ScalarSyncChild { ScalarSyncChildId = 22, Value = "not-synced" }]
        };

        var result = await new GraphProcessor(context).SyncGraphAsync(source);

        Assert.AreSame(existing, result);
        CollectionAssert.AreEqual(new byte[] { 2 }, result.Payload);
        Assert.AreEqual("target-only", result.NotMappedValue);
        Assert.AreEqual(5, result.ComputedValue);
        Assert.AreSame(existingCollection, result.Children);
        Assert.AreEqual(21, result.Children.Single().ScalarSyncChildId);
    }

    [TestMethod]
    public async Task SyncGraph_ReconcilesOwnedListAndRootUsingShadowKeys()
    {
        using var context = CreateContext();
        var existing = new ShadowKeySyncEntity
        {
            Name = "Original",
            Items = [
                new ShadowKeySyncItem { Value = "to update" },
                new ShadowKeySyncItem { Value = "to remove" }
            ]
        };
        context.Entry(existing).Property("ShadowKey").CurrentValue = 1;
        context.Entry(existing.Items.ToList()[0]).Property("ShadowItemKey").CurrentValue = 11;
        context.Entry(existing.Items.ToList()[1]).Property("ShadowItemKey").CurrentValue = 12;
        context.ShadowKeySyncEntities.Add(existing);
        context.SaveChanges();

        var source = new ShadowKeySyncEntity
        {
            Name = "Updated",
            Items = [
                new ShadowKeySyncItem { Value = "updated" },
                new ShadowKeySyncItem { Value = "added" }
            ]
        };
        context.Entry(source).Property("ShadowKey").CurrentValue = 1;
        context.Entry(source.Items.ToList()[0]).Property("ShadowItemKey").CurrentValue = 11;
        context.Entry(source.Items.ToList()[1]).Property("ShadowItemKey").CurrentValue = 13;
        var configure = (EntityGraphConfig<ShadowKeySyncEntity> config) => config
            .OwnedList(entity => entity.Items);

        var result = await new GraphProcessor(context).SyncGraphAsync(source, configure);
        context.ChangeTracker.DetectChanges();

        Assert.AreSame(existing, result);
        Assert.AreEqual("Updated", result.Name);
        Assert.AreEqual(2, result.Items.Count);
        Assert.AreEqual("updated", result.Items.Single(item =>
            context.Entry(item).Property<int>("ShadowItemKey").CurrentValue == 11).Value);
        var addedItem = result.Items.Single(item =>
            context.Entry(item).Property<int>("ShadowItemKey").CurrentValue == 13);
        Assert.AreEqual("added", addedItem.Value);
        Assert.AreEqual(EntityState.Added, context.Entry(addedItem).State);
        Assert.AreEqual(EntityState.Deleted, context.ChangeTracker.Entries<ShadowKeySyncItem>()
            .Single(entry => entry.Property<int>("ShadowItemKey").CurrentValue == 12).State);

        await context.SaveChangesAsync();
        Assert.AreEqual(2, await context.ShadowKeySyncItems.CountAsync());
    }

    [TestMethod]
    public async Task DeleteGraph_DisconnectedKeyNotFound_DoesNothing()
    {
        using var context = CreateContext();

        await new GraphProcessor(context).DeleteGraphAsync(new Articulo { ArticuloId = 900 }, ConfigureArticleGraph());

        Assert.AreEqual(0, context.ChangeTracker.Entries().Count());
        Assert.AreEqual(0, context.Articulos.Count());
    }
    [TestMethod]
    public async Task SyncGraph_NullSource_ThrowsArgumentNullException()
    {
        using var context = CreateContext();

        var exception = await Assert.ThrowsExactlyAsync<ArgumentNullException>(
            async () => await new GraphProcessor(context).SyncGraphAsync<Articulo>(null!, ConfigureArticleGraph()));

        Assert.AreEqual("source", exception.ParamName);
        Assert.AreEqual(0, context.ChangeTracker.Entries().Count());
    }

    [TestMethod]
    public async Task DeleteGraph_TrackedArticle_DeletesOwnedEntitiesButNotAssociatedEntities()
    {
        using var context = CreateContext();
        var section = new Seccion
        {
            SeccionId = 3,
            Descripcion = "Electrónica",
            Abreviatura = "ELEC"
        };
        var article = new Articulo
        {
            ArticuloId = 5,
            SeccionId = 3,
            Seccion = section,
            StockId = 8,
            Stock = new Stock { StockId = 8, Cantidad = 12 },
            Precios = [new Precio { PrecioId = 9, ArticuloId = 5, Valor = 19.99m }]
        };
        context.Attach(article);

        await new GraphProcessor(context).DeleteGraphAsync(article, ConfigureArticleGraph());

        Assert.AreEqual(EntityState.Deleted, context.Entry(article).State);
        Assert.AreEqual(EntityState.Deleted, context.Entry(article.Stock).State);
        Assert.AreEqual(EntityState.Deleted, context.Entry(article.Precios[0]).State);
        Assert.AreEqual(EntityState.Unchanged, context.Entry(section).State);
    }

    [TestMethod]
    public async Task DeleteGraph_DisconnectedArticle_DeletesPersistedOwnedEntitiesAndPreservesAssociations()
    {
        var databaseName = CreateDatabaseName();
        SeedArticle(databaseName);

        using (var context = CreateContext(databaseName))
        {
            context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
            await new GraphProcessor(context).DeleteGraphAsync(new Articulo { ArticuloId = 1 }, ConfigureArticleGraph());
            Assert.AreEqual(EntityState.Deleted, context.ChangeTracker.Entries<Articulo>().Single().State);
            Assert.AreEqual(EntityState.Deleted, context.ChangeTracker.Entries<Stock>().Single().State);
            Assert.AreEqual(2, context.ChangeTracker.Entries<Precio>().Count(entry => entry.State == EntityState.Deleted));
            Assert.AreEqual(EntityState.Deleted, context.ChangeTracker.Entries<IdiomaArticulo>().Single().State);
            Assert.AreEqual(0, context.ChangeTracker.Entries<Seccion>().Count());
            Assert.AreEqual(0, context.ChangeTracker.Entries<Idioma>().Count());
            context.SaveChanges();
        }

        using var verification = CreateContext(databaseName);
        Assert.AreEqual(0, verification.Articulos.Count());
        Assert.AreEqual(0, verification.Stocks.Count());
        Assert.AreEqual(0, verification.Precios.Count());
        Assert.AreEqual(0, verification.IdiomaArticulos.Count());
        Assert.AreEqual(1, verification.Secciones.Count());
        Assert.AreEqual(1, verification.Idiomas.Count());
    }

    [TestMethod]
    public async Task DeleteGraph_UntrackedEntityWithoutKey_ThrowsWithoutTrackingGraph()
    {
        using var context = CreateContext();
        var article = new Articulo();

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await new GraphProcessor(context).DeleteGraphAsync(article, ConfigureArticleGraph()));

        Assert.Contains("without a complete, non-default primary key", exception.Message);
        Assert.AreEqual(0, context.ChangeTracker.Entries().Count());
    }

    [TestMethod]
    public async Task DeleteGraph_NullEntity_DoesNothing()
    {
        using var context = CreateContext();

        await new GraphProcessor(context).DeleteGraphAsync<Articulo>(null, ConfigureArticleGraph());

        Assert.AreEqual(0, context.ChangeTracker.Entries().Count());
    }

    [TestMethod]
    public void Normalize_AssociationWithTrackedIdentity_ReusesTrackedInstance()
    {
        using var context = CreateContext();
        var trackedLanguage = new Idioma { IdiomaId = 55, Descripcion = "Español", TipoIdiomaId = 3 };
        context.Attach(trackedLanguage);
        GraphConfig.For<Articulo>()
            .OwnedList(article => article.Idiomas, item => item.Associated(languageArticle => languageArticle.Idioma));

        var disconnectedLink = new IdiomaArticulo
        {
            IdiomaId = 55,
            Idioma = new Idioma { IdiomaId = 55, Descripcion = "Otra instancia", TipoIdiomaId = 3 },
            Descripcion = "Descripción"
        };
        var article = new Articulo { Idiomas = [disconnectedLink] };

        new GraphProcessor(context).normalize(article);

        Assert.AreSame(trackedLanguage, disconnectedLink.Idioma);
        Assert.AreEqual(55, disconnectedLink.Idioma.IdiomaId);
        Assert.AreEqual(EntityState.Unchanged, context.Entry(trackedLanguage).State);
    }

    private static Func<EntityGraphConfig<Articulo>, EntityGraphConfig<Articulo>> ConfigureArticleGraph() => config => config
        .Owned(article => article.Stock)
        .Owned(article => article.MetaData)
        .OwnedList(article => article.Precios)
        .OwnedList(article => article.Idiomas, item => item.Associated(languageArticle => languageArticle.Idioma))
        .Associated(article => article.Seccion);

    private static string CreateDatabaseName() => $"GraphProcessorTests-{Guid.NewGuid():N}";

    private static GraphProcessorTestDbContext CreateContext(string? databaseName = null)
    {
        var options = new DbContextOptionsBuilder<GraphProcessorTestDbContext>()
            .UseInMemoryDatabase(databaseName ?? CreateDatabaseName())
            .Options;
        return new GraphProcessorTestDbContext(options);
    }

    private static void SeedArticle(string databaseName)
    {
        using var context = CreateContext(databaseName);
        var languageType = new TipoIdioma { TipoIdiomaId = 3, Descripcion = "Europa" };
        var language = new Idioma
        {
            IdiomaId = 17,
            Descripcion = "Español",
            TipoIdiomaId = 3,
            TipoIdioma = languageType
        };
        var article = new Articulo
        {
            ArticuloId = 1,
            SeccionId = 42,
            Seccion = new Seccion
            {
                SeccionId = 42,
                Descripcion = "Electrónica",
                Abreviatura = "ELEC"
            },
            StockId = 8,
            Stock = new Stock { StockId = 8, Cantidad = 10 },
            Referencia = "REF-ORIGINAL",
            Descripcion = "Artículo original",
            MetaData = new MetaData { MetaStr = "Meta original", MetaInt = 1 },
            Precios =
            [
                new Precio { PrecioId = 11, ArticuloId = 1, Valor = 10m },
                new Precio { PrecioId = 12, ArticuloId = 1, Valor = 20m }
            ],
            Idiomas =
            [
                new IdiomaArticulo
                {
                    ArticuloId = 1,
                    IdiomaId = 17,
                    Idioma = language,
                    Descripcion = "Descripción original"
                }
            ]
        };

        context.Articulos.Add(article);
        context.SaveChanges();
    }
}

internal sealed class GraphProcessorTestDbContext(DbContextOptions<GraphProcessorTestDbContext> options) : DbContext(options)
{
    public DbSet<Articulo> Articulos => Set<Articulo>();
    public DbSet<IdiomaArticulo> IdiomaArticulos => Set<IdiomaArticulo>();
    public DbSet<Idioma> Idiomas => Set<Idioma>();
    public DbSet<Seccion> Secciones => Set<Seccion>();
    public DbSet<Precio> Precios => Set<Precio>();
    public DbSet<Stock> Stocks => Set<Stock>();
    public DbSet<Temporada> Temporadas => Set<Temporada>();
    public DbSet<TipoIdioma> TiposIdiomas => Set<TipoIdioma>();
    public DbSet<ScalarSyncEntity> ScalarSyncEntities => Set<ScalarSyncEntity>();
    public DbSet<ScalarSyncChild> ScalarSyncChildren => Set<ScalarSyncChild>();
    public DbSet<ShadowKeySyncEntity> ShadowKeySyncEntities => Set<ShadowKeySyncEntity>();
    public DbSet<ShadowKeySyncItem> ShadowKeySyncItems => Set<ShadowKeySyncItem>();
    public DbSet<AlternateKeyDependent> AlternateKeyDependents => Set<AlternateKeyDependent>();
    public DbSet<AlternateKeyPrincipal> AlternateKeyPrincipals => Set<AlternateKeyPrincipal>();
    public DbSet<CollectionSyncEntity> CollectionSyncEntities => Set<CollectionSyncEntity>();
    public DbSet<HashCollectionItem> HashCollectionItems => Set<HashCollectionItem>();
    public DbSet<ReadOnlyCollectionItem> ReadOnlyCollectionItems => Set<ReadOnlyCollectionItem>();
    public DbSet<CycleSyncNode> CycleSyncNodes => Set<CycleSyncNode>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Articulo>(builder =>
        {
            builder.HasKey(article => article.ArticuloId);
            builder.Property(article => article.Referencia).IsRequired().HasMaxLength(50);
            builder.HasOne(article => article.Seccion).WithMany(section => section.Articulos).HasForeignKey(article => article.SeccionId);
            builder.HasMany(article => article.Idiomas).WithOne(link => link.Articulo).HasForeignKey(link => link.ArticuloId);
            builder.OwnsOne(article => article.MetaData, metadata =>
            {
                metadata.ToJson();
                metadata.Property(value => value.MetaStr).HasMaxLength(100);
            });
            builder.HasMany(article => article.Precios).WithOne(price => price.Articulo).HasForeignKey(price => price.ArticuloId);
            builder.HasOne(article => article.Stock).WithOne().HasForeignKey<Articulo>(article => article.StockId);
        });

        modelBuilder.Entity<IdiomaArticulo>(builder =>
        {
            builder.HasKey(link => new { link.ArticuloId, link.IdiomaId });
            builder.Property(link => link.Descripcion).IsRequired().HasMaxLength(100);
            builder.HasOne(link => link.Idioma).WithMany().HasForeignKey(link => link.IdiomaId);
        });

        modelBuilder.Entity<Idioma>(builder =>
        {
            builder.HasKey(language => language.IdiomaId);
            builder.Property(language => language.Descripcion).IsRequired().HasMaxLength(50);
            builder.HasOne(language => language.TipoIdioma).WithMany().HasForeignKey(language => language.TipoIdiomaId);
        });

        modelBuilder.Entity<TipoIdioma>().HasKey(languageType => languageType.TipoIdiomaId);
        modelBuilder.Entity<Seccion>().HasKey(section => section.SeccionId);
        modelBuilder.Entity<Stock>().HasKey(stock => stock.StockId);
        modelBuilder.Entity<Precio>(builder =>
        {
            builder.HasKey(price => price.PrecioId);
            builder.Property(price => price.Valor).HasColumnType("decimal(18,2)");
            builder.HasOne(price => price.Temporada).WithMany(season => season.Precios).HasForeignKey(price => price.TemporadaId);
        });
        modelBuilder.Entity<Temporada>().HasKey(season => season.TemporadaId);
        modelBuilder.Entity<ScalarSyncEntity>(builder =>
        {
            builder.HasKey(entity => entity.ScalarSyncEntityId);
            builder.Property(entity => entity.ComputedValue)
                .ValueGeneratedOnAddOrUpdate()
                .Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Ignore);
            builder.HasMany(entity => entity.Children)
                .WithOne()
                .HasForeignKey(child => child.ScalarSyncEntityId);
        });
        modelBuilder.Entity<ScalarSyncChild>().HasKey(child => child.ScalarSyncChildId);
        modelBuilder.Entity<ShadowKeySyncEntity>(builder =>
        {
            builder.Property<int>("ShadowKey");
            builder.HasKey("ShadowKey");
            builder.HasMany(entity => entity.Items)
                .WithOne()
                .HasForeignKey("OwnerShadowKey");
        });
        modelBuilder.Entity<ShadowKeySyncItem>(builder =>
        {
            builder.Property<int>("ShadowItemKey");
            builder.HasKey("ShadowItemKey");
        });
        modelBuilder.Entity<AlternateKeyPrincipal>(builder =>
        {
            builder.HasKey(entity => entity.AlternateKeyPrincipalId);
            builder.Property<int>("AlternateCode");
            builder.HasAlternateKey("AlternateCode");
        });
        modelBuilder.Entity<AlternateKeyDependent>(builder =>
        {
            builder.HasKey(entity => entity.AlternateKeyDependentId);
            builder.HasOne(entity => entity.Reference)
                .WithMany()
                .HasForeignKey(entity => entity.PrincipalCode)
                .HasPrincipalKey("AlternateCode");
        });
        modelBuilder.Entity<CollectionSyncEntity>(builder =>
        {
            builder.HasKey(entity => entity.CollectionSyncEntityId);
            builder.HasMany(entity => entity.HashItems)
                .WithOne()
                .HasForeignKey(item => item.CollectionSyncEntityId);
            builder.HasMany(entity => entity.ReadOnlyItems)
                .WithOne()
                .HasForeignKey(item => item.CollectionSyncEntityId);
        });
        modelBuilder.Entity<HashCollectionItem>().HasKey(item => item.HashCollectionItemId);
        modelBuilder.Entity<ReadOnlyCollectionItem>().HasKey(item => item.ReadOnlyCollectionItemId);
        modelBuilder.Entity<CycleSyncNode>(builder =>
        {
            builder.HasKey(node => node.CycleSyncNodeId);
            builder.HasOne(node => node.Next)
                .WithMany()
                .HasForeignKey(node => node.NextId);
        });
    }
}

internal sealed class CycleSyncNode
{
    public int CycleSyncNodeId { get; set; }
    public int NextId { get; set; }
    public string Name { get; set; } = string.Empty;
    public CycleSyncNode? Next { get; set; }
}

internal sealed class CollectionSyncEntity
{
    public int CollectionSyncEntityId { get; set; }
    public HashSet<HashCollectionItem> HashItems { get; set; } = [];
    public ICollection<ReadOnlyCollectionItem> ReadOnlyItems { get; } = new List<ReadOnlyCollectionItem>();
}

internal sealed class HashCollectionItem
{
    public int HashCollectionItemId { get; set; }
    public int CollectionSyncEntityId { get; set; }
    public string Value { get; set; } = string.Empty;
}

internal sealed class ReadOnlyCollectionItem
{
    public int ReadOnlyCollectionItemId { get; set; }
    public int CollectionSyncEntityId { get; set; }
    public string Value { get; set; } = string.Empty;
}

internal sealed class AlternateKeyDependent
{
    public int AlternateKeyDependentId { get; set; }
    public int PrincipalCode { get; set; }
    public AlternateKeyPrincipal? Reference { get; set; }
}

internal sealed class AlternateKeyPrincipal
{
    public int AlternateKeyPrincipalId { get; set; }
    public string Name { get; set; } = string.Empty;
}

internal sealed class ShadowKeySyncEntity
{
    public string Name { get; set; } = string.Empty;
    public ICollection<ShadowKeySyncItem> Items { get; set; } = new List<ShadowKeySyncItem>();
}

internal sealed class ShadowKeySyncItem
{
    public string Value { get; set; } = string.Empty;
}

internal sealed class ScalarSyncEntity
{
    public int ScalarSyncEntityId { get; set; }
    public byte[] Payload { get; set; } = [];
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string NotMappedValue { get; set; } = string.Empty;
    public int ComputedValue { get; set; }
    public ICollection<ScalarSyncChild> Children { get; set; } = new List<ScalarSyncChild>();
}

internal sealed class ScalarSyncChild
{
    public int ScalarSyncChildId { get; set; }
    public int ScalarSyncEntityId { get; set; }
    public string Value { get; set; } = string.Empty;
}
