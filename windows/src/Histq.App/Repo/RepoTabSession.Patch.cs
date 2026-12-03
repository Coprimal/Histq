// Ported from RepoSession+Patch.swift at 888c259 (whole): PatchExport and its default file name (17), Copy as Patch
// (copyPatch, 35), Save as Patch (savePatch, 59), the Apply Patch file picker (chooseAndPreviewPatch, 89) and the
// clipboard's patch (previewClipboardPatch, 106), the untracked files of an export (untrackedForPatch, 123), the build
// (buildPatch, 130), the write (writePatch, 148) and the size-checked read (readPatchFile, 157); the preview read
// (openPatchPreview and readPatchPreview, RepoSession.swift 5693-5732 at 888c259). Windows only: the default name is made
// safe for a Windows file name, and an empty file the save picker made is removed again when the export fails.
using System.Text;
using Histq.App.Shell;
using Histq.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Histq.App.Repo;

/// <summary>What Copy as Patch and Save as Patch export (PatchExport at 888c259). Paths and hashes raw.</summary>
internal abstract record PatchExport
{
    private PatchExport()
    {
    }

    /// <summary>Commits in graph order (newest first), as a mail series (git writes them oldest first).</summary>
    internal sealed record Commits(IReadOnlyList<string> Hashes) : PatchExport;

    /// <summary>The working tree's unstaged, staged or all changes.</summary>
    internal sealed record WorkingTree(PatchFile.WorkingTreePart Part) : PatchExport;

    /// <summary>One file's change (top-level relative paths; <paramref name="OriginalPath"/> is a rename's old
    /// path).</summary>
    internal sealed record File(string Path, string? OriginalPath, PatchFile.FileSource Source) : PatchExport;

    /// <summary>The longest slug of a commit's subject in the name (the Mac's 52).</summary>
    private const int SlugLength = 52;

    /// <summary>The most text elements of a file's name in the proposed name.</summary>
    private const int FileNameLength = 150;

    /// <summary>
    /// The save picker's proposed name (defaultFileName at 888c259): <c>abc1234-fix-login.patch</c> for one commit
    /// (<paramref name="subject"/>: its subject, lower-cased, every run of characters that are not letters or digits a
    /// dash, at most 52 of them), <c>abc1234-3-commits.patch</c> for several, <c>working-changes.patch</c>,
    /// <c>staged-changes.patch</c> or <c>all-changes.patch</c> for the working tree, <c>&lt;file name&gt;.patch</c> for
    /// one file (its name sanitized). Windows only: a name Windows refuses (a colon, a forbidden or control character, a trailing dot or
    /// space, a device name such as <c>nul</c>) is made safe, else <c>changes.patch</c>.
    /// </summary>
    internal string DefaultFileName(string? subject = null)
    {
        string name;
        switch (this)
        {
            case Commits { Hashes: [] }:
                return "changes.patch";
            case Commits commits:
                string newest = commits.Hashes[0][..Math.Min(7, commits.Hashes[0].Length)];
                if (commits.Hashes.Count > 1)
                {
                    name = newest + "-" + commits.Hashes.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + "-commits.patch";
                }
                else
                {
                    string slug = Slug(subject ?? "");
                    name = newest + (slug.Length == 0 ? "" : "-" + slug) + ".patch";
                }

                break;
            case WorkingTree { Part: PatchFile.WorkingTreePart.Unstaged }:
                return "working-changes.patch";
            case WorkingTree { Part: PatchFile.WorkingTreePart.Staged }:
                return "staged-changes.patch";
            case WorkingTree:
                return "all-changes.patch";
            case File file:
                string trimmed = file.Path.TrimEnd('/');
                // Shown in the picker's name box: sanitized (no bidi or control characters), then made a safe name.
                name = DisplayText.Sanitize(trimmed[(trimmed.LastIndexOf('/') + 1)..], FileNameLength) + ".patch";
                break;
            default:
                return "changes.patch";
        }

        return SafeFileName(name);
    }

    /// <summary>The subject's letters and digits, lower-cased, each run of other characters one dash between them; at
    /// most <see cref="SlugLength"/> characters (counted in code points, never a half surrogate pair).</summary>
    private static string Slug(string subject)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        foreach (Rune rune in subject.EnumerateRunes())
        {
            if (Rune.IsLetter(rune) || Rune.IsNumber(rune))
            {
                word.Append(Rune.ToLowerInvariant(rune).ToString());
            }
            else if (word.Length > 0)
            {
                words.Add(word.ToString());
                word.Clear();
            }
        }

        if (word.Length > 0)
            words.Add(word.ToString());
        var slug = new StringBuilder();
        int count = 0;
        foreach (Rune rune in string.Join('-', words).EnumerateRunes())
        {
            if (count++ == SlugLength)
                break;
            slug.Append(rune.ToString());
        }

        return slug.ToString();
    }

    /// <summary><paramref name="name"/> as a Windows file name: each character Windows forbids (a control character,
    /// <c>\ / : * ? " &lt; &gt; |</c>) a dash, no trailing dot or space, an underscore before a device name; then
    /// <c>changes.patch</c> when it is still not a safe name.</summary>
    private static string SafeFileName(string name)
    {
        var safe = new StringBuilder(name.Length);
        foreach (char c in name)
            safe.Append(c < 0x20 || c is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or '\u007F' ? '-' : c);
        string result = safe.ToString().TrimEnd('.', ' ');
        if (result.Length > 0 && !RepoPath.IsSafe(result, PathFlavor.Windows))
            result = "_" + result;
        return result.Length > 0 && result.Length <= 200 && RepoPath.IsSafe(result, PathFlavor.Windows)
            ? result
            : "changes.patch";
    }
}

/// <summary>A patch read for the Apply Patch preview (PatchPreviewRequest at 888c259, once read): the patch as
/// <see cref="PatchFile.Validate"/> returned it (what the apply writes take) and its <see cref="PatchPreview"/>, or why it
/// cannot be applied (<paramref name="Error"/>: a sentence, raw: sanitize it to show it).</summary>
internal sealed record PatchPreviewLoad(byte[]? Data, PatchPreview? Preview, string? Error);

/// <summary>
/// The tab's patch files: Copy as Patch and Save as Patch of a commit, several commits (one series), the working
/// tree's changes or one file (<see cref="PatchExport"/>), and the reads of a patch to apply, from a file or the
/// clipboard, for the Apply Patch preview.
/// <para>
/// An export shows in the footer's running status from the click's call (a save once a file is picked) and is built off
/// the UI thread (<see cref="PatchFile"/>, the read environment of the tab's folder, git run at the worktree's top
/// level); the clipboard is set on the UI thread after the build, the text as git wrote it (LF line endings kept). A
/// success toasts "Copied patch" or "Saved patch" (the file's name), a failure a warning titled "Copy as Patch" or "Save
/// as Patch" with the reason (git's message redacted, <see cref="PatchFile.InputError"/>'s sentence, the file
/// system's). Reads check the size first, then <see cref="PatchFile.Validate"/> (NUL bytes, size cap, diff header), then
/// read the preview off the UI thread; the clipboard is read only when the user asked. UI thread; every method returns
/// there.
/// </para>
/// </summary>
internal sealed partial class RepoTabSession
{
    private const string CopyPatchTitle = "Copy as Patch";
    private const string SavePatchTitle = "Save as Patch";

    /// <summary>A patch picker is open (one at a time, across tabs).</summary>
    private static bool s_patchPicking;

    /// <summary>Copy as Patch (copyPatch at 888c259): builds <paramref name="target"/> off the UI thread, then puts it on
    /// the clipboard as text. A patch that is not UTF-8 text or holds a NUL byte is refused (it would come out altered
    /// or cut): "save it to a file instead".</summary>
    internal async Task CopyPatchAsync(PatchExport target)
    {
        if (_disposed)
            return;
        IReadOnlyList<string> untracked = UntrackedForPatch(target);
        RunningOperation running = BeginRunning(CopyPatchTitle);
        try
        {
            string? text;
            try
            {
                CancellationToken token = _cancel.Token;
                text = await Task.Run(async () =>
                {
                    byte[] patch = await BuildPatchAsync(target, untracked, token).ConfigureAwait(false);
                    // Strict: a file in the patch that is not UTF-8 would come out altered as text, and the clipboard's
                    // text ends at a NUL byte (git takes a file with one past its first 8000 bytes for text).
                    if (Array.IndexOf(patch, (byte)0) >= 0)
                        return null;
                    try
                    {
                        return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(patch);
                    }
                    catch (DecoderFallbackException)
                    {
                        return null;
                    }
                }, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception error)
            {
                if (!_disposed)
                    WriteFailed?.Invoke(Warning(CopyPatchTitle, PatchMessage(error)));
                return;
            }

            if (_disposed)
                return;
            if (text is null)
            {
                WriteFailed?.Invoke(Warning(CopyPatchTitle, "This patch is not UTF-8 text: save it to a file instead."));
                return;
            }

            try
            {
                var data = new DataPackage();
                data.SetText(text);
                Clipboard.SetContent(data);
                Clipboard.Flush();
            }
            catch (Exception)
            {
                // Expected (another app holds the clipboard): a toast, not a crash.log entry.
                WriteFailed?.Invoke(Warning(CopyPatchTitle, "The clipboard is in use by another app. Try again."));
                return;
            }

            OperationSucceeded?.Invoke("Copied patch", null);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession.CopyPatch (end not shown)", error);
        }
        finally
        {
            EndRunning(running);
        }
    }

    /// <summary>
    /// Save as Patch… (savePatch at 888c259): a save picker owned by <paramref name="owner"/>, proposing
    /// <see cref="PatchExport.DefaultFileName"/> (<paramref name="subject"/>: the commit's subject for one commit); then the
    /// build and the write off the UI thread (written whole to a temporary file beside it, then moved over it), and
    /// "Saved patch" with the file's name. Nothing when the user cancels, another patch picker is open or the tab
    /// closed meanwhile.
    /// </summary>
    internal async Task SavePatchAsync(PatchExport target, MainWindow? owner, string? subject = null)
    {
        if (_disposed || owner is null || s_patchPicking)
            return;
        string? path;
        s_patchPicking = true;
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = target.DefaultFileName(subject),
                DefaultFileExtension = ".patch",
            };
            picker.FileTypeChoices.Add("Patch", [".patch"]);
            // An unpackaged app's picker needs its owner window.
            InitializeWithWindow.Initialize(picker, owner.Handle);
            StorageFile? file = await picker.PickSaveFileAsync();
            path = file?.Path;
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Save as Patch picker (not shown)", error);
            return;
        }
        finally
        {
            s_patchPicking = false;
        }

        if (string.IsNullOrEmpty(path) || _disposed)
            return;
        await SavePatchToAsync(target, path);
    }

    /// <summary>Save as Patch's export once the file <paramref name="path"/> was picked: in the footer's running status
    /// from this call, the build and the write off the UI thread, then "Saved patch" with the file's name or a warning.
    /// UI thread; returns there.</summary>
    private async Task SavePatchToAsync(PatchExport target, string path)
    {
        RunningOperation running = BeginRunning(SavePatchTitle);
        try
        {
            // Read now, as the tracked changes are: the status may have changed while the picker was open.
            IReadOnlyList<string> untracked = UntrackedForPatch(target);
            string? failure = null;
            try
            {
                CancellationToken token = _cancel.Token;
                await Task.Run(() => WritePatchAsync(target, untracked, path, token), token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception error)
            {
                failure = PatchMessage(error);
            }

            if (_disposed)
                return;
            if (failure is not null)
                WriteFailed?.Invoke(Warning(SavePatchTitle, failure));
            else
                OperationSucceeded?.Invoke("Saved patch", Path.GetFileName(path));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession.SavePatch (end not shown)", error);
        }
        finally
        {
            EndRunning(running);
        }
    }

    /// <summary>Apply Patch…'s open picker (chooseAndPreviewPatch at 888c259), owned by <paramref name="owner"/>: a
    /// <c>.patch</c>, <c>.diff</c> or <c>.txt</c> file. Its path; null when the user cancels, another patch picker is open
    /// or the tab closed meanwhile. Read it with <see cref="ReadPatchFileAsync"/>.</summary>
    internal async Task<string?> PickPatchFileAsync(MainWindow? owner)
    {
        if (_disposed || owner is null || s_patchPicking)
            return null;
        s_patchPicking = true;
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".patch");
            picker.FileTypeFilter.Add(".diff");
            picker.FileTypeFilter.Add(".txt");
            InitializeWithWindow.Initialize(picker, owner.Handle);
            StorageFile? file = await picker.PickSingleFileAsync();
            return string.IsNullOrEmpty(file?.Path) || _disposed ? null : file.Path;
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Apply Patch picker (not shown)", error);
            return null;
        }
        finally
        {
            s_patchPicking = false;
        }
    }

    /// <summary>
    /// The patch file <paramref name="path"/> for the Apply Patch preview (readPatchFile and openPatchPreview at
    /// 888c259), off the UI thread: refused unread when it is larger than <see cref="PatchFile.MaxBytes"/> (the size of
    /// what a link points to), else read, checked (<see cref="PatchFile.Validate"/>) and previewed. A failure is the
    /// result's <see cref="PatchPreviewLoad.Error"/>; throws only <see cref="OperationCanceledException"/> when
    /// <paramref name="ct"/> is cancelled.
    /// </summary>
    internal async Task<PatchPreviewLoad> ReadPatchFileAsync(string path, CancellationToken ct = default)
    {
        if (_disposed)
            return new PatchPreviewLoad(null, null, "The repository is not open any more.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cancel.Token);
        CancellationToken token = linked.Token;
        try
        {
            return await Task.Run(() => PreviewPatchAsync(ReadPatchFile(path), token), token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            return new PatchPreviewLoad(null, null, PatchMessage(error));
        }
    }

    /// <summary>
    /// The clipboard's text for the Apply Patch preview (previewClipboardPatch at 888c259), read now (call it only on
    /// the user's click): "The clipboard has no text." without any, refused when its UTF-8 form is larger than
    /// <see cref="PatchFile.MaxBytes"/>, else checked and previewed off the UI thread as <see cref="ReadPatchFileAsync"/>
    /// does. The text is taken as it is (its line endings too). UI thread.
    /// </summary>
    internal async Task<PatchPreviewLoad> ReadClipboardPatchAsync(CancellationToken ct = default)
    {
        if (_disposed)
            return new PatchPreviewLoad(null, null, "The repository is not open any more.");
        string text;
        try
        {
            DataPackageView content = Clipboard.GetContent();
            text = content.Contains(StandardDataFormats.Text) ? await content.GetTextAsync() : "";
        }
        catch (Exception)
        {
            // Expected (another app holds the clipboard).
            return new PatchPreviewLoad(null, null, "The clipboard is in use by another app. Try again.");
        }

        if (string.IsNullOrEmpty(text))
            return new PatchPreviewLoad(null, null, "The clipboard has no text.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cancel.Token);
        CancellationToken token = linked.Token;
        try
        {
            return await Task.Run(() =>
            {
                if (Encoding.UTF8.GetByteCount(text) > PatchFile.MaxBytes)
                    throw new PatchFile.InputError(PatchFile.InputErrorKind.TooLarge);
                return PreviewPatchAsync(Encoding.UTF8.GetBytes(text), token);
            }, token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            return new PatchPreviewLoad(null, null, PatchMessage(error));
        }
    }

    // Helpers.

    /// <summary>The untracked files an unstaged or whole working tree export adds (untrackedForPatch), without a nested
    /// repo's folder (<c>inner/</c>), which the export cannot read as a file; from the status handed out. UI
    /// thread.</summary>
    private List<string> UntrackedForPatch(PatchExport target) =>
        target is PatchExport.WorkingTree { Part: not PatchFile.WorkingTreePart.Staged }
            ? [.. (ShownStatus?.Untracked ?? []).Select(entry => entry.Path).Where(path => !path.EndsWith('/'))]
            : [];

    /// <summary>The runner, the read environment of the tab's folder and the worktree's top level, where every patch
    /// command runs (a subfolder's <c>git apply</c> skips the paths outside it). Throws
    /// <see cref="InvalidOperationException"/> before git is resolved or when the top level is not known (yet).</summary>
    private async Task<(GitRunner Runner, Dictionary<string, string> Env, string Top)> PatchContextAsync(
        CancellationToken ct)
    {
        GitRunner runner = _runner ?? throw new InvalidOperationException("git is not resolved yet");
        Dictionary<string, string> env = await ReadEnvironmentAsync(_path, ct).ConfigureAwait(false);
        RepoDirectories directories = await DirectoriesAsync(env, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The worktree's top folder is not known.");
        return (runner, env, directories.Worktree);
    }

    /// <summary><paramref name="target"/> as patch bytes (buildPatch at 888c259). Off the UI thread.</summary>
    private async Task<byte[]> BuildPatchAsync(PatchExport target, IReadOnlyList<string> untracked, CancellationToken ct)
    {
        (GitRunner runner, Dictionary<string, string> env, string top) = await PatchContextAsync(ct).ConfigureAwait(false);
        return target switch
        {
            PatchExport.Commits commits => await PatchFile.CommitsAsync(commits.Hashes, runner, top, env, ct)
                .ConfigureAwait(false),
            PatchExport.WorkingTree tree => await PatchFile.WorkingTreeAsync(tree.Part, untracked, runner, top, env, ct)
                .ConfigureAwait(false),
            PatchExport.File file => await PatchFile.FileAsync(file.Path, file.OriginalPath, file.Source, runner, top, env, ct)
                .ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(target)),
        };
    }

    /// <summary>
    /// Builds <paramref name="target"/> and writes it to <paramref name="path"/> (writePatch at 888c259): whole into a
    /// temporary file in the same folder, then moved over it, so a failure never leaves half a patch. An empty file at
    /// <paramref name="path"/> (the one the save picker may make) is removed again when the export fails. Off the UI
    /// thread.
    /// </summary>
    private async Task WritePatchAsync(
        PatchExport target, IReadOnlyList<string> untracked, string path, CancellationToken ct)
    {
        bool placeholder = System.IO.File.Exists(path) && new FileInfo(path).Length == 0;
        string temporary = Path.Join(Path.GetDirectoryName(path), "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            byte[] patch = await BuildPatchAsync(target, untracked, ct).ConfigureAwait(false);
            await System.IO.File.WriteAllBytesAsync(temporary, patch, ct).ConfigureAwait(false);
            System.IO.File.Move(temporary, path, overwrite: true);
        }
        catch (Exception)
        {
            TryDelete(temporary);
            if (placeholder && System.IO.File.Exists(path) && new FileInfo(path).Length == 0)
                TryDelete(path);
            throw;
        }

        static void TryDelete(string file)
        {
            try
            {
                System.IO.File.Delete(file);
            }
            catch (Exception)
            {
                // Best effort: the failure's own toast says what went wrong.
            }
        }
    }

    /// <summary>A chosen patch file's bytes (readPatchFile at 888c259), refused before reading when it is larger than
    /// <see cref="PatchFile.MaxBytes"/> (the opened file's size: a link's target), and refused too when it grew past it
    /// while read. Off the UI thread.</summary>
    private static byte[] ReadPatchFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > PatchFile.MaxBytes)
            throw new PatchFile.InputError(PatchFile.InputErrorKind.TooLarge);
        var buffer = new byte[(int)stream.Length + 1];
        int total = 0;
        while (true)
        {
            if (total == buffer.Length)
            {
                if (buffer.Length > PatchFile.MaxBytes)
                    throw new PatchFile.InputError(PatchFile.InputErrorKind.TooLarge);
                Array.Resize(ref buffer, Math.Min(PatchFile.MaxBytes + 1, buffer.Length * 2));
            }

            int read = stream.Read(buffer, total, buffer.Length - total);
            if (read == 0)
                break;
            total += read;
        }

        return total > PatchFile.MaxBytes
            ? throw new PatchFile.InputError(PatchFile.InputErrorKind.TooLarge)
            : buffer[..total];
    }

    /// <summary><paramref name="data"/> checked (<see cref="PatchFile.Validate"/>) and previewed against the working tree
    /// (readPatchPreview at 888c259). Off the UI thread.</summary>
    private async Task<PatchPreviewLoad> PreviewPatchAsync(byte[] data, CancellationToken ct)
    {
        byte[] patch = PatchFile.Validate(data);
        (GitRunner runner, Dictionary<string, string> env, string top) = await PatchContextAsync(ct).ConfigureAwait(false);
        PatchPreview preview = await PatchFile.PreviewAsync(patch, runner, top, env, ct).ConfigureAwait(false);
        return new PatchPreviewLoad(patch, preview, null);
    }

    /// <summary>A patch failure's sentence (message(for:) at 888c259): <see cref="PatchFile.InputError"/>'s own, the file
    /// system's, else the write runner's (git's stderr redacted, Histq's words, <see cref="WriteText"/>). Raw: the toast
    /// sanitizes it.</summary>
    private static string PatchMessage(Exception error) => error switch
    {
        PatchFile.InputError input => input.Message,
        OperationCanceledException => "The repository is not open any more.",
        IOException or UnauthorizedAccessException => DisplayText.RedactUrlCredentials(error.Message),
        _ => WriteText(error),
    };
}
