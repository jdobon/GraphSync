# Sincronización de grafos

Este documento describe el flujo implementado por `GraphSync.GraphProcessor` y sus colaboradores.

## Componentes

- `GraphProcessor` (`GraphSync/GraphProcessor.cs`, namespace `GraphSync`): punto de entrada público para sincronizar y eliminar grafos.
- `EntityGraphConfig<T>` y `GraphConfig` (`GraphSync/Configuration/`, namespace `GraphSync.Configuration`): configuración pública de navegaciones.
- `IEntityGraphConfig` y `EntityNavigationType`: detalles internos de la configuración, no expuestos por el API público.
- `IncludeHelper` (`GraphSync/Includes/`) y `ForeignKeyFixer` (`GraphSync/Internal/`): utilidades internas de implementación.

## Configuración

Las operaciones de persistencia del procesador son asíncronas y aceptan un `CancellationToken` opcional:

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

Una configuración por llamada prevalece sobre el registro estático para esa operación y se convierte en una instantánea inmutable antes de utilizarse.

## Tipos de navegación

| Tipo | Comportamiento |
|---|---|
| `Owned` | Sincroniza una propiedad propia de referencia. Puede asignarse o eliminarse según el valor fuente. |
| `OwnedList` | Reconciliar una colección propia por clave primaria. Detecta claves duplicadas y elementos nulos. |
| `Associated` | Adjunta una entidad asociada si EF no la tiene ya rastreada. No se elimina junto al grafo raíz. |
| `AssociatedList` | Adjunta elementos asociados y los conserva independientes del grafo de eliminación. |

## Flujo de `SyncGraphAsync<T>`

1. Valida que la fuente no sea `null`.
2. Resuelve la configuración estática o por llamada.
3. Normaliza relaciones y navegación.
4. Repara claves foráneas y valida listas propias.
5. Construye el árbol `Include` solamente para navegaciones propias.
6. Obtiene la clave primaria EF del tipo raíz.
7. Obtiene la identidad de la entidad fuente y busca el destino si la clave no está vacía mediante `FirstOrDefaultAsync`.
8. Adjunta entidades asociadas.
9. Si no hay destino, añade la fuente al contexto.
10. Si hay destino, actualiza escalares y reconciliar navegaciones.

Una entidad se considera nueva para la búsqueda cuando su clave primaria completa tiene valores predeterminados. Las claves compuestas deben contener todas las propiedades con valores distintos de su valor predeterminado.

## Reconcilación

### Propiedades escalares

Las propiedades escalares escribibles distintas de la clave primaria se copian del objeto fuente al destino rastreado.

### Referencias propias

- Si la navegación fuente es `null` pero la entidad dependiente tiene una clave foránea que identifica una entidad existente, se conserva o restablece esa relación. Esto evita eliminar la entidad persistida cuando el grafo desconectado solo incluye el FK.
- Si la navegación fuente es `null` y no se encuentra una entidad principal por FK, se elimina la referencia propia anterior.
- Si el destino no tiene valor, se agrega el objeto fuente y se adjuntan sus asociaciones anidadas.
- Si ambos tienen valor, se sincroniza el objeto propio por entidad y navegación.

### Colecciones propias

Las colecciones se comparan con su clave primaria. Los elementos fuente existentes se actualizan en el destino; los nuevos se agregan; los eliminados se marcan para eliminación según la configuración.

La validación rechaza:

- Elementos `null` en una lista propia.
- Repetición de una misma clave primaria dentro de una lista propia.

## `ForeignKeyFixer`

Recorre las navegaciones EF Core del grafo y sincroniza pares clave foránea/clave principal:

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

`DeleteGraphAsync` carga el grafo por clave si la entidad pasada está desconectada. Después marca el destino raíz y las entidades propias recorridas como `Deleted`.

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
- `DeleteGraphAsync` sobre entidades rastreadas y desconectadas, preservando las asociaciones; también cubre una clave no encontrada y una clave incompleta.
- Sincronización de escalares sin configuración de navegación y rechazo de una fuente `null`.

El proveedor InMemory prueba la lógica de reconciliación y seguimiento de EF Core, pero no sustituye pruebas contra SQL Server para comportamiento específico del proveedor, consultas relacionales o migraciones. No ejecutes la aplicación de consola para validar estas pruebas: su inicio elimina y recrea la base LocalDB de demostración.

## Consideraciones

- Si una entidad ya está rastreada, conservar su instancia y no reemplazarla sin una necesidad explícita.
- Verificar claves sombra y compuestas antes de usar predicados por clave.
- Validar que una operación no detache ni elimine entidades asociadas ajenas.
- Ejecutar la demostración únicamente con la base de datos desechable de LocalDB.
