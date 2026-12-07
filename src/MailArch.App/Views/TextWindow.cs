using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MailArch.App.Views;

/// <summary>A simple read-only text viewer for headers and message source.</summary>
public sealed class TextWindow : Window
{
    public TextWindow(string title, string text)
    {
        Title = "MailArch: " + title;
        Width = 820;
        Height = 640;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Icon = Services.AppIcon.WindowIcon;
        var box = new TextBox
        {
            Text = text,
            IsReadOnly = true,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 13,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            TextWrapping = TextWrapping.NoWrap,
            Margin = new Thickness(12),
        };
        Content = box;
    }
}
