using Avalonia.Controls;

namespace WatchTogether.Desktop;

internal sealed class ToolWork
{
    readonly Control content;
    readonly Button cancel;
    readonly ProgressBar bar;
    readonly TextBlock status;
    readonly OverlayMotion activity;
    readonly Control[] actions;
    CancellationTokenSource? current;

    internal ToolWork(Window owner, Control content, Button cancel, ProgressBar bar, TextBlock status, Control activity, params Control[] actions)
    {
        this.actions = actions;
        this.activity = new(activity);
        (this.content, this.cancel, this.bar, this.status) = (content, cancel, bar, status);
        cancel.Click += (_, _) => current?.Cancel();
        owner.Closing += (_, e) => { if (current != null) { e.Cancel = true; current.Cancel(); } };
    }

    internal void Update(string text, double value = 0)
    {
        status.Text = text;
        status.IsVisible = text.Length != 0;
        ToolTip.SetTip(status, text);
        bar.Value = value;
    }

    internal void StartMux()
    {
        foreach (var row in actions) row.IsVisible = false;
        activity.Show();
    }

    internal async Task Run(string label, Func<CancellationToken, Task> action)
    {
        if (current != null) return;
        using var cts = current = new();
        content.IsEnabled = false;
        cancel.IsEnabled = true;
        Update(label);
        try { await action(cts.Token); }
        catch (OperationCanceledException) { Update("Cancelled. Originals are unchanged."); }
        catch (Exception ex) { Update(ex.Message); }
        finally
        {
            activity.Hide();
            foreach (var row in actions) row.IsVisible = true;
            current = null;
            content.IsEnabled = true;
            cancel.IsEnabled = false;
        }
    }
}
