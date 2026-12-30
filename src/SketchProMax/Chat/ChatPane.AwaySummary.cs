using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SketchProMax.UI;

namespace SketchProMax.Chat;

/// <summary>
/// The "While you were away" card (Chat.AwaySummary): when the user is back at the PC after a quiet stretch, the shown chat
/// gets one short card of what the jobs of every chat in this Revit finished, what ended with a problem, what is still
/// working and which Revit pop-ups were answered meanwhile. Nothing shows when nothing happened.
/// </summary>
internal sealed partial class ChatPane
{
    private void WatchAwaySummary()
    {
        AwaySummary.Back += left => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_instance == this) ShowAwaySummary(left);
        }));
    }

    private void ShowAwaySummary(DateTime left)
    {
        try
        {
            var now = DateTime.UtcNow;
            var jobs = Sessions.SelectMany(s => s.Board?.Snapshot() ?? []).ToList();
            var popups = AwaySummary.PopupsSince(left);
            // Away mode's list goes in the card; it ends by itself on the same return (Away.Watch).
            var other = Away.On ? "" : Away.Take();
            if (AwaySummary.Build(jobs, popups, other, left, now, leftForYou: AwaySummary.LeftSince(left)) is not { } text) return;
            Add(new ChatItem { Kind = "note", Name = AwaySummary.ItemName, Text = text });
            Save();
            try { Tools.ActivityLog.Note("away_summary", text); } catch (Exception) { }
        }
        catch (Exception) { /* the card is best effort */ }
    }

    private static UIElement AwaySummaryCard(ChatItem item)
    {
        var stack = new StackPanel();
        var lines = item.Text.Split('\n');
        for (var k = 0; k < lines.Length; k++)
        {
            var line = lines[k];
            if (k == 0)
            {
                var head = new DockPanel { Margin = new Thickness(0, 0, 0, ChatUi.S2) };
                var icon = ChatUi.Glyph(ChatUi.GlyphInfo, Brand.K.Muted, 12);
                icon.Margin = new Thickness(0, 1, ChatUi.S2, 0);
                DockPanel.SetDock(icon, Dock.Left);
                head.Children.Add(icon);
                head.Children.Add(Brand.Text(line, Brand.K.Text, ChatUi.SmallSize + 1, bold: true));
                stack.Children.Add(head);
            }
            else if (line.StartsWith("- ", StringComparison.Ordinal))
            {
                var text = Brand.Text("• " + line.Substring(2), Brand.K.Muted, ChatUi.SmallSize);
                text.Margin = new Thickness(ChatUi.S4, 0, 0, 1);
                stack.Children.Add(text);
            }
            else
            {
                var text = Brand.Text(line, Brand.K.Text, ChatUi.SmallSize, bold: line.EndsWith(":", StringComparison.Ordinal));
                text.Margin = new Thickness(0, ChatUi.S1, 0, 1);
                stack.Children.Add(text);
            }
        }
        var box = new Border
        {
            Child = stack, Padding = new Thickness(ChatUi.S4, ChatUi.S3, ChatUi.S4, ChatUi.S3), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(ChatUi.Radius), Margin = new Thickness(0, ChatUi.S4, 0, ChatUi.S1),
        };
        box.SetResourceReference(Border.BackgroundProperty, Brand.K.Surface);
        box.SetResourceReference(Border.BorderBrushProperty, Brand.K.Border);
        AutomationProperties.SetName(box, item.Text);
        return box;
    }
}
