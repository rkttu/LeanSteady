#!/usr/bin/env -S dotnet --
#:property TargetFramework=net10.0
#:property PublishAot=false
#:project ../src/LeanSteady.Sdk/LeanSteady.Sdk.csproj

using System.Text;
using LeanSteady.Sdk;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
string artifacts = args.Length == 0 ? ".artifacts" : args[0];
await using var kernel = await LeanSteadyKernel.CompileAsync(artifacts, cancellationToken: timeout.Token);
await using var linux = await kernel.BootAsync(enableNetwork: true, cancellationToken: timeout.Token);
using var output = new MemoryStream();
using var error = Console.OpenStandardError();
int exit = await linux.RunAsync("/bin/busybox", ["wget", "-qO-", "-T", "15", "http://www.example.com/"],
    standardOutput: output, standardError: error, cancellationToken: timeout.Token);
if (exit != 0)
{
    throw new InvalidOperationException($"Guest wget exited with code {exit}.");
}

string html = Encoding.UTF8.GetString(output.ToArray());
const string title = "<title>Example Domain</title>";
int start = html.IndexOf(title, StringComparison.OrdinalIgnoreCase);
if (start < 0)
{
    throw new InvalidOperationException("The guest response did not contain the Example Domain title.");
}

Console.WriteLine(html.Substring(start, title.Length));
