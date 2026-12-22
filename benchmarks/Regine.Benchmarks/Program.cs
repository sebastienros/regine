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

        if (args.Length > 0 && args[0].Equals("--microjit", StringComparison.OrdinalIgnoreCase))
        {
            MicroJitEvaluationRunner.Run();
            return;
        }

        if (args.Length >= 3 && args[0].Equals("--microjit-mem", StringComparison.OrdinalIgnoreCase))
        {
            MicroJitEvaluationRunner.RunMemoryChild(args[1], int.Parse(args[2]));
            return;
        }

        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
    }
}
