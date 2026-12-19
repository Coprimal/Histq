// Help › About Histq. Ported from HistqApp.swift at d4ecc67 (showAbout and aboutCredits, 1266-1284): the app's name and
// version, then the credits: the one-line description, "Licensed under GPL-3.0" and the website link. Windows
// deviations: a ContentDialog in place of the standard About panel; the description says Windows where the Mac's says
// macOS; the version is the assembly's informational version without its +commit suffix (as the window's footer); the
// link opens through BrowserLaunch; an Updates line (the version, the updater's state and a Check button, or "Updates
// are off in this build.") follows the version; a "Third-party notices" expander shows the embedded notices file
// (Terminal/Assets/THIRD-PARTY-NOTICES.txt: the app's notices, Velopack's, the .NET and Windows App SDK runtimes'),
// read off the UI thread.
using System.Reflection;
using Histq.App.Settings;
using Histq.App.Support;
using Histq.App.Updates;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Shell.Dialogs;

/// <summary>The About Histq dialog (HistqApp.swift showAbout at d4ecc67) with the third-party notices. UI thread.</summary>
internal sealed partial class AboutDialog : ContentDialog
{
    private const string Website = "https://histq.coprimal.dev";

    /// <summary>The notices' embedded resource (Histq.App.csproj's LogicalName).</summary>
    private const string NoticesResource = "Histq.Terminal.THIRD-PARTY-NOTICES.txt";

    private AboutDialog(XamlRoot root)
    {
        XamlRoot = root;
        if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object? style) && style is Style dialogStyle)
            Style = dialogStyle;
        Resources["ContentDialogMaxWidth"] = 640d;
        Title = "About Histq";
        CloseButtonText = "Close";
        DefaultButton = ContentDialogButton.Close;
        AutomationProperties.SetName(this, "About Histq");

        string version = (typeof(AboutDialog).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion ?? "0.0.0").Split('+')[0];
        var panel = new StackPanel { Spacing = 8, MinWidth = 440 };
        panel.Children.Add(new TextBlock { Text = "Histq", FontSize = 20, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock
        {
            Text = "Version " + version,
            Foreground = SettingsRows.Secondary,
            IsTextSelectionEnabled = true,
        });
        AddUpdatesLine(panel, version);
        panel.Children.Add(new TextBlock
        {
            Text = "A native Windows git client that drives the git you already have.",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock { Text = "Licensed under GPL-3.0", Foreground = SettingsRows.Secondary });
        var link = new HyperlinkButton { Content = "histq.coprimal.dev", Padding = new Thickness(0) };
        // Opened only on this click (BrowserLaunch takes only links the user clicked).
        link.Click += (_, _) => BrowserLaunch.Open(Website);
        panel.Children.Add(link);

        var notices = new TextBlock
        {
            Text = "Loading…",
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11,
            // The file is hard-wrapped already: its lines as they are, scrolled sideways when wider than the box.
            TextWrapping = TextWrapping.NoWrap,
            IsTextSelectionEnabled = true,
        };
        var scroller = new ScrollViewer
        {
            Content = notices,
            // The dialog's content does not scroll: short enough that the expanded notices and Close stay in the window.
            MaxHeight = Math.Min(320, Math.Max(80, root.Size.Height - 440)),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Enabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        AutomationProperties.SetName(scroller, "Third-party notices");
        panel.Children.Add(new Expander
        {
            Header = "Third-party notices",
            Content = scroller,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 8, 0, 0),
        });
        Content = panel;
        _ = ShowNoticesAsync(notices);
    }

    /// <summary>The Updates line: the state text and a Check button, kept current while the dialog is open (the updater's
    /// events are on the UI thread). Updates off: the Mac's tooltip text and no button.</summary>
    private void AddUpdatesLine(StackPanel panel, string version)
    {
        UpdateService? updates = (Application.Current as App)?.Updates;
        var text = new TextBlock { Foreground = SettingsRows.Secondary, VerticalAlignment = VerticalAlignment.Center, IsTextSelectionEnabled = true };
        var check = new Button { Content = "Check" };
        AutomationProperties.SetName(check, "Check for Updates");
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        row.Children.Add(text);
        panel.Children.Add(row);
        if (updates is null)
        {
            text.Text = UpdateService.OffTooltip;
            return;
        }

        void Refresh()
        {
            text.Text = !updates.IsEnabled && !updates.UpdateAvailable ? UpdateService.OffTooltip
                : updates.StatusText is { } status ? $"Updates: v{version}, {status}" : $"Updates: v{version}";
            check.IsEnabled = updates.CanCheck;
        }

        Refresh();
        if (updates.IsEnabled)
        {
            row.Children.Add(check);
            check.Click += (_, _) => updates.CheckNow();
        }

        updates.Changed += Refresh;
        Closed += (_, _) => updates.Changed -= Refresh;
    }

    /// <summary>Opens the dialog over <paramref name="root"/>'s window; nothing while another dialog is up there.</summary>
    public static async Task OpenAsync(XamlRoot root)
    {
        // A window shows one ContentDialog at a time (DialogGate, per window).
        if (!DialogGate.TryEnter(root))
            return;
        try
        {
            await new AboutDialog(root).ShowAsync();
        }
        finally
        {
            DialogGate.Exit(root);
        }
    }

    /// <summary>The notices read off the UI thread, then shown in <paramref name="target"/> (back on the UI
    /// thread).</summary>
    private static async Task ShowNoticesAsync(TextBlock target) => target.Text = await Task.Run(ReadNotices);

    private static string ReadNotices()
    {
        try
        {
            using Stream? stream = typeof(AboutDialog).Assembly.GetManifestResourceStream(NoticesResource);
            if (stream is null)
                return "The third-party notices are missing from this build.";
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (IOException)
        {
            return "The third-party notices could not be read.";
        }
    }
}
