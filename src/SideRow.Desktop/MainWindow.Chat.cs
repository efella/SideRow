using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using static SideRow.Desktop.TimelineSync;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private readonly RoomChatLog chatLog = new();
    private readonly ChatRateLimiter chatRateLimiter = new();
    private bool chatInputOpen;
    private long chatOverlaySignature = -1;
    private int chatOverlayCount = -1;

    private static readonly IBrush chatPillBg = Brush.Parse("#CC141418");
    private static readonly IBrush chatPillPingBg = Brush.Parse("#CC2B2318");
    private static readonly IBrush chatPillBorder = Brush.Parse("#40FFFFFF");
    private static readonly IBrush chatPillPingBorder = Brush.Parse("#80E59A38");
    private static readonly IBrush chatSenderBrush = Brush.Parse("#F0C88A");
    private static readonly IBrush chatBodyBrush = Brush.Parse("#ECEEF1");

    private void SetupRoomChat()
    {
        PopulateQuickPings(OverlayQuickPings, closeOverlay: true);
        PopulateQuickPings(InspectorQuickPings, closeOverlay: false);

        ChatSendOverlayButton.Click += (_, _) =>
        {
            SendRoomChat(ChatInputBox.Text ?? "");
            ChatInputBox.Text = "";
            CloseChatInput(restoreFocus: true);
        };
        RoomChatSend.Click += (_, _) =>
        {
            SendRoomChat(RoomChatInput.Text ?? "");
            RoomChatInput.Text = "";
            RestoreFocus();
        };

        ChatInputBox.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                SendRoomChat(ChatInputBox.Text ?? "");
                ChatInputBox.Text = "";
                CloseChatInput(restoreFocus: true);
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                ChatInputBox.Text = "";
                CloseChatInput(restoreFocus: true);
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        RoomChatInput.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                SendRoomChat(RoomChatInput.Text ?? "");
                RoomChatInput.Text = "";
                RestoreFocus();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                RestoreFocus();
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        FloatingBar.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty || e.Property == BoundsProperty)
                PlaceChatOverlay();
        };
    }

    private void PopulateQuickPings(StackPanel hostPanel, bool closeOverlay)
    {
        hostPanel.Children.Clear();
        string[] pingKeys = ["chat.pingWait", "chat.pingReady", "chat.pingHaha", "chat.pingNice"];
        foreach (var pingKey in pingKeys)
        {
            var label = Localization.Loc.Instance[pingKey];
            var btn = new Button
            {
                Content = label,
                Focusable = false,
                Padding = new Thickness(8, 3),
                FontSize = 11,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            btn.Classes.Add("ghost");
            btn.Click += (_, _) =>
            {
                SendRoomChat(label, isPing: true);
                if (closeOverlay)
                {
                    ChatInputBox.Text = "";
                    CloseChatInput(restoreFocus: true);
                }
                else
                {
                    RestoreFocus();
                }
            };
            hostPanel.Children.Add(btn);
        }
    }

    private static bool InsideInteractiveControl(object? control) => control is Visual v &&
        Avalonia.VisualTree.VisualExtensions.GetSelfAndVisualAncestors(v).Any(x =>
            x is TextBox or NumericUpDown or AutoCompleteBox or ComboBox or Menu or MenuItem or MovieChooser);

    private void OpenChatInput()
    {
        if (closed || !loaded || !Video.IsVisible || browser.IsVisible || miniPlayer || !InRoom)
            return;
        chatInputOpen = true;
        ChatInputBar.IsVisible = true;
        PlaceChatOverlay();
        ChatOverlayHost.IsVisible = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (closed || !chatInputOpen) return;
            if (OperatingSystem.IsMacOS() && OverlayWindow is { IsVisible: true } surface && !surface.IsActive)
                surface.Activate();
            ChatInputBox.Focus();
            ChatInputBox.CaretIndex = ChatInputBox.Text?.Length ?? 0;
        });
    }

    private void CloseChatInput(bool restoreFocus = true)
    {
        if (!chatInputOpen) return;
        chatInputOpen = false;
        ChatInputBar.IsVisible = false;
        RefreshChatOverlay();
        if (restoreFocus) RestoreFocus();
    }

    private void SendRoomChat(string rawText, bool isPing = false)
    {
        if (peer == null) return;
        if (epoch == "") { if (Reconnecting) Notice(Localization.Loc.Instance["room.reconnecting"]); return; }
        var text = RoomChat.SanitizeText(rawText);
        if (text.Length == 0) return;
        var nowMono = Now;
        var selfKey = string.IsNullOrEmpty(selfId) ? "self" : selfId;
        if (!chatRateLimiter.TryConsume(selfKey, nowMono))
        {
            Notice(T("chat.sendingTooFast"));
            return;
        }
        var senderName = RoomChat.SanitizeSender(prefs.DisplayName, T(host ? "room.host" : "room.guest"));
        var utcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var frame = new Frame("chat", Hash: identity, At: utcMs, Text: text, Ping: isPing, Sender: senderName);
        Send(frame);
        chatLog.Add(new ChatMessage(selfKey, senderName, text, isPing, nowMono, utcMs));
        chatOverlaySignature = -1;
        RefreshInspectorChat();
        RefreshChatOverlay();
    }

    private void HandleChatFrame(Frame f)
    {
        if (epoch == "") return;
        var senderKey = string.IsNullOrEmpty(f.FromId) ? "peer" : f.FromId;
        var nowMono = Now;
        if (!chatRateLimiter.TryConsume(senderKey, nowMono))
            return;

        var text = RoomChat.SanitizeText(f.Text);
        if (text.Length == 0) return;

        var rosterName = members.FirstOrDefault(m => m.PeerId == f.FromId)?.Name;
        var fallbackName = T(host ? "room.guest" : "room.host");
        var senderName = RoomChat.SanitizeSender(
            !string.IsNullOrWhiteSpace(f.Sender) ? f.Sender : rosterName,
            fallbackName);
        var utcMs = f.At > 0 ? f.At : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        chatLog.Add(new ChatMessage(senderKey, senderName, text, f.Ping, nowMono, utcMs));
        chatOverlaySignature = -1;

        if (host && guests.Count > 1)
        {
            var relay = f with { Text = text, Sender = senderName, At = utcMs, Actor = senderKey };
            foreach (var guestId in guests.Keys)
            {
                if (guestId != senderKey)
                    Send(relay, guestId);
            }
        }

        RefreshInspectorChat();
        RefreshChatOverlay();
    }

    private void PlaceChatOverlay()
    {
        var bottom = FloatingBar.IsVisible ? Math.Max(24, FloatingBar.Bounds.Height + 34) : 24;
        ChatOverlayHost.Margin = new Thickness(16, 0, 0, bottom);
    }

    private void RefreshInspectorChat()
    {
        var hasMessages = chatLog.Count > 0;
        RoomChatEmpty.IsVisible = !hasMessages;
        RoomChatRows.Children.Clear();
        foreach (var msg in chatLog.Messages)
        {
            var line = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = chatBodyBrush
            };
            line.Inlines!.Add(new Avalonia.Controls.Documents.Run($"{msg.SenderName}: ")
            {
                FontWeight = FontWeight.SemiBold,
                Foreground = chatSenderBrush
            });
            line.Inlines.Add(new Avalonia.Controls.Documents.Run(msg.IsPing ? $"• {msg.Text}" : msg.Text));
            RoomChatRows.Children.Add(line);
        }
        if (hasMessages)
            RoomChatScroll.ScrollToEnd();
    }

    private void RefreshChatOverlay()
    {
        if (closed) return;
        PlaceChatOverlay();

        var allowFeed = InRoom && loaded && Video.IsVisible && !miniPlayer && !browser.IsVisible && prefs.ShowRoomChatOverlay;
        var recent = allowFeed ? chatLog.RecentForOverlay(Now) : [];

        if (!allowFeed)
        {
            if (ChatFeedPanel.Children.Count > 0)
                ChatFeedPanel.Children.Clear();
            chatOverlayCount = 0;
            chatOverlaySignature = -1;
            ChatOverlayHost.IsVisible = chatInputOpen && InRoom && loaded && Video.IsVisible && !miniPlayer && !browser.IsVisible;
            return;
        }

        var sig = recent.Length > 0 ? recent[^1].ReceivedAtMs : 0;
        if (recent.Length != chatOverlayCount || sig != chatOverlaySignature)
        {
            chatOverlayCount = recent.Length;
            chatOverlaySignature = sig;
            ChatFeedPanel.Children.Clear();
            foreach (var msg in recent)
            {
                var tb = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Foreground = chatBodyBrush
                };
                tb.Inlines!.Add(new Avalonia.Controls.Documents.Run($"{msg.SenderName}: ")
                {
                    FontWeight = FontWeight.SemiBold,
                    Foreground = chatSenderBrush
                });
                tb.Inlines.Add(new Avalonia.Controls.Documents.Run(msg.IsPing ? $"• {msg.Text}" : msg.Text));
                var pill = new Border
                {
                    Background = msg.IsPing ? chatPillPingBg : chatPillBg,
                    BorderBrush = msg.IsPing ? chatPillPingBorder : chatPillBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(10, 4),
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                    MaxWidth = 340,
                    Tag = msg.ReceivedAtMs,
                    Child = tb
                };
                ChatFeedPanel.Children.Add(pill);
            }
        }

        var now = Now;
        foreach (var child in ChatFeedPanel.Children.OfType<Border>())
        {
            if (child.Tag is long receivedAt)
            {
                var age = now - receivedAt;
                child.Opacity = age <= 4500 ? 1.0 : Math.Clamp(1.0 - (age - 4500) / 1500.0, 0.0, 1.0);
            }
        }

        ChatOverlayHost.IsVisible = recent.Length > 0 || chatInputOpen;
    }

    private void TickChatOverlay()
    {
        if (chatOverlayCount > 0 || chatInputOpen || (ChatOverlayHost.IsVisible))
            RefreshChatOverlay();
    }

    private void ClearRoomChat()
    {
        chatLog.Clear();
        chatRateLimiter.Clear();
        chatInputOpen = false;
        chatOverlayCount = 0;
        chatOverlaySignature = -1;
        ChatInputBox.Text = "";
        RoomChatInput.Text = "";
        ChatInputBar.IsVisible = false;
        ChatFeedPanel.Children.Clear();
        ChatOverlayHost.IsVisible = false;
        RoomChatRows.Children.Clear();
        RoomChatEmpty.IsVisible = true;
        RoomChatPanel.IsVisible = false;
    }

    private void ToggleRoomChatOverlay()
    {
        SaveSettings(prefs with { ShowRoomChatOverlay = !prefs.ShowRoomChatOverlay });
        RefreshChatOverlay();
        Notice(prefs.ShowRoomChatOverlay ? T("chat.overlayShown") : T("chat.overlayHidden"));
    }
}
