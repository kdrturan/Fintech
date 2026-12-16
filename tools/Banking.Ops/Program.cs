using Banking.Ops;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, pressed) =>
{
    pressed.Cancel = true;
    cancellation.Cancel();
};

return await OpsCommands.RunAsync(args, Environment.GetEnvironmentVariable, Console.Out, cancellation.Token);

/// <summary>Internal: since it migrates the modules' tables this project sees ASP.NET Core, which would make it public.</summary>
internal sealed partial class Program;
