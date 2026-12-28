using BenchmarkDotNet.Running;
using JustyBase.NetezzaDriver.Benchmarks;

if (args.Contains("--pool-soak"))
{
    return await PoolSoak.RunAsync(args);
}

if (args.Contains("--live-profile"))
{
    await LiveProfile.RunAsync(args);
    return 0;
}

BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
return 0;
