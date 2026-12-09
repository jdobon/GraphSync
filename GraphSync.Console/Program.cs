using GraphSync.Data;
using GraphSync;
using GraphSync.Configuration;
using GraphSync.Data.Models;

using Microsoft.EntityFrameworkCore;

Console.WriteLine("=== Demostración de sincronización de grafos con EF Core ===");
Console.WriteLine("Preparando la base de datos de demostración...");
await Seed();
Console.WriteLine("Base de datos lista. Configurando las navegaciones del grafo.\n");

GraphConfig.For<Articulo>()
    .Owned(a => a.Stock)
    .Owned(a => a.MetaData)
    .OwnedList(a => a.Idiomas, map => map.Associated(ia => ia.Idioma))
    .OwnedList(a => a.Precios)
    .Associated(a => a.Seccion);

using (var context = new AppDbContext())
{
    var graphProcessor = new GraphProcessor(context);

    var idiomaXX = new Idioma
    {
        Descripcion = "Idioma XX",
        TipoIdioma = new TipoIdioma
        {
            Descripcion = "Tipo XX"
        }
    };
    context.Idiomas.Add(idiomaXX);

    PrintChangeTracker(context, "Estado del ChangeTracker antes de guardar el idioma nuevo");
    await context.SaveChangesAsync();
    Console.WriteLine($"Idioma asociado nuevo creado: '{idiomaXX.Descripcion}' (Id: {idiomaXX.IdiomaId}).\n");

    var articuloDesconectado = new Articulo
    {
        ArticuloId = 1,
        //StockId = 1,
        // Obliga a eliminar el stock antiguo y crear un nuevo objeto
        Stock = new Stock
        {
            Cantidad = 99
        },
        MetaData = new MetaData
        {
            MetaStr = "Nueva Meta String",
            MetaInt = 44,
        },
        Precios = [
            new Precio { Valor = 170 },
                new Precio { Valor = 190 },
                ],
        SeccionId = 1,
        Referencia = "REF123",
        Descripcion = "Tablet de 12 pulgadas",
        Idiomas = new List<IdiomaArticulo>
            {
                new IdiomaArticulo { ArticuloId = 1, IdiomaId = 1, Descripcion = "Tablet de 12 pulgadas en español" },
                new IdiomaArticulo { Idioma = idiomaXX, Descripcion = "Tablet de 12 pulgadas en Idioma XX" }
            }
    };

    Console.WriteLine("1. Sincronizando un grafo desconectado para actualizar el artículo existente REF123...");
    var updated = await graphProcessor.SyncGraphAsync(articuloDesconectado);

    PrintChangeTracker(context, "Estado del ChangeTracker antes de guardar la actualización de REF123");
    var updatedCount = await context.SaveChangesAsync();
    PrintArticleSummary(updated);
    Console.WriteLine($"Cambios guardados: {updatedCount} entidad(es).\n");

    var articuloNuevo = new Articulo
    {
        Stock = new Stock
        {
            Cantidad = 50
        },
        MetaData = new MetaData
        {
            MetaStr = "Datos aleatorios de metadadta",
            MetaInt = 323,
        },
        Precios = [
            new Precio { Valor = 100 },
                new Precio { Valor = 150 },
            ],
        SeccionId = 1,
        Referencia = "REF333",
        Descripcion = "Portátil de 15 pulgadas",
        Idiomas = new List<IdiomaArticulo>
            {
                new IdiomaArticulo { Idioma = new Idioma{ IdiomaId = 1, Descripcion = "Español" }, Descripcion = "Portátil de 15 pulgadas en español" },
                new IdiomaArticulo { IdiomaId = 2, Descripcion = "15 inch laptop in English" },
                new IdiomaArticulo { Idioma = idiomaXX, Descripcion = "Portátil de 15 pulgadas en idioma XX" },
            }
    };
    Console.WriteLine("2. Sincronizando un grafo nuevo para insertar el artículo REF333 con sus navegaciones...");
    var nuevo = await graphProcessor.SyncGraphAsync(articuloNuevo);

    PrintChangeTracker(context, "Estado del ChangeTracker antes de guardar REF333");
    var newCount = await context.SaveChangesAsync();
    PrintArticleSummary(nuevo);
    Console.WriteLine($"Cambios guardados: {newCount} entidad(es).\n");

    var articuloNuevo2 = new Articulo
    {
        Stock = new Stock
        {
            Cantidad = 45
        },
        MetaData = new MetaData
        {
            MetaStr = "Datos asalkdñfjasñdf",
            MetaInt = 93,
        },
        Precios = [
            new Precio { Valor = 110 },
                new Precio { Valor = 160 },
            ],
        SeccionId = 1,
        Referencia = "REFYYYY",
        Descripcion = "Portátil de REFYYYY",
        Idiomas = new List<IdiomaArticulo>
            {
                new IdiomaArticulo { Idioma = new Idioma{ IdiomaId = 1 }, Descripcion = "REFYYYY en español" },
                new IdiomaArticulo { IdiomaId = 2, Descripcion = "REFYYYY English" },
                new IdiomaArticulo { Idioma = idiomaXX, Descripcion = "REFYYYY idioma XX" },
            }
    };
    Console.WriteLine("3. Insertando otro artículo (REFYYYY) para demostrar la reconciliación de colecciones propias...");
    var nuevo2 = await graphProcessor.SyncGraphAsync(articuloNuevo2);

    PrintChangeTracker(context, "Estado del ChangeTracker antes de guardar REFYYYY");
    var secondNewCount = await context.SaveChangesAsync();
    PrintArticleSummary(nuevo2);
    Console.WriteLine($"Cambios guardados: {secondNewCount} entidad(es).\n");

    Console.WriteLine("4. Modificando el artículo recién insertado: precio, stock y descripciones de idiomas...");
    nuevo2.Precios[0].Valor = 999;
    nuevo2.Stock.Cantidad = 999;
    nuevo2.Idiomas =
    [
        new IdiomaArticulo { Idioma = new Idioma{ IdiomaId = 1 }, Descripcion = "******* REFYYYY en español" },
        new IdiomaArticulo { IdiomaId = 2, Descripcion = "******* REFYYYY English" },
        new IdiomaArticulo { Idioma = idiomaXX, Descripcion = "*******!! REFYYYY idioma XX" },
    ];
    nuevo2 = await graphProcessor.SyncGraphAsync(nuevo2);

    PrintChangeTracker(context, "Estado del ChangeTracker antes de guardar los cambios reconciliados");
    var reconciledCount = await context.SaveChangesAsync();
    PrintArticleSummary(nuevo2);
    Console.WriteLine($"Cambios guardados tras reconciliar el grafo: {reconciledCount} entidad(es).\n");
}

void PrintChangeTracker(DbContext context, string heading)
{
    Console.WriteLine($"\n--- {heading} ---");
    foreach (var line in context.ChangeTracker.DebugView.LongView.Split(Environment.NewLine))
        Console.WriteLine($"  {line}");
    Console.WriteLine("--- Fin del estado ---\n");
}

void PrintArticleSummary(Articulo articulo)
{
    var prices = string.Join(", ", articulo.Precios.Select(price => price.Valor));
    var languages = string.Join(", ", articulo.Idiomas.Select(language => language.Descripcion));

    Console.WriteLine($"  Artículo Id={articulo.ArticuloId}, referencia={articulo.Referencia}: {articulo.Descripcion}");
    Console.WriteLine($"  Stock={articulo.Stock.Cantidad}; precios=[{prices}]; idiomas=[{languages}]");
}

async Task Seed()
{
    using (var context = new AppDbContext())
    {
        Console.WriteLine("  Eliminando la base de datos de demostración existente y aplicando migraciones...");
        context.Database.EnsureDeleted();
        context.Database.Migrate();

        var seccion = new Seccion
        {
            Descripcion = "Electrónica",
            Abreviatura = "ELEC"
        };
        context.Secciones.Add(seccion);
        await context.SaveChangesAsync();

        var tipoIdioma = new TipoIdioma
        {
            Descripcion = "Europa"
        };
        context.TiposIdiomas.Add(tipoIdioma);

        var idiomaEs = new Idioma { Descripcion = "Español", TipoIdioma = tipoIdioma };
        var idiomaEn = new Idioma { Descripcion = "Inglés", TipoIdioma = tipoIdioma };
        context.Idiomas.AddRange(idiomaEs, idiomaEn);
        await context.SaveChangesAsync();

        var articulo = new Articulo
        {
            Stock = new Stock
            {
                Cantidad = 100
            },
            MetaData = new MetaData
            {
                MetaStr = "Meta String",
                MetaInt = 22,
            },
            Precios = [
                new Precio { Valor = 100 },
            new Precio { Valor = 150 },
        ],
            Seccion = seccion,
            Referencia = "REF123",
            Descripcion = "Tablet de 10 pulgadas",
            Idiomas = new List<IdiomaArticulo>
            {
                new IdiomaArticulo { Idioma = idiomaEs, Descripcion = "Tablet de 10 pulgadas en español" },
                new IdiomaArticulo { Idioma = idiomaEn, Descripcion = "10 inch tablet in English" }
            }
        };
        context.Articulos.Add(articulo);
        var seededCount = await context.SaveChangesAsync();
        Console.WriteLine($"  Datos iniciales creados: sección '{seccion.Descripcion}', idiomas Español/Inglés y artículo {articulo.Referencia} (Id: {articulo.ArticuloId}).");
        Console.WriteLine($"  Entidades guardadas durante la carga inicial: {seededCount}.\n");

        //// Mostrar resultados
        //var articulos = context.Articulos
        //    .Include(a => a.Seccion)
        //    .Include(a => a.Idiomas)
        //    .ThenInclude(ia => ia.Idioma)
        //    .ToList();

        //foreach (var art in articulos)
        //{

        //}
    }
}