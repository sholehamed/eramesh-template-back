using EraMesh.Deployment;
using Microsoft.Extensions.Configuration;
using System.Runtime.InteropServices;

if (args is not ["migrate" or "bootstrap"])
{
    Console.Error.WriteLine("Usage: dotnet Migrator.dll migrate|bootstrap (runtime environment configuration only).");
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
    var bootstrap = args[0] == "bootstrap";
    var result = bootstrap
        ? await DeploymentMigrationRunner.BootstrapAsync(configuration, cancellation.Token)
        : await DeploymentMigrationRunner.RunAsync(configuration, cancellation.Token);
    Console.WriteLine($"{(bootstrap ? "Schema and core seed" : "Schema migration")} complete: Identity={result.IdentityApplied}, Media={result.MediaApplied} applied migrations; Hangfire prepared; configured BFF schema prepared.");
    return 0;
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
    Console.Error.WriteLine("Deployment job was cancelled. Do not start the application until a reviewed rerun succeeds.");
    return 130;
}
catch (Exception error)
{
    // Do not log raw provider exceptions or configuration values (may contain secrets/data).
    Console.Error.WriteLine($"Deployment job failed ({error.GetType().Name}). Application promotion must remain blocked.");
    return 1;
}
