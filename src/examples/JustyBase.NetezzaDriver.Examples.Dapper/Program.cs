using JustyBase.NetezzaDriver.Examples;

// Dapper integration walkthrough. Connection settings come from the same
// environment variables as the main examples project:
//   NZ_DEV_HOST, NZ_DEV_PORT (default 5480), NZ_DEV_DB, NZ_DEV_USER,
//   NZ_DEV_PASSWORD

try
{
    await DapperWalkthrough.RunAsync();
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"FAILED: {ex.GetType().Name}: {ex.Message}");
    return 1;
}
