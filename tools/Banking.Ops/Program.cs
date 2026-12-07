using Banking.Ops;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, pressed) =>
{
    pressed.Cancel = true;
    cancellation.Cancel();
};

return await OpsCommands.RunAsync(args, Environment.GetEnvironmentVariable, Console.Out, cancellation.Token);
