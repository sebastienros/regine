using BenchmarkDotNet.Running;

namespace Regine.Benchmarks;

public static class Program
{
    public static void Main(string[] args)
    {
        if (args.Length > 0 && args[0].Equals("--v8", StringComparison.OrdinalIgnoreCase))
        {
            V8ComparisonRunner.Run();
            return;
        }

        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
    }
}
