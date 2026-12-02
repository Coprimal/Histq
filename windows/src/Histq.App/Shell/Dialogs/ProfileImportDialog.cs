// The offer to import a workspace file's profiles that this machine lacks, ported from App/Window/ProfileImportSheet.swift
// at 24127bc (and its ModalHost.swift 208-214 case): what each profile sets (identity, signing key, SSH key file, code
// host accounts) as inline code, so the user sees the key paths and hosts they accept. The file may come from anyone:
// Import takes a click (Cancel is the default button), and a key path that is a UNC or device path, or not a full path
// (key paths are stored absolute), is never imported.
using Histq.App.Settings;
using Histq.App.Shell.Tabs;
using Histq.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App.Shell.Dialogs;

/// <summary>What the user did with the import offer.</summary>
internal enum ProfileImportChoice
{
    /// <summary>Not shown (another dialog was up in the window): nothing changes.</summary>
    NotShown,

    /// <summary>Cancel (also Enter and Esc): nothing changes, the tabs keep their missing profile.</summary>
    Cancel,

    /// <summary>Skip: the tabs that name these profiles get No Profile.</summary>
    Skip,

    /// <summary>Import: the profiles join Settings › Profiles (<see cref="ProfileImportDialog.Importable"/>).</summary>
    Import,
}

/// <summary>
/// One card per profile (name, identity, signing, SSH key, accounts), then Import, Skip and Cancel. Cancel is the
/// default button, so Enter never imports. Every value is sanitized (<see cref="DialogText"/>). UI thread.
/// </summary>
internal sealed partial class ProfileImportDialog : ContentDialog
{
    private const double LabelWidth = 72;

    private ProfileImportDialog(XamlRoot root, IReadOnlyList<Profile> profiles, string workspaceName)
    {
        XamlRoot = root;
        if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object? style) && style is Style dialogStyle)
            Style = dialogStyle;
        bool one = profiles.Count == 1;
        Title = one ? "Import a profile?" : $"Import {profiles.Count} profiles?";
        PrimaryButtonText = "Import";
        SecondaryButtonText = "Skip";
        CloseButtonText = "Cancel";
        DefaultButton = ContentDialogButton.Close;

        DialogText intro = workspaceName.Trim().Length == 0
            ? new DialogText("A workspace file")
            : new DialogText("The workspace file ").Code(workspaceName);
        intro.Text($" defines {(one ? "this profile" : "these profiles")}, which this computer does not have. Import "
            + $"adds {(one ? "it" : "them")} to Settings › Profiles; Skip sets {(one ? "its tabs" : "their tabs")} to No "
            + "Profile. Check the keys and accounts first.");
        TextBlock message = intro.MessageBlock();
        message.Foreground = SettingsRows.Secondary;

        var cards = new StackPanel { Spacing = 12 };
        foreach (Profile profile in profiles)
            cards.Children.Add(Card(profile));

        var content = new StackPanel { Spacing = 16, MinWidth = 480 };
        content.Children.Add(message);
        content.Children.Add(cards);
        Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    /// <summary>Offers <paramref name="profiles"/> (the file's own definitions) from the workspace file named
    /// <paramref name="workspaceName"/>; <see cref="ProfileImportChoice.NotShown"/> while another dialog is up in
    /// <paramref name="root"/>'s window.</summary>
    public static async Task<ProfileImportChoice> AskAsync(
        XamlRoot root, IReadOnlyList<Profile> profiles, string workspaceName)
    {
        if (profiles.Count == 0 || !DialogGate.TryEnter(root))
            return ProfileImportChoice.NotShown;
        try
        {
            var dialog = new ProfileImportDialog(root, profiles, workspaceName);
            return await dialog.ShowAsync() switch
            {
                ContentDialogResult.Primary => ProfileImportChoice.Import,
                ContentDialogResult.Secondary => ProfileImportChoice.Skip,
                _ => ProfileImportChoice.Cancel,
            };
        }
        finally
        {
            DialogGate.Exit(root);
        }
    }

    /// <summary><paramref name="profile"/> as Import adds it: a signing key or SSH key file whose path is refused
    /// (<see cref="Refusal"/>) is dropped (no signing, the SSH agent), never stored.</summary>
    public static Profile Importable(Profile profile) => profile with
    {
        Signing = profile.Signing is ProfileSigning.Ssh ssh && Refusal(ssh.KeyPath) is not null
            ? new ProfileSigning.None()
            : profile.Signing,
        Ssh = profile.Ssh is ProfileSshKey.KeyFile file && Refusal(file.Path) is not null
            ? new ProfileSshKey.Agent()
            : profile.Ssh,
    };

    /// <summary>Why a key path from the file is not imported (the end of the "Not imported" note); null when it is: a
    /// UNC or device path (<see cref="SshKeyGenerator.IsUncOrDevicePath"/>), or one that is not a full path (key paths
    /// are stored absolute; a relative one would be read from the repo's folder). A blank path (no key set yet) is
    /// kept. Pure string work.</summary>
    private static string? Refusal(string path)
    {
        if (SshKeyGenerator.IsUncOrDevicePath(path))
            return " is a network or device path, so this key is left out.";
        return string.IsNullOrWhiteSpace(path) || System.IO.Path.IsPathFullyQualified(path)
            ? null
            : " is not a full path on this PC, so this key is left out.";
    }

    private static Border Card(Profile profile)
    {
        var rows = new StackPanel { Spacing = 8 };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var dot = SettingsRows.Dot();
        dot.Fill = TabColors.Brush(TabStrip.ProfileColor(profile.Color));
        dot.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(dot);
        header.Children.Add(new TextBlock
        {
            Text = SettingsRows.ProfileName(profile),
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        rows.Children.Add(header);
        rows.Children.Add(Row("Identity", Identity(profile.Identity)));
        rows.Children.Add(Row("Signing", Signing(profile.Signing)));
        rows.Children.Add(Row("SSH key", Ssh(profile.Ssh)));
        // One line each (a shown text has no line break).
        List<DialogText> accounts = Accounts(profile.Accounts);
        for (int index = 0; index < accounts.Count; index++)
            rows.Children.Add(Row(index == 0 ? "Accounts" : string.Empty, accounts[index]));
        foreach ((string path, string reason) in RefusedPaths(profile))
        {
            TextBlock note = new DialogText("Not imported: ").Code(KeyPaths.Abbreviated(path)).Text(reason)
                .MessageBlock();
            note.Foreground = SettingsRows.Error;
            note.FontSize = SettingsRows.CaptionSize;
            rows.Children.Add(note);
        }

        return SettingsWindow.Card(rows);
    }

    /// <summary>A label and its value; the value wraps (a key path is shown whole) and can be selected.</summary>
    private static Grid Row(string label, DialogText value)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(LabelWidth) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = SettingsRows.CaptionSize,
            Foreground = SettingsRows.Secondary,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
        });
        TextBlock shown = value.MessageBlock();
        shown.IsTextSelectionEnabled = true;
        AutomationProperties.SetName(shown, label.Length == 0 ? value.ToString() : $"{label}: {value}");
        Grid.SetColumn(shown, 1);
        row.Children.Add(shown);
        return row;
    }

    private static DialogText Identity(ProfileIdentity identity)
    {
        string name = identity.Name.Trim(), email = identity.Email.Trim();
        if (name.Length == 0)
            return email.Length == 0 ? new DialogText("Not set") : new DialogText().Code(email);
        return email.Length == 0 ? new DialogText().Code(name) : new DialogText().Code($"{name} <{email}>");
    }

    private static DialogText Signing(ProfileSigning signing) => signing switch
    {
        ProfileSigning.Gpg gpg => new DialogText("GPG key ").Code(gpg.KeyID),
        ProfileSigning.Ssh ssh => new DialogText("SSH key ").Code(KeyPaths.Abbreviated(ssh.KeyPath)),
        _ => new DialogText("None"),
    };

    private static DialogText Ssh(ProfileSshKey ssh) => ssh switch
    {
        ProfileSshKey.KeyFile file => new DialogText().Code(KeyPaths.Abbreviated(file.Path)),
        _ => new DialogText("SSH agent"),
    };

    /// <summary>Each account as "&lt;login&gt; on &lt;host&gt;" (just the host with no login); "None" for none.</summary>
    private static List<DialogText> Accounts(IReadOnlyList<HostingAccount> accounts)
    {
        if (accounts.Count == 0)
            return [new DialogText("None")];
        return [.. accounts.Select(account =>
        {
            string login = account.Login.Trim();
            var text = new DialogText();
            if (login.Length > 0)
                text.Code(login).Text(" on ");
            return text.Code(account.Host);
        })];
    }

    /// <summary>The profile's key paths that <see cref="Importable"/> drops, each with its <see cref="Refusal"/>.</summary>
    private static IEnumerable<(string Path, string Reason)> RefusedPaths(Profile profile)
    {
        if (profile.Signing is ProfileSigning.Ssh ssh && Refusal(ssh.KeyPath) is { } signing)
            yield return (ssh.KeyPath, signing);
        if (profile.Ssh is ProfileSshKey.KeyFile file && Refusal(file.Path) is { } key)
            yield return (file.Path, key);
    }
}
