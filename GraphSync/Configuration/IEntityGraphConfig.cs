using System.Reflection;

namespace GraphSync.Configuration;

internal interface IEntityGraphConfig
{
    EntityNavigationType GetNavigationType(PropertyInfo property);
    IEntityGraphConfig? GetNestedConfig(PropertyInfo property);
    IEntityGraphConfig CreateSnapshot();
}
