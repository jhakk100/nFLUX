using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Flux.Desktop;

/// <summary>Small, non-polling form helpers for optional feature windows.</summary>
internal sealed class FeatureUi(bool english)
{
    public string T(string ko, string en) => english ? en : ko;

    public TextBlock Text(string value, double size = 13, string? color = null, bool bold = false) => new()
    {
        Text = value, FontSize = size, LineHeight = Math.Ceiling(size * 1.45), Foreground = Brush.Parse(color ?? "#ECECEF"),
        FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal, TextWrapping = TextWrapping.Wrap
    };

    public TextBlock Note(string value) => Text(value, 12, "#ACACB6");

    public Button Button(string value, string style = "subtle")
    {
        var button = new Button { Content = value };
        button.Classes.Add(style);
        return button;
    }

    public Border Card(Control child)
    {
        var card = new Border { Child = child };
        card.Classes.Add("card");
        return card;
    }

    public StackPanel Field(string name, Control control, string? note = null)
    {
        var field = new StackPanel { Spacing = 5 };
        field.Children.Add(Text(name, 12, "#C9C9D2", true));
        field.Children.Add(control);
        if (!string.IsNullOrWhiteSpace(note)) field.Children.Add(Note(note));
        return field;
    }

    public TextBox Entry(string? text = null, string? watermark = null, int maxLength = 512,
        bool multi = false, bool readOnly = false) => new()
    {
        Text = text ?? "", Watermark = watermark ?? "", MaxLength = maxLength,
        IsReadOnly = readOnly, AcceptsReturn = multi, TextWrapping = multi ? TextWrapping.Wrap : TextWrapping.NoWrap,
        MinHeight = multi ? 92 : 34, MaxHeight = multi ? 230 : 60
    };

    public static string Limited(string? message, int length = 30_000)
    {
        message ??= "";
        return message.Length <= length ? message : message[..length] + "\n…";
    }

    public async Task<bool> ConfirmAsync(Window owner, string title, string detail, string action)
    {
        var dialog = new Window
        {
            Title = title, Width = 560, Height = 310, MinWidth = 420, MinHeight = 240,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, CanResize = false
        };
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(22) };
        root.Children.Add(Text(title, 19, bold: true));
        var body = new ScrollViewer
        {
            Content = Text(detail, 13, "#C8D0DA"), Margin = new Thickness(0, 11, 0, 13)
        };
        Grid.SetRow(body, 1);
        root.Children.Add(body);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right
        };
        var cancel = Button(T("취소", "Cancel"), "ghost");
        var ok = Button(action, "primary");
        cancel.Click += (_, _) => dialog.Close(false);
        ok.Click += (_, _) => dialog.Close(true);
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        Grid.SetRow(buttons, 2);
        root.Children.Add(buttons);
        dialog.Content = root;
        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.Close(false); };
        return await dialog.ShowDialog<bool>(owner);
    }
}
