using System.Runtime.InteropServices;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>
/// <see cref="IToneTerminal"/> on the real console. Every other line goes through <see cref="Line"/>, so that it does not run into the status line.
/// </summary>
/// <remarks>
/// The console is read only while this process is in the terminal's foreground: a background process that reads it is stopped by the kernel, with the radio still keyed. Nor is the status line
/// drawn from the background, over whatever has the terminal.
/// </remarks>
internal sealed class ConsoleToneTerminal(Action<string> write, Func<ConsoleKey?> poll, Func<bool> foreground, TimeProvider time) : IToneTerminal
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);

    private readonly Lock _gate = new();
    private string _status = "";

    /// <summary>The terminal of this process, or null when stdin or stdout is not one, or the process is in the background.</summary>
    public static ConsoleToneTerminal? TryOpen(TimeProvider time)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected || !InForeground())
        {
            return null;
        }

        return new ConsoleToneTerminal(Console.Write, ReadConsole, InForeground, time);
    }

    public void Discard()
    {
        while (poll() is not null)
        {
        }
    }

    public async Task<ToneKey> ReadAsync(CancellationToken cancel)
    {
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            switch (poll())
            {
                case ConsoleKey.UpArrow:
                    return ToneKey.Up;
                case ConsoleKey.DownArrow:
                    return ToneKey.Down;
                case ConsoleKey.LeftArrow:
                    return ToneKey.Left;
                case ConsoleKey.RightArrow:
                    return ToneKey.Right;
                case null:
                    await Task.Delay(Poll, time, cancel);
                    break;
            }
        }
    }

    public void Status(string text)
    {
        lock (_gate)
        {
            if (text != _status && foreground())
            {
                Out("\r" + text.PadRight(_status.Length));
                _status = text;
            }
        }
    }

    public void ClearStatus()
    {
        lock (_gate)
        {
            if (_status.Length > 0 && foreground())
            {
                Out(Blank());
            }

            _status = "";
        }
    }

    /// <summary>Prints an ordinary line, above the status line if there is one.</summary>
    public void Line(string line)
    {
        lock (_gate)
        {
            string status = foreground() ? _status : "";
            Out((status.Length > 0 ? Blank() : "") + line + "\n" + status);
        }
    }

    private string Blank() => "\r" + new string(' ', _status.Length) + "\r";

    // A terminal that has hung up refuses writes; the run carries on without it.
    private void Out(string text)
    {
        try
        {
            write(text);
        }
        catch (IOException)
        {
        }
    }

    private static ConsoleKey? ReadConsole() => InForeground() && Console.KeyAvailable ? Console.ReadKey(intercept: true).Key : null;

    private static bool InForeground()
    {
        if (!OperatingSystem.IsLinux())
        {
            return true;
        }

        try
        {
            return tcgetpgrp(0) == getpgrp();
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [DllImport("libc")]
    private static extern int tcgetpgrp(int fd);

    [DllImport("libc")]
    private static extern int getpgrp();
}
