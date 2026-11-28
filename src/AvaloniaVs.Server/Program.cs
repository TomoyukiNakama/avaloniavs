using AvaloniaVs.Server;

// The protocol owns stdout: anything else written there would corrupt it. Diagnostics go to stderr.
var input = Console.OpenStandardInput();
var output = Console.OpenStandardOutput();
Console.SetOut(Console.Error);

if (args.Contains("--version"))
{
    Console.Error.WriteLine(typeof(LspServer).Assembly.GetName().Version);
    return 0;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

try
{
    await new LspServer(input, output).RunAsync(cts.Token);
}
catch (OperationCanceledException)
{
}
return 0;
