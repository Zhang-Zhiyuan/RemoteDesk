using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class CodexWindowsLauncherTests
{
    // A legacy PATH shim, a newer VS Code extension, and a test-owned daemon.
    // No installed Codex clients, accounts, system services or network sockets.
    [Fact]
    public async Task ClosingTheProxyLeavesTheDaemonWorkingAndReconnectUsesTheSameServer()
    {
        using var fixture = new Launcher();
        await fixture.PrepareAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        using var pipe = new NamedPipeServerStream(fixture.Pipe, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var finishTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task DaemonAsync()
        {
            await pipe.WaitForConnectionAsync(deadline.Token);
            byte[] bytes = new byte[Launcher.Greeting.Length + 1];
            await pipe.ReadExactlyAsync(bytes, deadline.Token);
            Assert.Equal(Launcher.Greeting + "1", Encoding.ASCII.GetString(bytes));
            await pipe.WriteAsync("running"u8.ToArray(), deadline.Token);
            pipe.WaitForPipeDrain();
            pipe.Disconnect();
            // Progress the task only after the first SSH command has exited.
            await finishTurn.Task.WaitAsync(deadline.Token);
            await pipe.WaitForConnectionAsync(deadline.Token);
            await pipe.ReadExactlyAsync(bytes, deadline.Token);
            Assert.Equal(Launcher.Greeting + "2", Encoding.ASCII.GetString(bytes));
            await pipe.WriteAsync("complete"u8.ToArray(), deadline.Token);
            pipe.WaitForPipeDrain();
            pipe.Disconnect();
        }
        var daemon = DaemonAsync();
        Assert.Equal((0, "running"), await fixture.RunAsync("cold", Launcher.Greeting + "1"));
        finishTurn.SetResult();
        Assert.Equal((0, "complete"), await fixture.RunAsync("cold", Launcher.Greeting + "2"));
        await daemon;
        var calls = File.ReadAllLines(Path.Combine(fixture.Root, "commands.txt"));
        Assert.Single(calls, command => command.EndsWith("daemon start"));
        Assert.DoesNotContain(calls, command => command.EndsWith("daemon restart") || command.EndsWith("daemon stop"));
    }

    [Fact]
    public async Task NeverClaimsBackgroundSupportWhenTheDaemonIsUnavailable()
    {
        using var fixture = new Launcher();
        await fixture.PrepareAsync();
        foreach (string mode in new[] { "denied", "not-ready" })
            Assert.Equal((0, "RD-CODEX-STDIO/1\r\nhello"), await fixture.RunAsync(mode, Launcher.Greeting + "hello"));
        Assert.Equal((78, ""), await fixture.RunAsync("denied", "incomplete"));
    }

    private sealed class Launcher : IDisposable
    {
        public const string Greeting = "GET / HTTP/1.1\r\nUpgrade: websocket\r\n\r\n";
        public string Root { get; } = Directory.CreateTempSubdirectory("RemoteDesk Codex ").FullName;
        public string Pipe { get; } = "rd-codex-fixture-" + Guid.NewGuid().ToString("N");
        public void Dispose() => Directory.Delete(Root, recursive: true);

        private ProcessStartInfo Start(string executable)
        {
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Root,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.Environment.Clear();
            foreach (var key in new[] { "SystemRoot", "WINDIR", "COMSPEC", "PROCESSOR_ARCHITECTURE", "PATHEXT" })
                start.Environment[key] = Environment.GetEnvironmentVariable(key);
            foreach (var key in new[] { "TEMP", "TMP", "HOME", "APPDATA", "LOCALAPPDATA", "USERPROFILE", "CODEX_HOME", "PATH" })
                start.Environment[key] = Root;
            start.Environment["TEST_PIPE"] = Pipe;
            return start;
        }

        public async Task PrepareAsync()
        {
            string arch = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") == "ARM64" ? "windows-aarch64" : "windows-x86_64";
            string bin = Path.Combine(Root, ".vscode", "extensions", "openai.chatgpt-fixture", "bin", arch);
            Directory.CreateDirectory(bin);
            // The PATH shim can advertise proxy support on reconnect, but it
            // can't reach the extension's daemon. It must not start another.
            File.WriteAllText(Path.Combine(Root, "codex.cmd"),
                "@if exist ready if \"%2 %3\"==\"proxy --help\" exit /b 0\r\n" +
                "@if \"%2 %3\"==\"daemon start\" echo shim daemon start>>commands.txt\r\n" +
                "@if \"%1\"==\"-c\" (\r\n@\"%~dp0.vscode\\extensions\\openai.chatgpt-fixture\\bin\\" + arch + "\\codex.exe\" %*\r\n) else (exit /b 1)\r\n");
            File.WriteAllText(Path.Combine(Root, "Fixture.cs"), """
                using System;
                using System.IO;
                using System.IO.Pipes;
                class Fixture {
                    public static int Main(string[] args) {
                        var command = string.Join(" ", args);
                        File.AppendAllText("commands.txt", command + "\n");
                        if (command.StartsWith("-c ")) {
                            Console.OpenStandardInput().CopyTo(Console.OpenStandardOutput());
                            return 0;
                        }
                        if (command == "app-server proxy") {
                            using (var pipe = new NamedPipeClientStream(".", Environment.GetEnvironmentVariable("TEST_PIPE"), PipeDirection.InOut)) {
                                pipe.Connect(5000);
                                Console.OpenStandardInput().CopyTo(pipe);
                                pipe.CopyTo(Console.OpenStandardOutput());
                            }
                            return 0;
                        }
                        if (Console.OpenStandardInput().ReadByte() != -1) return 3;
                        Console.Out.WriteLine("probe");
                        Console.Error.WriteLine("diagnostic");
                        if (command == "app-server proxy --help") return 0;
                        if (command == "app-server daemon version") return File.Exists("ready") ? 0 : 1;
                        if (command != "app-server daemon start") return 2;
                        var mode = Environment.GetEnvironmentVariable("MODE");
                        if (mode == "cold") File.WriteAllText("ready", "yes");
                        return mode == "denied" ? 1 : 0;
                    }
                }
                """);
            string framework = Environment.Is64BitOperatingSystem ? "Framework64" : "Framework";
            string compiler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET", framework, "v4.0.30319", "csc.exe");
            var start = Start(compiler);
            start.ArgumentList.Add("/out:" + Path.Combine(bin, "codex.exe"));
            start.ArgumentList.Add("Fixture.cs");
            Assert.Equal(0, (await ExecuteAsync(start, "")).Exit);
        }

        public Task<(int Exit, string Text)> RunAsync(string mode, string input,
            [System.Runtime.CompilerServices.CallerFilePath] string source = "")
        {
            var start = Start(Path.Combine(Environment.SystemDirectory, "cmd.exe"));
            string shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            start.Environment["MODE"] = mode;
            string path = Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "src", "RemoteDesk.Codex", "launch-windows.ps1");
            string script = string.Join('\n', File.ReadAllText(path)
                .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Where(line => !line.StartsWith('#')));
            Assert.True(script.Length <= 2980, $"Windows SSH launcher grew to {script.Length} characters");
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes("function Get-AppxPackage { }\n" + script));
            start.Arguments = $"/d /s /c \"\"{shell}\" -NoProfile -NonInteractive -EncodedCommand {encoded}\"";
            Assert.True(start.Arguments.Length + start.FileName.Length + 3 < 8191);
            return ExecuteAsync(start, input);
        }

        private static async Task<(int Exit, string Text)> ExecuteAsync(ProcessStartInfo start, string input)
        {
            using var child = Process.Start(start)!;
            try
            {
                var output = child.StandardOutput.ReadToEndAsync();
                var errors = child.StandardError.ReadToEndAsync();
                await child.StandardInput.BaseStream.WriteAsync(Encoding.ASCII.GetBytes(input));
                child.StandardInput.Close();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(child.ExitCode is 0 or 78, (await errors) + (await output));
                return (child.ExitCode, await output);
            }
            finally { if (!child.HasExited) child.Kill(true); }
        }
    }
}
