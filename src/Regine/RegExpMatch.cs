namespace Regine;

/// <summary>
/// Zero-allocation value-type match span returned by span-based APIs (<see cref="RegExp.TryMatch(ReadOnlySpan{char}, out RegExpMatchSpan, int)"/>, <see cref="RegExp.EnumerateMatches"/>).
/// </summary>
public readonly record struct RegExpMatchSpan(int Index, int Length)
{
    public int End => Index + Length;
    public ReadOnlySpan<char> GetSpan(ReadOnlySpan<char> input) => input.Slice(Index, Length);
}

/// <summary>
/// Start/End indices pair (for ECMAScript `d` / hasIndices flag).
/// </summary>
public readonly record struct RegExpIndexPair(int Start, int End)
{
    public static readonly RegExpIndexPair Unmatched = new(-1, -1);
    public bool Success => Start >= 0;
}

/// <summary>
/// Single capture group entry inside a <see cref="RegExpMatch"/>.
/// </summary>
public readonly struct RegExpGroup
{
    private readonly string _input;
    public int Index { get; }
    public int End { get; }
    public int Length => Index >= 0 ? End - Index : 0;
    public bool Success => Index >= 0;
    public string? Name { get; }
    public string? Value => Index >= 0 ? _input.Substring(Index, End - Index) : null;
    public ReadOnlySpan<char> ValueSpan => Index >= 0 ? _input.AsSpan(Index, End - Index) : default;

    internal RegExpGroup(string input, int start, int end, string? name)
    {
        _input = input;
        Index = start;
        End = end;
        Name = name;
    }
}

/// <summary>
/// Full ECMAScript RegExp.prototype.exec() match result (including numbered captures, named groups, and `d` indices).
/// Avoids allocating a registers array for capture-free patterns!
/// </summary>
public sealed class RegExpMatch
{
    private readonly string _input;
    private readonly int _start;
    private readonly int _end;
    private readonly int[]? _registers; // null when CaptureCount == 0!
    private readonly Dictionary<string, int[]>? _namedCaptures;
    private readonly string?[]? _namesByIndex;
    private readonly bool _hasIndices;

    private Dictionary<string, string?>? _groupsCache;
    private Dictionary<string, RegExpIndexPair>? _groupIndicesCache;

    internal RegExpMatch(string input, int start, int end, bool hasIndices)
    {
        _input = input;
        _start = start;
        _end = end;
        _registers = null;
        _namedCaptures = null;
        _namesByIndex = null;
        _hasIndices = hasIndices;
    }

    internal RegExpMatch(
        string input,
        int[] registers,
        Dictionary<string, int[]>? namedCaptures,
        string?[]? namesByIndex,
        bool hasIndices)
    {
        _input = input;
        _start = registers[0];
        _end = registers[1];
        _registers = registers;
        _namedCaptures = namedCaptures;
        _namesByIndex = namesByIndex;
        _hasIndices = hasIndices;
    }

    public string Input => _input;
    public int Index => _start;
    public int End => _end;
    public int Length => _end - _start;
    public string Value => _input.Substring(_start, _end - _start);
    public ReadOnlySpan<char> ValueSpan => _input.AsSpan(_start, _end - _start);

    public int GroupCount => _registers is null ? 1 : _registers.Length / 2;

    public RegExpGroup this[int groupIndex]
    {
        get
        {
            if (groupIndex == 0) return new RegExpGroup(_input, _start, _end, null);
            int s = _registers![groupIndex * 2];
            int e = _registers[groupIndex * 2 + 1];
            string? name = _namesByIndex is not null && groupIndex < _namesByIndex.Length ? _namesByIndex[groupIndex] : null;
            return new RegExpGroup(_input, s, e, name);
        }
    }

    public string? GetGroupValue(int groupIndex)
    {
        if (groupIndex == 0) return _input.Substring(_start, _end - _start);
        int s = _registers![groupIndex * 2];
        if (s < 0) return null;
        return _input.Substring(s, _registers[groupIndex * 2 + 1] - s);
    }

    public IReadOnlyDictionary<string, string?>? Groups
    {
        get
        {
            if (_namedCaptures is null || _registers is null) return null;
            if (_groupsCache is not null) return _groupsCache;

            var dict = new Dictionary<string, string?>(_namedCaptures.Count, StringComparer.Ordinal);
            foreach (var kvp in _namedCaptures)
            {
                string? val = null;
                var indices = kvp.Value;
                for (int i = 0; i < indices.Length; i++)
                {
                    int s = _registers[indices[i] * 2];
                    if (s >= 0)
                    {
                        val = _input.Substring(s, _registers[indices[i] * 2 + 1] - s);
                        break;
                    }
                }
                dict[kvp.Key] = val;
            }
            _groupsCache = dict;
            return dict;
        }
    }

    public RegExpIndexPair[]? Indices
    {
        get
        {
            if (!_hasIndices) return null;
            if (_registers is null) return [new RegExpIndexPair(_start, _end)];
            int count = _registers.Length / 2;
            var arr = new RegExpIndexPair[count];
            for (int i = 0; i < count; i++)
                arr[i] = new RegExpIndexPair(_registers[i * 2], _registers[i * 2 + 1]);
            return arr;
        }
    }

    public IReadOnlyDictionary<string, RegExpIndexPair>? GroupIndices
    {
        get
        {
            if (!_hasIndices || _namedCaptures is null || _registers is null) return null;
            if (_groupIndicesCache is not null) return _groupIndicesCache;

            var dict = new Dictionary<string, RegExpIndexPair>(_namedCaptures.Count, StringComparer.Ordinal);
            foreach (var kvp in _namedCaptures)
            {
                var pair = RegExpIndexPair.Unmatched;
                var indices = kvp.Value;
                for (int i = 0; i < indices.Length; i++)
                {
                    int s = _registers[indices[i] * 2];
                    if (s >= 0)
                    {
                        pair = new RegExpIndexPair(s, _registers[indices[i] * 2 + 1]);
                        break;
                    }
                }
                dict[kvp.Key] = pair;
            }
            _groupIndicesCache = dict;
            return dict;
        }
    }
}
