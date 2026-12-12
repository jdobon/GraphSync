# Sincronización de grafos

Este documento describe el flujo implementado por `GraphSync.GraphProcessor` y sus colaboradores.

## Componentes

- `GraphProcessor` (`GraphSync/GraphProcessor.cs`, namespace `GraphSync`): punto de entrada público para sincronizar y eliminar grafos.
- `EntityGraphConfig<T>` y `GraphConfig` (`GraphSync/Configuration/`, namespace `GraphSync.Configuration`): configuración pública de navegaciones.
- `IEntityGraphConfig` y `EntityNavigationType`: detalles internos de la configuración, no expuestos por el API público.
- `IncludeHelper` (`GraphSync/Includes/`) y `ForeignKeyFixer` (`GraphSync/Internal/`): utilidades internas de implementación.

## Configuración

Las operaciones de persistencia del procesador son asíncronas y aceptan un `CancellationToken` opcional:

`GraphProcessor` requiere que los destinos cargados estén rastreados para modificarlos y reconciliar sus navegaciones. Por eso fuerza `AsTracking()` en cada consulta de búsqueda de `SyncGraphAsync`, `DeleteGraphAsync` y recuperación de referencias propias, independientemente de `ChangeTracker.QueryTrackingBehavior` (incluso si el consumidor configuró `NoTracking`).

```csharp
var actualizada = await processor.SyncGraphAsync(articulo, cancellationToken: cancellationToken);
await processor.DeleteGraphAsync(articulo, cancellationToken: cancellationToken);
```

La configuración puede registrarse globalmente:

```csharp
GraphConfig.For<Articulo>()
	.Owned(a => a.Stock)
	.Owned(a => a.MetaData)
	.OwnedList(a => a.Precios)
	.OwnedList(a => a.Idiomas, map => map.Associated(ia => ia.Idioma));
```

También puede declararse para una operación concreta:

```csharp
var config = (EntityGraphConfig<Articulo> c) => c
	.Owned(a => a.Stock)
	.OwnedList(a => a.Precios);

var resultado = await processor.SyncGraphAsync(articulo, config);
```

Una configuración por llamada prevalece sobre el registro estático para esa operación y se convierte en una instantánea inmutable antes de utilizarse. Cada llamada a `SyncGraphAsync` o `DeleteGraphAsync` crea un `GraphOperationContext` interno y de vida limitada a esa llamada. Agrupa el contexto EF, la configuración, el token de cancelación y los mapas/conjuntos temporales para normalización, entidades visitadas y protección contra ciclos; no reemplaza ni expone el `DbContext`.

## Tipos de navegación

| Tipo | Comportamiento |
|---|---|
| `Owned` | Navegación propia de referencia. Su comportamiento depende de si la navegación fuente está informada y de si la FK permite resolver una entidad existente; véase [Referencias propias](#referencias-propias). |
| `OwnedList` | Colección propia. Si los elementos tienen una clave no sintetizada, se reconcilia por identidad usando metadatos EF, incluidas claves sombra; véase [Colecciones propias](#colecciones-propias). Detecta claves duplicadas y elementos nulos en la fuente. |
| `Associated` | Adjunta una entidad asociada si EF no la tiene ya rastreada. No se elimina junto al grafo raíz. |
| `AssociatedList` | Adjunta elementos asociados y los conserva independientes del grafo de eliminación. |

## Flujo de `SyncGraphAsync<T>`

1. Valida que la fuente no sea `null`.
2. Resuelve la configuración estática o por llamada.
3. Normaliza relaciones y navegación.
4. Repara claves foráneas y valida listas propias.
5. Construye el árbol `Include` solamente para navegaciones propias.
6. Obtiene la clave primaria EF del tipo raíz.
7. Obtiene la identidad de la entidad fuente y busca el destino si la clave no está vacía mediante `FirstOrDefaultAsync` sobre una consulta `AsTracking()`.
8. Adjunta entidades asociadas.
9. Si no hay destino, añade la fuente al contexto.
10. Si hay destino, actualiza escalares y reconciliar navegaciones.

Una entidad se considera nueva para la búsqueda cuando su clave primaria completa tiene valores predeterminados. Las claves compuestas deben contener todas las propiedades con valores distintos de su valor predeterminado. El helper interno `EntityPropertyAccessor` centraliza lectura/escritura basada en `IProperty`, obtención y comparación estructural de identidades, y detección de claves predeterminadas. Usa `EntityEntry.Property`, por lo que incluye propiedades sombra; los predicados de búsqueda usan `EF.Property` para admitirlas también.

Los recorridos de normalización y sincronización también controlan las referencias ya visitadas o activas, para no volver a recorrer la misma instancia en grafos cíclicos o compartidos, incluso cuando sus claves aún son predeterminadas. Al normalizar colecciones, la sustitución de una instancia por la entidad canónica se aplica a la colección original; una colección no indexada debe ser mutable para permitir esa sustitución.

## Reconcilación

### Propiedades escalares

Las propiedades escalares se enumeran desde los metadatos del modelo de EF Core, no mediante reflexión sobre todas las propiedades CLR. Se excluyen las claves primarias, las FK gestionadas por navegaciones propias y las propiedades que EF marca como no modificables después de guardar. Así, propiedades no mapeadas y navegaciones (incluidas las colecciones declaradas mediante interfaces) no se copian como escalares; los tipos escalares CLR como `byte[]` sí se sincronizan, y EF aplica los conversores configurados al guardar. Esta regla se aplica también cuando no hay configuración de grafo.

### Referencias propias

Esta reconciliación se aplica cuando se encontró la entidad raíz existente que se va a actualizar:

- Si la navegación fuente está informada, se sincroniza su contenido con la referencia propia del destino. Si ambas representan la misma identidad, se actualizan sus propiedades. Si la navegación destino no está cargada, se intenta recuperar la referencia desde la FK antes de decidir que no existe; la misma comparación de identidad se aplica tanto a la navegación cargada como a la recuperada. Si no existe destino y la referencia fuente tiene clave no predeterminada, se agrega la entidad fuente y se adjuntan sus asociaciones anidadas. Una referencia fuente con clave predeterminada se trata como nueva y reemplaza la referencia anterior. Si la identidad fuente explícita difiere de una identidad destino existente, se lanza `InvalidOperationException`.
- Si la navegación fuente es `null` y la FK identifica una entidad existente, se recupera esa entidad comparando las propiedades de la clave principal referenciada por la relación (incluidas claves alternativas y propiedades sombra), y se conserva o restablece la relación. No se sincroniza el contenido de esa entidad desde la navegación fuente, porque está ausente.
- Si la navegación fuente es `null` y la FK está vacía o no identifica una entidad existente, se elimina la relación y el dependiente propio anterior se marca para eliminación.

Por tanto, una FK poblada por sí sola no garantiza que la relación se conserve: debe poder resolverse a una entidad existente. La FK se usa para resolver la referencia únicamente cuando la navegación fuente está ausente.

### Colecciones propias

Esta reconciliación se aplica cuando se encontró la entidad raíz existente que se va a actualizar:

- Si la colección fuente es `null`, no se procesa ni reemplaza la colección destino; los elementos existentes permanecen intactos.
- Si la entidad tiene una clave primaria CLR, sombra o compuesta, una colección fuente vacía elimina los elementos destino y una colección con valores actualiza los elementos con identidad coincidente, agrega los nuevos y marca para eliminación los omitidos. Las identidades se leen mediante los metadatos de seguimiento de EF Core.
- Con setter, se admiten arrays, `List<T>`, `HashSet<T>`, interfaces que acepten una de esas implementaciones (`ICollection<T>`, `IList<T>`, `IEnumerable<T>` e `ISet<T>`) y tipos concretos con constructor público sin parámetros que implementen `ICollection<T>`.
- Sin setter, la propiedad debe devolver una colección inicializada, mutable y que implemente `ICollection<T>`; el procesador la reconcilia llamando a `Clear` y `Add`. Colecciones de solo lectura y colecciones sin setter que no implementen `ICollection<T>` no están soportadas.

Si la clave es inexistente o sintetizada se usa la ruta alternativa de reemplazo, respetando los mismos requisitos de tipo de colección. Una colección fuente `null` es no-op en ambas rutas.

La validación rechaza:

- Elementos `null` en una lista propia.
- Repetición de una misma clave primaria dentro de una lista propia.

## `ForeignKeyFixer`

Sincroniza pares clave foránea/clave principal durante `SyncGraphAsync`. Si la operación tiene configuración, recorre solo las navegaciones declaradas en ella, incluyendo las configuraciones anidadas; sin configuración explícita, conserva el recorrido de todas las navegaciones EF Core públicas del grafo. Comparte el `GraphOperationContext` de la operación para usar el mismo alcance, token y conjunto de referencias visitadas.

- Si el valor de clave foránea está vacío y la clave principal tiene valor, asigna la clave principal a la dependiente.
- Si la clave principal está vacía y la clave foránea tiene valor, asigna la clave foránea a la principal.
- Si ambos valores existen y son diferentes, lanza `InvalidOperationException`.

## `IncludeHelper`

`BuildIncludeTree` comienza en el tipo raíz y recorre las navegaciones propias configuradas. No incluye automáticamente navegaciones asociadas.

`ApplyIncludes` transforma cada nodo en una ruta como:

```text
Idiomas
Precios
Stock
MetaData
```

Esto permite que `SyncGraphAsync` cargue las entidades propias necesarias sin escribir explícitamente cada `.Include()` en el procesador. Las asociaciones anidadas no se añaden automáticamente al árbol por `IncludeHelper` y deben tenerse en cuenta en la consulta o en la configuración correspondiente.

## Eliminación

`DeleteGraphAsync` carga el grafo por clave con una consulta `AsTracking()` si la entidad pasada está desconectada, aunque el contexto tenga `QueryTrackingBehavior.NoTracking`. Después marca el destino raíz y las entidades propias recorridas como `Deleted`.

Las entidades asociadas nunca se marcan recursivamente como eliminadas por esta operación.

## Pruebas unitarias

Las pruebas de `GraphProcessor` están en `GraphSync.Tests/GraphProcessorTests.cs` y se ejecutan con:

```powershell
dotnet test GraphSync.Tests/GraphSync.Tests.csproj
```

Usan `Microsoft.EntityFrameworkCore.InMemory` y un `GraphProcessorTestDbContext` aislado que configura las entidades necesarias, incluyendo `MetaData` como propiedad JSON. Cada escenario persistido usa un nombre de base de datos único; así se pueden comprobar tanto los estados de seguimiento como el resultado después de `SaveChanges()` y una nueva consulta. Las pruebas no usan `AppDbContext`, LocalDB, `EnsureDeleted()` ni migraciones.

La cobertura existente incluye:

- Alta de un grafo nuevo con propiedades y colecciones propias, adjuntando entidades asociadas existentes sin marcarlas como nuevas.
- Actualización de escalares y de una referencia/colección propia, conservando elementos por clave, agregando elementos nuevos y eliminando los omitidos.
- Referencia propia fuente nula con FK válido, sin FK válido, con identidad distinta y con una entidad destino todavía inexistente.
- Detección de claves predeterminadas en entidades asociadas, normalización por identidad rastreada y configuración explícita que prevalece sobre la configuración global.
- Reparación de FK/PK desde ambos sentidos, búsqueda por identidad recuperada de un elemento hijo y conflictos de claves.
- Rechazo de elementos nulos y claves duplicadas en listas propias, incluyendo claves compuestas.
- `DeleteGraphAsync` sobre entidades rastreadas y desconectadas, preservando las asociaciones; también cubre `QueryTrackingBehavior.NoTracking`, una clave no encontrada y una clave incompleta.
- Sincronización de escalares sin configuración de navegación y rechazo de una fuente `null`.

El proveedor InMemory prueba la lógica de reconciliación y seguimiento de EF Core, pero no sustituye pruebas contra SQL Server para comportamiento específico del proveedor, consultas relacionales o migraciones. No ejecutes la aplicación de consola para validar estas pruebas: su inicio elimina y recrea la base LocalDB de demostración.

## Consideraciones

- Si una entidad ya está rastreada, conservar su instancia y no reemplazarla sin una necesidad explícita.
- Verificar claves sombra y compuestas antes de usar predicados por clave.
- Validar que una operación no detache ni elimine entidades asociadas ajenas.
- Ejecutar la demostración únicamente con la base de datos desechable de LocalDB.
