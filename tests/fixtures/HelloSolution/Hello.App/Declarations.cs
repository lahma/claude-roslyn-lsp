using System;

namespace Hello.App;

/// <summary>
/// One of each declaration whose outline range Roslyn draws differently, for <c>getSymbolSource</c>.
/// </summary>
/// <remarks>
/// <b>Keep every attribute and doc comment here, each on a line of its own.</b> A member's outline
/// range covers its attributes and not its doc comment, and a field's covers its declarator alone
/// (C74), so the live tests assert that the source of each comes back whole. Nothing calls these.
/// </remarks>
[Serializable]
public sealed class Declarations
{
    /// <summary>A field, whose outline range is its declarator alone.</summary>
    [NonSerialized]
    private int _count = 1;

    /// <summary>A property with an attribute.</summary>
    [Obsolete("Read the field.")]
    public int Total => _count;

    /// <summary>A method with an attribute and a local function.</summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The right operand.</param>
    [Obsolete("Add them yourself.")]
    public int Sum(int left, int right)
    {
        return Add(left, right) + _count;

        static int Add(int first, int second) => first + second;
    }
}

/// <summary>An enum, for its members' ranges.</summary>
public enum Shade
{
    /// <summary>The first.</summary>
    Light = 1,

    /// <summary>The second.</summary>
    Dark = 2,
}

/// <summary>A record whose positional parameters have no outline entry of their own.</summary>
/// <param name="X">The first coordinate.</param>
/// <param name="Y">The second coordinate.</param>
public sealed record Point(int X, int Y);
