using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Packet.SoundModem.Tests.Rig;

namespace Packet.SoundModem.Tests.Daemon;

/// <summary>
/// Issue #1099, on the daemon itself: keyed through a fake rigctld, with its audio output a pipe
/// nothing reads, so the transmitter is stuck in the write with the PTT on.
/// </summary>
public sealed class DaemonUnkeyProcessTests : IDisposable
{
    /// <summary>Only turns a hang into a failure: nothing passes or fails on how long it took.</summary>
    private static readonly TimeSpan HangAfter = TimeSpan.FromSeconds(120);

    private readonly string _dir = Directory.CreateTempSubdirectory("pdnsm-unkey").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>A UI frame from N0CALL to TEST, in KISS.</summary>
    private static byte[] Frame() =>
    [
        0xC0, 0x00,
        .. "TEST  "u8.ToArray().Select(c => (byte)(c << 1)), 0x60,
        .. "N0CALL"u8.ToArray().Select(c => (byte)(c << 1)), 0x61,
        0x03, 0xF0,
        .. Enumerable.Repeat((byte)'U', 200),
        0xC0,
    ];

    [Theory]
    [InlineData("HUP")]
    [InlineData("TERM")]
    public async Task A_Signal_With_The_Audio_Output_Blocked_Releases_The_Ptt(string signal)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "named pipes and signals");
        CancellationToken test = TestContext.Current.CancellationToken;
        await using var rig = new FakeRigctld();
        var keyed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unkeyed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Received += command =>
        {
            if (command == "T 1")
            {
                keyed.TrySetResult();
            }
            else if (command == "T 0" && keyed.Task.IsCompleted)
            {
                unkeyed.TrySetResult();
            }
        };

        int kiss = FreePort();
        string output = Path.Combine(_dir, "out");
        string config = Path.Combine(_dir, "soundmodem.json");
        File.WriteAllText(config, $$"""
            {
              "device": "pipe:{{Path.Combine(_dir, "in")}},{{output}},48000",
              "bind": "127.0.0.1",
              "kissPort": {{kiss}},
              "rig": { "rigctld": "127.0.0.1:{{rig.Endpoint.Port}}" },
              "ptt": { "type": "rigctld" },
              "modems": [ { "subChannel": 0, "mode": "afsk1200" } ]
            }
            """);

        var info = new ProcessStartInfo(UsageTests.DotnetHost())
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "pdn-soundmodem.dll"));
        info.ArgumentList.Add("--config");
        info.ArgumentList.Add(config);
        info.Environment["STATE_DIRECTORY"] = _dir;

        var said = new StringBuilder();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var daemon = new Process { StartInfo = info };
        void Heard(object sender, DataReceivedEventArgs e)
        {
            lock (said)
            {
                said.AppendLine(e.Data);
            }

            // The last line of start-up: the KISS port, the rig and the transmitter are up.
            if (e.Data?.StartsWith("tx test: ready", StringComparison.Ordinal) == true)
            {
                ready.TrySetResult();
            }
        }

        daemon.OutputDataReceived += Heard;
        daemon.ErrorDataReceived += Heard;
        daemon.Start();
        daemon.BeginOutputReadLine();
        daemon.BeginErrorReadLine();
        Task exited = daemon.WaitForExitAsync(test);

        // The daemon ending first is a failure at once, not a wait for the hang guard.
        async Task Reached(Task signalled, string what)
        {
            await Task.WhenAny(signalled, exited).WaitAsync(HangAfter, test);
            lock (said)
            {
                signalled.IsCompleted.Should().BeTrue($"{what}; the daemon said:\n{said}");
            }
        }

        Task draining = Task.CompletedTask;
        try
        {
            await Reached(ready.Task, "the daemon should start");
            using var host = new TcpClient();
            await host.ConnectAsync(IPAddress.Loopback, kiss, test);
            await host.GetStream().WriteAsync(Frame(), test);
            await Reached(keyed.Task, "the frame should key the radio");

            using (Process kill = Process.Start("kill", [$"-{signal}", $"{daemon.Id}"]))
            {
                await kill.WaitForExitAsync(test);
            }

            await Reached(unkeyed.Task, $"SIG{signal} should release the PTT");

            // Read the output now, so the blocked write ends and the daemon can finish stopping.
            draining = Task.Run(
                async () =>
                {
                    await using var pipe = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    await pipe.CopyToAsync(Stream.Null, test);
                },
                test);
            await exited.WaitAsync(HangAfter, test);
            rig.Ptt.Should().BeFalse();
        }
        finally
        {
            if (!daemon.HasExited)
            {
                daemon.Kill(entireProcessTree: true);
                await daemon.WaitForExitAsync(CancellationToken.None);
            }

            await draining.WaitAsync(HangAfter, CancellationToken.None);
        }
    }
}
