using BenchmarkDotNet.Running;
using JustyBase.NetezzaDriver.Benchmarks;

if (args.Contains("--live-profile"))
{
    await LiveProfile.RunAsync(args);
    return;
}

BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
