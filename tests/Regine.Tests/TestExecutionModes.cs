using Xunit;

namespace Regine.Tests;

/// <summary>
/// Shared execution-mode matrix so unit tests run across every execution mode:
/// AutoTierUp (3-tier default), Interpreted, NoIl (AOT + MicroJit/LazyDFA), MicroJit, Compiled (IL), and Linear.
/// </summary>
public static class TestExecutionModes
{
    public static readonly string[] AllModeList =
    [
        "AutoTierUp",
        "Interpreted",
        "NoIl",
        "MicroJit",
        "Compiled",
        "Linear",
    ];

    public static TheoryData<string> AllModes
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (string mode in AllModeList)
                data.Add(mode);
            return data;
        }
    }

    public static RegExpOptions GetOptions(string mode, bool useCache = false) => mode switch
    {
        "AutoTierUp" => RegExpOptions.Default with { UseCache = useCache },
        "Interpreted" => RegExpOptions.Interpreted with { UseCache = useCache },
        "NoIl" => RegExpOptions.NoIl with { UseCache = useCache },
        "MicroJit" => RegExpOptions.MicroJit with { UseCache = useCache },
        "Compiled" => RegExpOptions.Compiled with { UseCache = useCache },
        "Linear" => RegExpOptions.Linear with { UseCache = useCache },
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown test execution mode."),
    };
}
