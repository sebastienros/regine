namespace Regine;

/// <summary>
/// Exception thrown when a <see cref="RegExp"/> evaluation exceeds its configured <see cref="RegExpOptions.MatchTimeout"/>.
/// </summary>
public sealed class RegExpMatchTimeoutException : TimeoutException
{
    public string Pattern { get; }
    public TimeSpan MatchTimeout { get; }

    public RegExpMatchTimeoutException(string pattern, TimeSpan matchTimeout)
        : base($"Regular expression evaluation exceeded the configured timeout of {matchTimeout.TotalMilliseconds:F1}ms.")
    {
        Pattern = pattern;
        MatchTimeout = matchTimeout;
    }
}
