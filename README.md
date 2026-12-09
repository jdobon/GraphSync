# GraphSync

GraphSync es una solución de demostración en C#/.NET 10 para experimentar con Entity Framework Core 10, sincronización de grafos desconectados y construcción fluida de árboles `Include`.

## Contenido

- `GraphSync/`: API y motor reutilizable de sincronización de grafos.
- `GraphSync.Console/`: aplicación de consola de demostración y punto de entrada.
- `GraphSync.Data/`: contexto EF Core, modelos de dominio, configuraciones y migraciones.
- `GraphSync.Tests/`: pruebas unitarias de `GraphProcessor` con el proveedor EF Core InMemory.
- `docs/GRAPH-SYNCHRONIZATION.md`: comportamiento detallado del procesador de grafos.

La API se organiza por responsabilidad dentro de `GraphSync/`: `GraphProcessor.cs` es el punto de entrada en la raíz del proyecto; `Configuration/` contiene la configuración pública de navegaciones; `Includes/` construye los árboles de `Include`; e `Internal/` contiene utilidades de implementación como la reparación de claves foráneas.

## Requisitos

- SDK de .NET 10.
- SQL Server LocalDB disponible en Windows.
- Visual Studio 2026 o el CLI de .NET.

## Compilación y ejecución

```powershell
dotnet build GraphSync.sln
dotnet run --project GraphSync.Console/GraphSync.Console.csproj
```

La ejecución de `GraphSync.Console` elimina la base de datos `GraphSync`, aplica las migraciones y vuelve a sembrar datos de demostración. Solo debe ejecutarse si se acepta ese comportamiento destructivo.

## Configuración de navegación

Las relaciones desconectadas se clasifican mediante `GraphConfig` o una configuración creada para una llamada concreta:

```csharp
GraphConfig.For<Articulo>()
	.Owned(a => a.Stock)
	.Owned(a => a.MetaData)
	.OwnedList(a => a.Idiomas, map => map.Associated(ia => ia.Idioma))
	.OwnedList(a => a.Precios)
	.Associated(a => a.Seccion);
```

Tipos disponibles:

- `Owned`: navegación propia de referencia. Al informar la navegación, se sincroniza su contenido con la entidad destino: se actualiza si ya existe con la misma identidad o se agrega si es nueva. Si la identidad informada no coincide con la del destino, la sincronización falla.
- `OwnedList`: colección propia. En una actualización, `null` deja intacta la colección destino. Cuando la clave puede leerse desde una propiedad CLR no sintetizada, una lista vacía elimina sus elementos y una lista con valores reconcilia altas, modificaciones y bajas por identidad.
- `Associated`: entidad asociada que debe adjuntarse, no eliminarse al reconciliar el grafo.
- `AssociatedList`: colección asociada.

En una actualización de una entidad raíz existente, si una navegación `Owned` es `null` pero su FK identifica una entidad existente, se conserva o restablece la relación recuperando esa entidad, sin sincronizar su contenido desde una navegación ausente. Si la FK está vacía o no identifica una entidad existente, se elimina la relación y el dependiente propio anterior se marca para eliminación.

En `OwnedList`, cuando la clave del elemento es sombra, sintetizada o no se puede leer de una propiedad CLR, una lista fuente no nula reemplaza la colección destino sin reconciliar elementos por identidad. En ese caso no se garantiza que una lista vacía elimine todos los elementos persistidos ni que una lista con valores actualice o elimine los elementos esperados; el resultado final depende del seguimiento y del comportamiento de EF Core al guardar.

También puede proporcionarse configuración por llamada:

```csharp
var resultado = await graphProcessor.SyncGraphAsync(articulo, config => config
	.Owned(a => a.Stock)
	.OwnedList(a => a.Precios)
	.Associated(a => a.Seccion));
```

## Operaciones principales

### Sincronizar un grafo

```csharp
using var context = new AppDbContext();
var processor = new GraphProcessor(context);
var actualizado = await processor.SyncGraphAsync(articuloDesconectado);
await context.SaveChangesAsync();
```

`SyncGraphAsync` busca la entidad por clave primaria de forma asíncrona, carga las navegaciones propias configuradas, actualiza escalares y reconcilia colecciones propias. Si no encuentra la entidad, la añade como nueva. `SyncGraphAsync` y `DeleteGraphAsync` aceptan un `CancellationToken` opcional. El procesador fuerza `AsTracking()` en sus consultas de búsqueda, aunque el contexto tenga `QueryTrackingBehavior.NoTracking`, porque necesita modificar y reconciliar las entidades destino rastreadas.

### Eliminar un grafo

```csharp
await processor.DeleteGraphAsync(articuloExistente);
await context.SaveChangesAsync();
```

Las entidades asociadas se dejan intactas. Las entidades propias recorridas por la configuración pasan a estado `Deleted`.

## Migraciones

Ejemplos desde la raíz del repositorio:

```powershell
dotnet ef migrations add NombreCambio --project GraphSync.Data --startup-project GraphSync.Console
dotnet ef database update --project GraphSync.Data --startup-project GraphSync.Console
```

No editar manualmente una migración generada ni la instantánea del modelo salvo una necesidad excepcional ya identificada.

## Pruebas

El proyecto `GraphSync.Tests` contiene las pruebas unitarias del procesador y usa `Microsoft.EntityFrameworkCore.InMemory`; no requiere SQL Server ni LocalDB.

```powershell
dotnet test GraphSync.Tests/GraphSync.Tests.csproj
```

Las pruebas cubren altas y actualizaciones de grafos, reconciliación de colecciones propias, referencias propias nulas/nuevas, asociaciones, normalización por identidad, reparación y conflictos de claves foráneas, claves compuestas, validación de entradas y borrado de grafos conectados o desconectados. El contexto de pruebas define el modelo EF de forma independiente para no cambiar la configuración de conexión de `AppDbContext`.

Para validar cambios en la solución completa:

```powershell
dotnet build GraphSync.sln
dotnet test GraphSync.Tests/GraphSync.Tests.csproj
```

Las pruebas no ejecutan `EnsureDeleted()` ni `Migrate()` sobre LocalDB. La demostración de consola sí elimina y recrea su base de datos; no la ejecutes como parte de las pruebas unitarias.
