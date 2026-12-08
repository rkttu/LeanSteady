#!/usr/bin/env -S dotnet --
#:property TargetFramework=net10.0
#:property PublishAot=false
#:project ../src/Unkernel.Sdk/Unkernel.Sdk.csproj

using System.Runtime.InteropServices;
using Unkernel.Sdk;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
using var console = Console.OpenStandardError();
string artifacts = args.Length == 0 ? ".artifacts" : args[0];
await UnkernelDiagnostics.VerifyAsync(artifacts, console, Console.Error.WriteLine, timeout.Token);
Console.WriteLine($"UNKERNEL_SDK_OK ({RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture})");
