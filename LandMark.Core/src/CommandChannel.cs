using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace LandMark;

/// <summary>A request sent to the running LandMark.</summary>
public sealed class CommandRequest
{
    /// <summary>apply-layout, reapply, cycle-stack, hide-stack, pause, resume, toggle-pause, status, minimize-all, restore-all, close-clients, …</summary>
    public string Command { get; set; } = "";
    public string? Layout { get; set; }
    /// <summary>Character names, for close-clients (Macro Deck only; not on the command line).</summary>
    public List<string>? Characters { get; set; }
    /// <summary>When true, LandMark shows a notification if the command fails (used by command-line copies).</summary>
    public bool Notify { get; set; }
}

/// <summary>LandMark's answer, including its current state.</summary>
public sealed class CommandResponse
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    public string Version { get; set; } = "";
    public string ActiveLayout { get; set; } = "";
    public bool Paused { get; set; }
    public List<string> Layouts { get; set; } = new();
    public int RunningClients { get; set; }
    /// <summary>active (all in front), partial, inactive (all minimized), or none.</summary>
    public string ClientState { get; set; } = "";
    public int ClientsInFront { get; set; }
    public int ClientsBehind { get; set; }
    public int ClientsMinimized { get; set; }
    /// <summary>Every character LandMark knows, in its list order (for the Macro Deck character checklist).</summary>
    public List<string> Characters { get; set; } = new();
    /// <summary>Characters whose clients are running and logged in right now.</summary>
    public List<string> RunningCharacters { get; set; } = new();
    /// <summary>What Hide Current Stack would hide right now: stack, client or none (empty before LandMark 0.5.0).</summary>
    public string StackTarget { get; set; } = "";
}

/// <summary>
/// A private local connection (a named pipe) that only programs running as the same user can reach (a Unix domain socket on macOS).
/// One JSON request line in, one JSON response line out, per connection.
/// </summary>
public static class CommandChannel
{
    public static string PipeName => "LandMark.Command." + Environment.UserName + PipeSuffix;

    /// <summary>Added to the pipe name (the developer demo mode uses its own pipe, apart from a running LandMark).</summary>
    public static string PipeSuffix { get; set; } = "";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly UTF8Encoding Utf8 = new(false);
    private const int MaxRequestLength = 4096;

    // ───────────────────────────── Server (the running LandMark) ─────────────────────────────

    public static void StartServer(Func<CommandRequest, CommandResponse> handler, CancellationToken token)
    {
        _ = Task.Run(() => ServeAsync(handler, token));
    }

    private static async Task ServeAsync(Func<CommandRequest, CommandResponse> handler, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = new NamedPipeServerStream(PipeName, PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            }
            catch (Exception ex)
            {
                Log.Write(ex);
                try { await Task.Delay(2000, token); } catch { return; }
                continue;
            }

            try
            {
                await server.WaitForConnectionAsync(token);
            }
            catch
            {
                server.Dispose();
                if (token.IsCancellationRequested) return;
                continue;
            }

            _ = Task.Run(() => HandleAsync(server, handler, token));
        }
    }

    private static async Task HandleAsync(NamedPipeServerStream stream, Func<CommandRequest, CommandResponse> handler, CancellationToken token)
    {
        using (stream)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                using var reader = new StreamReader(stream, Utf8, false, 1024, leaveOpen: true);
                var line = await reader.ReadLineAsync(cts.Token);

                CommandResponse response;
                if (string.IsNullOrWhiteSpace(line) || line.Length > MaxRequestLength)
                {
                    response = new CommandResponse { Ok = false, Message = "LandMark received an empty or oversized request." };
                }
                else
                {
                    CommandRequest? request = null;
                    try { request = JsonSerializer.Deserialize<CommandRequest>(line, Json); } catch { }
                    response = request == null
                        ? new CommandResponse { Ok = false, Message = "LandMark couldn't read the request." }
                        : handler(request);
                }

                using var writer = new StreamWriter(stream, Utf8, 1024, leaveOpen: true) { AutoFlush = true };
                await writer.WriteLineAsync(JsonSerializer.Serialize(response, Json).AsMemory(), cts.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                // The 10 s limit: the caller sent nothing, or LandMark was too busy to answer in time. One line, no stack.
                Log.Write("A command request timed out after 10 s.");
            }
            catch (IOException ex)
            {
                // The caller hung up before reading the answer (it gives up after its own timeout).
                Log.Write($"A command caller disconnected before the answer: {ex.Message}");
            }
            catch (Exception ex)
            {
                Log.Write(ex);
            }
        }
    }

    // ───────────────────────────── Client (a command-line copy of LandMark) ─────────────────────────────

    /// <summary>Sends a request to the running LandMark. Returns null if it isn't reachable.</summary>
    public static CommandResponse? Send(CommandRequest request, int timeoutMs = 3000)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            client.Connect(timeoutMs);
            using var writer = new StreamWriter(client, Utf8, 1024, leaveOpen: true) { AutoFlush = true };
            writer.WriteLine(JsonSerializer.Serialize(request, Json));
            using var reader = new StreamReader(client, Utf8, false, 1024, leaveOpen: true);
            var read = reader.ReadLineAsync();
            if (!read.Wait(timeoutMs * 3) || string.IsNullOrWhiteSpace(read.Result)) return null;
            return JsonSerializer.Deserialize<CommandResponse>(read.Result, Json);
        }
        catch
        {
            return null;
        }
    }

    // ───────────────────────────── Command-line parsing ─────────────────────────────

    /// <summary>
    /// Reads a command from the command line, or returns null if there isn't one. Accepts
    /// --apply-layout "Name" (also --apply-layout=Name, --layout, --profile), --reapply,
    /// --pause, --resume, --toggle-pause, --hide-all, --show-all, --toggle-clients, --cycle-stack,
    /// --hide-stack and --exit (used by Setup to close LandMark). --minimize-all and --restore-all are the older names for
    /// --hide-all and --show-all and keep working.
    /// </summary>
    public static CommandRequest? Parse(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            var key = arg;
            string? inline = null;
            int eq = arg.IndexOf('=');
            if (arg.StartsWith("--", StringComparison.Ordinal) && eq > 2)
            {
                key = arg[..eq];
                inline = arg[(eq + 1)..];
            }

            switch (key.ToLowerInvariant())
            {
                case "--apply-layout":
                case "--layout":
                case "--profile":
                    var name = inline ?? (i + 1 < args.Length ? args[i + 1] : null);
                    return new CommandRequest { Command = "apply-layout", Layout = name?.Trim().Trim('"') };
                case "--reapply":
                    return new CommandRequest { Command = "reapply" };
                case "--pause":
                    return new CommandRequest { Command = "pause" };
                case "--resume":
                    return new CommandRequest { Command = "resume" };
                case "--toggle-pause":
                    return new CommandRequest { Command = "toggle-pause" };
                case "--exit":
                    return new CommandRequest { Command = "exit" };
                case "--hide-all":
                case "--minimize-all":
                    return new CommandRequest { Command = "minimize-all" };
                case "--show-all":
                case "--restore-all":
                    return new CommandRequest { Command = "restore-all" };
                case "--toggle-clients":
                    return new CommandRequest { Command = "toggle-clients" };
                case "--cycle-stack":
                    return new CommandRequest { Command = "cycle-stack" };
                case "--hide-stack":
                    return new CommandRequest { Command = "hide-stack" };
            }
        }
        return null;
    }
}
