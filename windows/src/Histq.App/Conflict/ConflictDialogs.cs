// The conflict editor's two prompts as Windows dialogs (ContentDialog through DialogGate): the save prompt (Save with
// conflicts left unresolved) and the leave prompt (leaving unsaved ticks or edits). Ported from ConflictEditorView.swift
// at d4011a0 (458-511: ConflictSaveModal, ConflictLeaveModal).
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App.Conflict;

/// <summary>The save prompt's answers (ConflictSaveModal).</summary>
internal enum ConflictSaveAnswer
{
    /// <summary>Write Output as shown (unresolved conflicts keep the base text) and mark the file resolved.</summary>
    SaveOutput,

    /// <summary>Write git's conflict markers for the unresolved conflicts; the file stays conflicted.</summary>
    CreateChunks,

    Cancel,
}

/// <summary>
/// The save prompt and the leave prompt of the conflict editor. Neither write is one Enter away (both change the file,
/// Don't Save loses the choices), so Cancel is the default button: Enter and Esc both change nothing. Cancel while
/// another dialog is up in the window, or when the window is gone. Every name is sanitized (<see cref="DialogText"/>).
/// </summary>
internal static class ConflictDialogs
{
#if HISTQ_QA
    /// <summary>QA: the next save prompt's answer, given without showing it (<c>-HistqConflictRun</c>'s <c>save</c>
    /// and <c>chunks</c>); null shows the prompt.</summary>
    internal static ConflictSaveAnswer? QaNextSave { get; set; }

    /// <summary>QA: the next leave prompt's answer (<c>-HistqConflictRun</c>'s <c>leave</c>); null shows it.</summary>
    internal static LeaveAnswer? QaNextLeave { get; set; }

    /// <summary>QA: the save and leave prompts asked so far, shown or answered by the queued answer.</summary>
    internal static int QaSaveAsked { get; private set; }

    internal static int QaLeaveAsked { get; private set; }
#endif

    /// <summary>"You have unresolved conflicts": Save Output, Create Conflict Chunks or Cancel.</summary>
    public static async Task<ConflictSaveAnswer> AskSaveAsync(XamlRoot root)
    {
        if (!DialogGate.TryEnter(root))
            return ConflictSaveAnswer.Cancel;
        try
        {
#if HISTQ_QA
            QaSaveAsked++;
            if (QaNextSave is { } queued)
            {
                QaNextSave = null;
                return queued;
            }
#endif
            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(Text("How would you like to proceed?", caption: false));
            content.Children.Add(Text(
                "Save Output writes the Output as shown (unresolved conflicts keep the base text) and marks the file "
                + "resolved.", caption: true));
            content.Children.Add(Text(
                "Create Conflict Chunks writes Git's conflict markers for the unresolved conflicts; the file stays "
                + "conflicted.", caption: true));
            // Wider than the default dialog: its three buttons share the width, and "Create Conflict Chunks" was cut at
            // 96 DPI (the Mac's card is 500 pt).
            ContentDialogResult result = await Show(new DialogText("You have unresolved conflicts"), content, root,
                "Save Output", "Create Conflict Chunks", maxWidth: 640);
            return result switch
            {
                ContentDialogResult.Primary => ConflictSaveAnswer.SaveOutput,
                ContentDialogResult.Secondary => ConflictSaveAnswer.CreateChunks,
                _ => ConflictSaveAnswer.Cancel,
            };
        }
        catch (Exception error)
        {
            // The window closed under it: nothing is written.
            CrashLog.Recovered("ConflictDialogs.AskSaveAsync (nothing written)", error);
            return ConflictSaveAnswer.Cancel;
        }
        finally
        {
            DialogGate.Exit(root);
        }
    }

    /// <summary>"Save changes to <paramref name="fileName"/>?" (raw: shown as sanitized inline code): Save (the
    /// editor's Save; the save prompt follows when conflicts are left), Don't Save (the ticks and edits are dropped)
    /// or Cancel.</summary>
    public static async Task<LeaveAnswer> AskLeaveAsync(XamlRoot root, string fileName)
    {
        if (!DialogGate.TryEnter(root))
            return LeaveAnswer.Cancel;
        try
        {
#if HISTQ_QA
            QaLeaveAsked++;
            if (QaNextLeave is { } queued)
            {
                QaNextLeave = null;
                return queued;
            }
#endif
            ContentDialogResult result = await Show(
                new DialogText("Save changes to ").Code(fileName).Text("?"),
                Text("Your conflict resolutions will be lost if you don't save them.", caption: false), root, "Save",
                "Don't Save");
            return result switch
            {
                ContentDialogResult.Primary => LeaveAnswer.Save,
                ContentDialogResult.Secondary => LeaveAnswer.DontSave,
                _ => LeaveAnswer.Cancel,
            };
        }
        catch (Exception error)
        {
            // The window closed under it: the choices stay.
            CrashLog.Recovered("ConflictDialogs.AskLeaveAsync (kept the choices)", error);
            return LeaveAnswer.Cancel;
        }
        finally
        {
            DialogGate.Exit(root);
        }
    }

    private static Task<ContentDialogResult> Show(
        DialogText title, UIElement content, XamlRoot root, string primary, string secondary, double? maxWidth = null)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = title.TitleBlock(),
            Content = content,
            PrimaryButtonText = primary,
            SecondaryButtonText = secondary,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        if (maxWidth is { } width)
            dialog.Resources["ContentDialogMaxWidth"] = width;
        // A TextBlock title gives the dialog no name of its own.
        AutomationProperties.SetName(dialog, title.ToString());
        if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object? style)
            && style is Style dialogStyle)
        {
            dialog.Style = dialogStyle;
        }

        return dialog.ShowAsync().AsTask();
    }

    private static TextBlock Text(string text, bool caption)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        if (caption)
        {
            block.FontSize = Settings.SettingsRows.CaptionSize;
            block.Foreground = Settings.SettingsRows.Secondary;
        }

        return block;
    }
}
