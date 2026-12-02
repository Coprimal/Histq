using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App.Shell.Dialogs;

/// <summary>The leave prompt's answers.</summary>
internal enum LeaveAnswer
{
    Save,
    DontSave,
    Cancel,
}

/// <summary>
/// Leaving the file editor's unsaved text (another file, a tool, the graph; a tab, window, workspace or app close):
/// Save, Don't Save or Cancel (ConflictLeaveModal at 52c12c9, worded for the editor). Neither Save nor Don't Save is
/// Enter's (Save writes the file, Don't Save loses the text), so Cancel is the default as in <see cref="ConfirmDialog"/>:
/// Enter and Esc both keep the text.
/// </summary>
internal static class LeaveDialog
{
#if HISTQ_QA
    /// <summary>QA: the next prompt's answer, given without showing it (<c>-HistqEditorRun</c>'s <c>answer</c>);
    /// null shows the prompt.</summary>
    internal static LeaveAnswer? QaNextAnswer { get; set; }

    /// <summary>QA: the prompts asked so far, shown or answered by <see cref="QaNextAnswer"/>.</summary>
    internal static int QaAsked { get; private set; }
#endif

    /// <summary>The user's answer for <paramref name="fileName"/> (raw: shown as sanitized inline code). Cancel while
    /// another dialog is up in <paramref name="root"/>'s window, or when its window is gone: never Don't Save
    /// unasked.</summary>
    public static async Task<LeaveAnswer> AskAsync(XamlRoot root, string fileName)
    {
        if (!DialogGate.TryEnter(root))
            return LeaveAnswer.Cancel;
        try
        {
#if HISTQ_QA
            QaAsked++;
            if (QaNextAnswer is { } queued)
            {
                QaNextAnswer = null;
                return queued;
            }
#endif
            var title = new DialogText("Save changes to ").Code(fileName).Text("?");
            var dialog = new ContentDialog
            {
                XamlRoot = root,
                Title = title.TitleBlock(),
                Content = new TextBlock
                {
                    Text = "Your changes to this file will be lost if you don't save them.",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = "Save",
                SecondaryButtonText = "Don't Save",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
            };
            // A TextBlock title gives the dialog no name of its own.
            AutomationProperties.SetName(dialog, title.ToString());
            if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object? style)
                && style is Style dialogStyle)
                dialog.Style = dialogStyle;
            return await dialog.ShowAsync() switch
            {
                ContentDialogResult.Primary => LeaveAnswer.Save,
                ContentDialogResult.Secondary => LeaveAnswer.DontSave,
                _ => LeaveAnswer.Cancel,
            };
        }
        catch (Exception error)
        {
            // The window closed under it: the text stays.
            CrashLog.Recovered("LeaveDialog.AskAsync (kept the text)", error);
            return LeaveAnswer.Cancel;
        }
        finally
        {
            DialogGate.Exit(root);
        }
    }
}
