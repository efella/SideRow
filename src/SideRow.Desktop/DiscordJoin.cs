namespace SideRow.Desktop;

/// <summary>Turns an invite that was accepted in Discord into a question. <paramref name="join"/> runs only after a click on it.</summary>
internal sealed class DiscordJoin(Confirmations confirmations, Func<bool> inRoom, Func<bool> busy, Action<string> notice, Action<string> join)
{
    internal const string Kind = "discord:";

    internal void Received(string secret)
    {
        if (!Usable(secret)) return;
        confirmations.Ask(new(Kind + secret, Text, () => { if (Usable(secret)) join(secret); }));
    }

    /// <summary>Checked again after the click, since the invite can run out while the question is open.</summary>
    private bool Usable(string secret)
    {
        if (!DiscordInviteCodec.TryValidate(secret, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())) notice(T("errors.discordInviteExpired"));
        else if (busy()) notice(T("errors.discordBusy"));
        else return true;
        return false;
    }

    private ConfirmText Text()
    {
        var leaving = inRoom();
        return new(T("confirm.joinTitle"), leaving ? T("confirm.joinBody") + "\n" + T("confirm.joinLeaves") : T("confirm.joinBody"),
            T(leaving ? "room.leaveAndJoin" : "room.joinRoom"), Code: T("confirm.discordInvite"));
    }
}
