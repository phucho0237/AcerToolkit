using AcerToolkit.Lib.Hardware;

namespace AcerToolkit.Tests;

/// <summary>A firmware that takes every integer call (status 0) and remembers them, unless told to refuse a method.</summary>
internal sealed class FakeTransport : IWmiTransport
{
    public List<(string Method, ulong Input)> Calls { get; } = [];

    /// <summary>Methods answered with status 1 (refused).</summary>
    public HashSet<string> Refused { get; } = [];

    public IEnumerable<ulong> Inputs(string method) => Calls.Where(c => c.Method == method).Select(c => c.Input);

    public bool IsClassAvailable(string className) => true;

    public ulong Invoke(string className, string method, ulong input)
    {
        Calls.Add((method, input));
        return Refused.Contains(method) ? 1UL : 0UL;
    }

    public WmiArrayResult InvokeArray(string className, string method, byte[]? input) => throw new AcerWmiException("Not in the fake.");

    public WmiOutputs InvokeNamed(string className, string method, IReadOnlyList<WmiArgument> inputs) => throw new AcerWmiException("Not in the fake.");

    public IReadOnlyList<string> ReadStrings(string className, string propertyName) => [];

    public bool HasArrayInput(string className, string method) => false;

    public void Dispose()
    {
    }
}
