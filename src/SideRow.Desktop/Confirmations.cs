namespace SideRow.Desktop;

/// <summary>What the window shows. It is built each time, so it follows a change of language.</summary>
/// <param name="Code">Shown in place of a room code.</param>
/// <param name="Site">The site to name, with its full address below.</param>
internal sealed record ConfirmText(string Title, string Body, string Confirm, string? Code = null, WebSite? Site = null);

/// <param name="Key">The kind of question and what it is about. Two requests with the same key are the same question.</param>
internal sealed record ConfirmRequest(string Key, Func<ConfirmText> Text, Action Accept, Action? Decline = null);

/// <summary>
/// The one question about something that started outside this copy of SideRow, such as a Discord invite or a web
/// address that someone else opened. What it asks about runs only from <see cref="Answer"/>.
/// </summary>
internal sealed class Confirmations
{
    internal ConfirmRequest? Current { get; private set; }

    /// <summary>The value is true when the window now shows a different question.</summary>
    internal event Action<bool>? Changed;

    /// <summary>Takes the place of a question that is still open. That one counts as not answered.</summary>
    internal void Ask(ConfirmRequest request)
    {
        var different = Current?.Key != request.Key;
        Current = request;
        Changed?.Invoke(different);
    }

    /// <summary>Does nothing when another question has taken the place of this one.</summary>
    internal void Answer(ConfirmRequest request, bool accept)
    {
        if (!ReferenceEquals(Current, request)) return;
        Current = null;
        Changed?.Invoke(true);
        if (accept) request.Accept();
        else request.Decline?.Invoke();
    }

    /// <summary>Takes a question of this kind back without an answer.</summary>
    internal void Withdraw(string kind)
    {
        if (Current?.Key.StartsWith(kind, StringComparison.Ordinal) != true) return;
        Current = null;
        Changed?.Invoke(true);
    }
}
