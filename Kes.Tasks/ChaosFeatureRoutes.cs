namespace Kes.Tasks;

/// <summary>
/// Marks a static method that contributes frame routes. The method must take no parameters and
/// return <c>FrameRoute&lt;ChaosModePage&gt;[]</c>; it is discovered by reflection, so adding a
/// feature file never touches the routing file.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
internal sealed class ChaosFeatureRoutesAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}
