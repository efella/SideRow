using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace SideRow.Desktop;

/// <summary>A request that failed. <paramref name="code"/> says what could not be used, and the message is for the log.</summary>
internal sealed class SubbsException(string code, string message) : IOException(message)
{
    /// <summary>The helper itself crashed.</summary>
    internal const string Crashed = "crashed";
    internal string Code => code;
}

internal sealed class SubbsClient(ToolPair? pair)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly ConcurrentDictionary<int, Process> ActiveProcesses = new();

    internal static void TerminateAllActive()
    {
        foreach (var (pid, proc) in ActiveProcesses.ToArray())
        {
            ActiveProcesses.TryRemove(pid, out _);
            try
            {
                if (!proc.HasExited)
                {
                    End(proc);
                    proc.WaitForExit(1000);
                }
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
        }
    }

    internal static void End(Process helper)
    {
        try { helper.Kill(entireProcessTree: true); }
        // Looking for the programs it started can fail, and the helper itself has to end anyway.
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException or NotSupportedException) { if (!helper.HasExited) helper.Kill(); }
    }

    private static async Task EndLate(Process helper)
    {
        try { await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException)
        {
            try { End(helper); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        // It has ended.
        catch (InvalidOperationException) { }
    }

    // One process per operation keeps cancellation and stderr scoped to a single job.
    internal async Task<JsonElement> Request(string command, CancellationToken cancel, string? path = null, MuxJob? job = null,
        Action<double, string>? progress = null, Action<string>? warning = null, object? align = null)
    {
        cancel.ThrowIfCancellationRequested();
        var id = Guid.NewGuid().ToString("N");
        if (OperatingSystem.IsMacOS()) ToolPlatform.RequireArm64(ToolPlatform.Core);
        var info = ToolPlatform.Start(ToolPlatform.Core);
        info.RedirectStandardInput = true;
        info.StandardInputEncoding = new UTF8Encoding(false);
        using var child = Process.Start(info)!;
        ActiveProcesses[child.Id] = child;
        var errors = child.StandardError.ReadToEndAsync();
        try
        {
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { version = 1, jobId = id, command, binaries = pair, path, job, align }, Json));
            using var registration = cancel.Register(() =>
            {
                try
                {
                    // The helper ends the FFmpeg it started before it answers.
                    if (command is "mux" or "align" or "subtitles") child.StandardInput.WriteLine(JsonSerializer.Serialize(new { version = 1, jobId = id, command = "cancel" }));
                    else if (!child.HasExited) End(child);
                }
                catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
                // A mux may take longer to clean up.
                if (command is "align" or "subtitles") _ = EndLate(child);
            });
            while (await child.StandardOutput.ReadLineAsync() is { } line)
            {
                using var msg = JsonDocument.Parse(line);
                var root = msg.RootElement;
                if (root.GetProperty("version").GetInt32() != 1 || root.GetProperty("jobId").GetString() != id)
                    throw new InvalidDataException("Unexpected Subbs protocol version or job ID.");
                var data = root.GetProperty("data");
                switch (root.GetProperty("event").GetString())
                {
                    case "progress": progress?.Invoke(data.GetProperty("percent").GetDouble(), data.GetProperty("speed").GetString() ?? ""); break;
                    case "warning": warning?.Invoke(data.GetProperty("message").GetString()!); break;
                    case "completed": return data.Clone();
                    case "cancelled": throw new OperationCanceledException(cancel);
                    case "error" when data.ValueKind == JsonValueKind.Object:
                        throw new SubbsException(data.GetProperty("code").GetString()!, data.GetProperty("message").GetString()!);
                    case "error": throw new InvalidOperationException(data.GetString());
                    default: throw new InvalidDataException("Unknown Subbs event.");
                }
            }
            cancel.ThrowIfCancellationRequested();
            throw new SubbsException(SubbsException.Crashed, "Subbs closed unexpectedly. " + await errors);
        }
        finally
        {
            ActiveProcesses.TryRemove(child.Id, out _);
            try { child.StandardInput.Close(); } catch { }
            try { await child.WaitForExitAsync(); } catch { }
        }
    }
}
