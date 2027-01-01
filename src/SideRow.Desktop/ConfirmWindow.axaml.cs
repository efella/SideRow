using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using SideRow.Desktop.Localization;

namespace SideRow.Desktop;

/// <summary>Shows the question in <see cref="Confirmations"/>. The movie and its keys keep working behind it.</summary>
public partial class ConfirmWindow : Window
{
    /// <summary>A click that was meant for what was on screen before must not answer a question that just appeared.</summary>
    internal static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(600);

    private readonly DispatcherTimer settle = new() { Interval = Settle };

    internal event Action<bool>? Answered;

    public ConfirmWindow()
    {
        InitializeComponent();
        settle.Tick += (_, _) => { settle.Stop(); ConfirmButton.IsEnabled = true; };
        ConfirmButton.Click += (_, _) => { if (ConfirmButton.IsEnabled) Answered?.Invoke(true); };
        CancelButton.Click += (_, _) => Answered?.Invoke(false);
        Closed += (_, _) => settle.Stop();
    }

    /// <summary>Asks about something the person just clicked in <paramref name="owner"/>, which waits for the answer.</summary>
    internal static Task<bool> AskAsync(Window owner, ConfirmText text)
    {
        var window = new ConfirmWindow { ShowActivated = true };
        window.Answered += accept => window.Close(accept);
        window.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Escape) window.Close(false); };
        window.Show(text, true);
        return window.ShowDialog<bool>(owner);
    }

    internal void Show(ConfirmText text, bool different)
    {
        Root.FlowDirection = Loc.Instance.FlowDirection;
        Question.Text = text.Title;
        SiteAscii.Text = text.Site?.AsciiName is { } ascii ? T("confirm.siteAscii", ("name", ascii)) : "";
        SiteAscii.IsVisible = SiteAscii.Text.Length > 0;
        Detail.Text = text.Site?.Address ?? text.Code;
        // An address reads from left to right in every language.
        Detail.FlowDirection = text.Site != null ? FlowDirection.LeftToRight : Root.FlowDirection;
        DetailBox.IsVisible = !string.IsNullOrEmpty(Detail.Text);
        Body.Text = text.Body;
        ConfirmButton.Content = text.Confirm;
        if (!different) return;
        ConfirmButton.IsEnabled = false;
        settle.Stop();
        settle.Start();
    }
}
