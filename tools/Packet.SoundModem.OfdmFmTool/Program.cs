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

// Arrow keys and a status line for tone, at a terminal only; every line then goes through it so as not to run into the status line.
ConsoleToneTerminal? terminal = options.Verb == Verb.Tone ? ConsoleToneTerminal.TryOpen(time) : null;

// A status display in place of the scrolling log, at a terminal only.
LiveScreen? live = options.Live ? LiveScreen.TryOpen(options, time) : null;
Action<string> print = live is not null ? live.Line : terminal is null ? Print : terminal.Line;
if (options.Live && live is null)
{
    print(StampedLog.Format(time, "--live ignored: not a terminal"));
}


// Ctrl-C and SIGTERM wind the command up and a second one ends it at once; SIGHUP and SIGQUIT (a dropped ssh session) release the PTT straight away, as does Ctrl-Z, which does not suspend. See Stopping.
using var stopping = new Stopping(time, line => print(StampedLog.Format(time, line)), Environment.Exit);
Console.CancelKeyPress += (_, e) => e.Cancel = Interrupt(keyboard: true);
using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => context.Cancel = Interrupt(keyboard: false));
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
using var suspend = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTSTP, context =>
{
    context.Cancel = true;
    stopping.Suspend();
});

return await Runner.RunAsync(options, time, stopping, print, terminal: terminal, live: live);

// The second request ends the process here: the PTT has been released, so the terminal is given back.
bool Interrupt(bool keyboard)
{
    bool windingUp = stopping.Interrupt(keyboard);
    if (!windingUp)
    {
        live?.Close();
    }

    return windingUp;
}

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
