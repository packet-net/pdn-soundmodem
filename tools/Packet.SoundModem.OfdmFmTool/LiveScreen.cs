using System.Text;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>
/// Draws a <see cref="LiveView"/> in place on a terminal. Until <see cref="Open"/> and after <see cref="Close"/> it prints the log's lines as they come, as without <c>--live</c>.
/// </summary>
/// <remarks>
/// It draws from a timer of its own, so a slow terminal holds up neither the station nor the PTT. It uses the terminal's alternate screen: closing it puts back what was there, then prints the last view once.
/// </remarks>
internal sealed class LiveScreen(LiveView view, Action<string> write, Func<(int Width, int Height)> size, bool colour, bool typing, TimeProvider time, TimeSpan closeWait)
{
    internal static readonly TimeSpan Refresh = TimeSpan.FromMilliseconds(200);

    /// <summary>How long a close waits for a terminal that has stopped taking output.</summary>
    private static readonly TimeSpan CloseWait = TimeSpan.FromMilliseconds(250);

    private readonly Lock _gate = new();
    private ITimer? _timer;
    private volatile bool _open;
    private bool _finished;
    private string[] _drawn = [];
    private (int Width, int Height) _size;

    public LiveView View => view;

    /// <summary>The screen on this process's terminal, or null when stdout is not one.</summary>
    public static LiveScreen? TryOpen(ToolOptions options, TimeProvider time)
    {
        if (Console.IsOutputRedirected)
        {
            return null;
        }

        bool typing = options.Verb == Verb.Call && options.Get is null && !Console.IsInputRedirected;
        bool colour = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));
        return new LiveScreen(new LiveView(options.Call, options.To, time), Console.Write, ConsoleSize, colour, typing, time, CloseWait);
    }

    /// <summary>Takes the terminal over and starts drawing.</summary>
    public void Open()
    {
        lock (_gate)
        {
            if (_open || _finished)
            {
                return;
            }

            _open = true;
            Out("\e[?1049h" + (typing ? "" : "\e[?25l"));
            Draw(full: true);
            _timer = time.CreateTimer(_ => Tick(), null, Refresh, Refresh);
        }
    }

    /// <summary>Gives the terminal back as it was and prints the last view on it, as far as the terminal lets it: a stalled one is left behind after the wait given. Safe from any thread, any number of times.</summary>
    public void Close()
    {
        var closing = new Thread(Restore) { IsBackground = true, Name = "screen-close" };
        closing.Start();
        closing.Join(closeWait);
    }

    private void Restore()
    {
        lock (_gate)
        {
            _finished = true;
            if (!_open)
            {
                return;
            }

            _open = false;
            _timer?.Dispose();
            Out("\e[0m\e[?25h\e[?1049l" + string.Concat(view.Render(Fit(ReadSize()).Width, colour).Select(row => row + "\n")));
        }
    }

    /// <summary>A line of the log.</summary>
    public void Line(string line)
    {
        lock (_gate)
        {
            if (_open)
            {
                view.Line(line);
            }
            else
            {
                Out(line + "\n");
            }
        }
    }

    /// <summary>A line of the log that the view already shows in its own way.</summary>
    public void RoutineLine(string line)
    {
        if (!_open)
        {
            Line(line);
        }
    }

    /// <summary>The keyboard, for a call: each line entered moves up into the log lines and leaves the typing row clear again.</summary>
    public TextReader Input(TextReader keyboard) => typing ? new Typing(this, keyboard) : keyboard;

    private void Tick()
    {
        // A draw stuck in the terminal is not queued up behind.
        if (_gate.TryEnter())
        {
            try
            {
                if (_open)
                {
                    Draw(full: false);
                }
            }
            finally
            {
                _gate.Exit();
            }
        }
    }

    private void Entered(string? line)
    {
        lock (_gate)
        {
            if (_open)
            {
                if (line is not null)
                {
                    view.Line(StampedLog.Format(time, "> " + line));
                }

                Draw(full: true);
            }
        }
    }

    private void Draw(bool full)
    {
        (int Width, int Height) now = ReadSize();
        full |= now != _size;
        _size = now;
        (int width, int height) = Fit(now);
        string[] rows = view.Render(width, colour);
        int most = Math.Min(rows.Length, typing ? height - 1 : height);
        var frame = new StringBuilder();
        for (int i = 0; i < most; i++)
        {
            if (full || rows[i] != _drawn[i])
            {
                frame.Append($"\e[{i + 1};1H{rows[i]}\e[K");
            }
        }

        _drawn = rows;
        if (full)
        {
            Out("\e[2J" + frame + (typing ? $"\e[{most + 1};1H> " : ""));
        }
        else if (frame.Length > 0)
        {
            // What is being typed stays where it is.
            Out(typing ? "\e7" + frame + "\e8" : frame.ToString());
        }
    }

    // One column short of the width: a full last column leaves some terminals about to wrap.
    private static (int Width, int Height) Fit((int Width, int Height) size) => (Math.Max(1, size.Width - 1), Math.Max(1, size.Height));

    private (int Width, int Height) ReadSize()
    {
        try
        {
            (int width, int height) = size();
            return width > 0 && height > 0 ? (width, height) : (80, 24);
        }
        catch (IOException)
        {
            return (80, 24);
        }
    }

    private static (int Width, int Height) ConsoleSize() => (Console.WindowWidth, Console.WindowHeight);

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

    private sealed class Typing(LiveScreen screen, TextReader keyboard) : TextReader
    {
        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            string? line = await keyboard.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            screen.Entered(line);
            return line;
        }
    }
}
