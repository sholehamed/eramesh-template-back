using EraMesh.Deployment;
using Microsoft.Extensions.Configuration;
using System.Runtime.InteropServices;

if (args is not ["migrate"])
{
    Console.Error.WriteLine("Usage: dotnet Migrator.dll migrate (runtime environment configuration only).");
    return 2;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};
using var terminate = OperatingSystem.IsWindows() ? null :
    PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
    {
        context.Cancel = true;
        cancellation.Cancel();
    });

try
{
    var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
    var result = await DeploymentMigrationRunner.RunAsync(configuration, cancellation.Token);
    Console.WriteLine($"Schema migration complete: Identity={result.IdentityApplied}, Media={result.MediaApplied} applied migrations.");
    return 0;
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
    Console.Error.WriteLine("Schema migration was cancelled. Do not start the application until a reviewed rerun succeeds.");
    return 130;
}
catch (Exception error)
{
    // Do not log raw provider exceptions or configuration values (may contain secrets/data).
    Console.Error.WriteLine($"Schema migration failed ({error.GetType().Name}). Application promotion must remain blocked.");
    return 1;
}
