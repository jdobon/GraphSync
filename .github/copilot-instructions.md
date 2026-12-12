# Instrucciones del repositorio GraphSync

## Resumen del proyecto

- GraphSync es una solución .NET 10 para experimentar con Entity Framework Core 10, sincronización de grafos desconectados y árboles `Include` fluidos.
- `GraphSync/` contiene la API y las clases de sincronización de grafos en `GraphSync/Graph/`.
- `GraphSync.Console/` contiene la demostración y es el punto de entrada ejecutable.
- `GraphSync.Data/` contiene `AppDbContext`, los modelos de dominio, las configuraciones EF Core y las migraciones.
- `GraphSync.Tests/` contiene pruebas MSTest de `GraphProcessor`, con un contexto de prueba y EF Core InMemory.
- `GraphSync.sln` contiene `GraphSync`, `GraphSync.Console`, `GraphSync.Data` y `GraphSync.Tests`.

## Comandos

- Compilar la solución: `dotnet build GraphSync.sln`.
- Ejecutar las pruebas unitarias: `dotnet test GraphSync.Tests/GraphSync.Tests.csproj`.
- Compilar cada proyecto: `dotnet build GraphSync/GraphSync.csproj`, `dotnet build GraphSync.Console/GraphSync.Console.csproj` o `dotnet build GraphSync.Data/GraphSync.Data.csproj`.
- Ejecutar la demostración: `dotnet run --project GraphSync.Console/GraphSync.Console.csproj`.
- Crear una migración cuando cambie el modelo EF: `dotnet ef migrations add <Nombre> --project GraphSync.Data --startup-project GraphSync.Console`.
- Aplicar migraciones desde herramientas EF: `dotnet ef database update --project GraphSync.Data --startup-project GraphSync.Console`.

## Base de datos y seguridad operativa

- `AppDbContext` usa SQL Server LocalDB con `(localdb)\MSSQLLocalDB` y la base de datos `GraphSync`.
- `GraphSync.Console/Program.cs` llama a `EnsureDeleted()` y `Migrate()` al inicio: la ejecución elimina y recrea el contenido de esa base de datos.
- No mover ni duplicar ese comportamiento destructivo dentro de clases reutilizables, pruebas o bibliotecas.
- Las pruebas unitarias usan el proveedor EF Core InMemory y no deben conectarse a LocalDB ni invocar `EnsureDeleted()`/`Migrate()` sobre la base de demostración.
- Mantener los ajustes de conexión en `AppDbContext` salvo que se introduzca expresamente configuración mediante DI.
- Reportar siempre si una validación que requiere LocalDB no pudo ejecutarse.

## Convenciones de arquitectura

- Usar `GraphSync` para `GraphProcessor` y `GraphSync.Configuration` para `GraphConfig` y `EntityGraphConfig<T>`; las utilidades de Includes y reparación FK son internas.
- Usar `GraphSync.Data` para el contexto EF, `GraphSync.Data.Models` para entidades y `GraphSync.Data.Configuration` para configuraciones de mapeo.
- Registrar navegaciones con `GraphConfig.For<TEntity>()` o pasar una configuración por llamada a `SyncGraph`/`DeleteGraph`.
- Clasificar explícitamente cada navegación como `Owned`, `OwnedList`, `Associated` o `AssociatedList`.
- Mantener las configuraciones de EF dentro de `GraphSync.Data/Configuration/*.cs` y aplicarlas desde `AppDbContext.OnModelCreating`.
- Al agregar entidades, añadir el `DbSet<T>`, su configuración, y una migración si afecta al esquema.
- Conservar claves primarias, claves foráneas, claves compuestas y claves sombra. Nunca asumir que una clave generada es siempre escalar.

## Convenciones de código

- Aplicar nullable reference types, `ImplicitUsings`, colecciones con sintaxis de colección y `async`/`await` en código I/O reutilizable.
- Seguir la terminología española ya usada por el dominio: `Articulo`, `Precio`, `Idioma`, `Seccion`, `Stock`, etcétera.
- Usar APIs fluentes o expression-bodied solamente cuando sean coherentes con el estilo existente.
- Mantener `GraphProcessor` y `ForeignKeyFixer` claros y defensivos; evitar lógica duplicada de reflexión o navegación.
- No editar ni normalizar manualmente archivos bajo `bin/`, `obj/`, `.vs/` ni migraciones generadas.

## Reglas de sincronización de grafos

- `GraphProcessor.SyncGraph` localiza por clave, carga el Include tree, normaliza, repara claves foráneas, procesa asociaciones y reconcilia las listas propias. Crear un `GraphOperationContext` interno por llamada Sync/Delete para compartir configuración, cancelación y estado temporal; no conservarlo entre operaciones.
- Forzar `AsTracking()` en todas las consultas de carga/búsqueda de `GraphProcessor` (sincronización, eliminación y recuperación de referencias), independientemente de `ChangeTracker.QueryTrackingBehavior`; el procesador requiere destinos rastreados para reconciliar el grafo.
- Para una referencia `Owned` informada, sincronizar su contenido: actualizar el destino si coincide la identidad o agregarlo si no hay destino; si la identidad difiere de una referencia existente, lanzar `InvalidOperationException`.
- Para una referencia `Owned` nula durante la actualización de una raíz existente, conservar/restablecer la relación si la FK permite recuperar una entidad existente, sin sincronizar contenido desde la navegación ausente. Si la FK está vacía o no resuelve a una entidad existente, eliminar la relación y marcar el dependiente propio anterior para eliminación.
- Para `OwnedList`, una fuente `null` es no-op. Con una clave no sintetizada, reconciliar altas, modificaciones y bajas por identidad mediante metadatos de EF Core, también para claves sombra y compuestas; una lista vacía elimina los elementos existentes.
- Admitir OwnedList con setter para arrays, `List<T>`, `HashSet<T>`, interfaces asignables a esos tipos o tipos concretos con constructor público vacío e `ICollection<T>`. Sin setter, exigir colección inicializada, mutable e `ICollection<T>`.
- Solo usar reemplazo sin reconciliación por identidad cuando la clave de elementos sea inexistente o sintetizada.
- Proteger normalización, sincronización, adjunción de asociaciones y eliminación frente a ciclos/referencias compartidas mediante seguimiento por referencia; al normalizar, sustituir entidades dentro de la colección original mutable.
- `GraphProcessor.DeleteGraph` elimina recursivamente entidades navegadas como propiedad propia sin eliminar entidades asociadas.
- No eliminar ni desconectar entidades asociadas que no estén incluidas en la operación solicitada.
- Reconciliar listas propias por identidad; validar elementos nulos y claves duplicadas antes de modificar el contexto.
- Tener en cuenta claves sintéticas, claves sombra, claves compuestas, entidades ya rastreadas y valores de clave predeterminados.
- Usar `IncludeHelper.BuildIncludeTree` y `GraphConfig` en lugar de construir Includes ad hoc dentro de `GraphProcessor`; con configuración explícita, `ForeignKeyFixer` solo debe reparar navegaciones configuradas y anidadas.
- Después de cambios en grafos, ejecutar `dotnet test GraphSync.Tests/GraphSync.Tests.csproj` y validar altas, actualizaciones, borrados de elementos y navegación hacia entidades existentes y nuevas.
- Añadir los casos de sincronización a `GraphSync.Tests/GraphProcessorTests.cs`, usando el contexto aislado `GraphProcessorTestDbContext` con proveedor InMemory; no usar `AppDbContext`, que configura SQL Server LocalDB.
- Aislar cada base InMemory con un nombre único; persistir fixtures con `SaveChanges()` y comprobar tanto estados del `ChangeTracker` como datos reconsultados cuando corresponda.
- Cubrir en pruebas reconciliación por clave, referencias propias nulas o reemplazadas, asociaciones no eliminadas, claves compuestas/default, entradas inválidas y `DeleteGraph` con entidades conectadas y desconectadas.

## Mantenimiento y documentación

- Mantener `README.md` como entrada de arquitectura y uso.
- Mantener `docs/GRAPH-SYNCHRONIZATION.md` como referencia detallada de `GraphProcessor` e `IncludeHelper`.
- Mantener la documentación alineada con el código y los nombres públicos reales.
- Hacer cambios pequeños y completos, preservar APIs públicas salvo cambio solicitado y compilar después de editar C# o archivos de proyecto.
