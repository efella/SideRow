using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private readonly Confirmations confirmations = new();
    private ConfirmWindow? confirmWindow;

    private void SetupConfirm()
    {
        confirmations.Changed += ShowConfirmation;
        PropertyChanged += (_, e) => { if (e.Property == WindowStateProperty) ShowConfirmation(false); };
        Activated += RaiseConfirmation;
        Deactivated += RaiseConfirmation;
    }

    private void ShowConfirmation(bool different)
    {
        // A question for a minimized window waits until the window is back.
        if (closed || confirmations.Current is not { } request || WindowState == WindowState.Minimized)
        {
            var old = confirmWindow;
            confirmWindow = null;
            old?.Close();
            return;
        }
        if (confirmWindow is { } open) { open.Show(request.Text(), different); return; }

        var window = confirmWindow = new ConfirmWindow();
        window.Answered += accept => AnswerConfirmation(window, accept);
        window.Closed += (_, _) =>
        {
            if (window != confirmWindow) return;
            confirmWindow = null;
            if (!closed && confirmations.Current is { } open) confirmations.Answer(open, false);
        };
        window.Activated += RaiseConfirmation;
        window.Deactivated += RaiseConfirmation;
        window.AddHandler(KeyDownEvent, (sender, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; AnswerConfirmation(window, false); }
            // After a click on the question its window has the keyboard. Space still pauses the movie.
            else OnShortcut(sender, e);
        }, RoutingStrategies.Tunnel);
        window.AddHandler(KeyUpEvent, ReleaseKey, RoutingStrategies.Tunnel, true);
        window.Show(request.Text(), true);
        window.Show(this);
        RaiseConfirmation(null, EventArgs.Empty);
    }

    private void AnswerConfirmation(ConfirmWindow window, bool accept)
    {
        if (closed || window != confirmWindow || confirmations.Current is not { } request) return;
        confirmations.Answer(request, accept);
        RestoreFocus();
    }

    /// <summary>The overlay above the video is a window too. A click on it would cover the question.</summary>
    private void RaiseConfirmation(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (!closed && confirmWindow is { } window)
            window.Topmost = Topmost || IsActive || window.IsActive || OverlayWindow?.IsActive == true;
    });

    /// <summary>For a question that started with this person's own click in another program.</summary>
    private void ComeForward()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }
}
