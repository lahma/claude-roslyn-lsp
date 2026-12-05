namespace Razor.Web;

/// <summary>The C# a component calls, so the component's code is checked against something real.</summary>
public sealed class Greeter
{
    /// <summary>Greets someone by name.</summary>
    public string SayHello(string name) => $"Hello {name}";
}
