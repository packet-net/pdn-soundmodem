using System.Runtime.InteropServices;
using Packet.SoundModem.OfdmFmTool;

TimeProvider time = TimeProvider.System;
ParseResult parsed = CommandLine.Parse(args);
if (parsed.Help)
{
    Console.WriteLine(Usage.Text);
    return 0;
}

if (parsed.Version)
{
    Console.WriteLine(Versions.Line());
    return 0;
}

if (parsed.Options is not { } options)
{
    Console.Error.WriteLine(StampedLog.Format(time, parsed.Error!));
    return 2;
}

if (options.Verb == Verb.Formats)
{
    Console.WriteLine(Versions.Line());
    foreach (string line in FormatsList.Text(options.Size))
    {
        Console.WriteLine(line);
    }

    return 0;
}

// Ctrl-C and SIGTERM wind the command up and a second one ends it at once; SIGHUP and SIGQUIT (a dropped ssh session) release the PTT straight away. See Stopping.
using var stopping = new Stopping(time, line => Print(StampedLog.Format(time, line)), Environment.Exit);
Console.CancelKeyPress += (_, e) => e.Cancel = stopping.Interrupt(keyboard: true);
using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => context.Cancel = stopping.Interrupt(keyboard: false));
using var hangUp = PosixSignalRegistration.Create(PosixSignal.SIGHUP, context =>
{
    context.Cancel = true;
    stopping.HangUp();
});
using var quit = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, context =>
{
    context.Cancel = true;
    stopping.HangUp();
});

return await Runner.RunAsync(options, time, stopping, Print);

// A terminal that has hung up refuses writes; the run, and the log file if there is one, carry on without it.
static void Print(string line)
{
    try
    {
        Console.WriteLine(line);
    }
    catch (IOException)
    {
    }
}
