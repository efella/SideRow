using System.Text.Json;

namespace SideRow.Desktop;

/// <summary>
/// Downloads that stopped before the end. The room engine finds and deletes them, because it knows which files it
/// wrote and which ones a download is using. It doesn't need a room for that.
/// </summary>
internal static class PartialDownloads
{
    /// <summary>Newer ones are left out of the list, since someone may be about to continue them.</summary>
    internal const int UnusedDays = 7;

    internal sealed record Item(string Folder, string[] Files, long Size, long Modified);
    private sealed record Answer(Item[]? Found = null, long Freed = 0, string? Error = null);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static async Task<Item[]> FindUnusedAsync(string[] roots) =>
        (await AskAsync(new { op = "partials", action = "list", roots, unusedDays = UnusedDays })).Found ??
            throw new IOException("The engine did not list the partial downloads.");

    /// <returns>What to tell the person.</returns>
    internal static async Task<string> DeleteAsync(string[] files)
    {
        try
        {
            var answer = await AskAsync(new { op = "partials", action = "delete", files });
            if (answer.Error == null) return T("transfer.partialDeleted", ("size", ReceivedStorage.FormatSize(answer.Freed)));
            if (answer.Error == "busy") return T("transfer.partialBusy");
            AppLog.Write("Downloads", $"Could not delete a partial download. {answer.Error}");
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or BadImageFormatException or DllNotFoundException)
        {
            AppLog.Write("Downloads", $"Could not delete a partial download. {ex.Message}");
        }
        return T("transfer.partialFailed");
    }

    private static Task<Answer> AskAsync(object command) => Task.Run(async () =>
    {
        var done = new TaskCompletionSource<Answer>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var engine = new PeerEngine(json =>
        {
            var message = JsonSerializer.Deserialize<JsonElement>(json);
            if (message.GetProperty("event").GetString() == "partials")
                done.TrySetResult(message.GetProperty("value").Deserialize<Answer>(Json)!);
            else done.TrySetException(new IOException("The room engine stopped."));
        });
        if (!engine.Send(JsonSerializer.SerializeToUtf8Bytes(command, Json))) throw new IOException("The room engine stopped.");
        return await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
    });
}
