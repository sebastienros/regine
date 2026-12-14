namespace Regine;

/// <summary>
/// Exception thrown when an ECMAScript regular expression pattern or flag string is invalid.
/// </summary>
public sealed class RegExpSyntaxException : ArgumentException
{
    public int Position { get; }

    public RegExpSyntaxException(string message, int position = -1)
        : base(position >= 0 ? $"Invalid regular expression at position {position}: {message}" : $"Invalid regular expression: {message}")
    {
        Position = position;
    }
}
