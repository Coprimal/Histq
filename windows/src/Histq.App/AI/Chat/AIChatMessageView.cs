// One line of the AI chat (structure from Dblore's `AIMessageView`): the user's text in a bubble on the right, the
// assistant's on the left, an error in the error tone. The assistant's text is inline Markdown with links stripped
// (`AIChatText.Spans`); fenced code blocks are split out into a monospaced box that scrolls sideways, with a Copy button.
// The user's, a tool's and an error's text are shown verbatim: they hold repository names and git's messages, which must
// never turn into Markdown. A tool call is one line ("Ran git log -n 3 · 3 commits", `AIChatModel.ToolRowTitle`) that
// expands on click to its saved output. Ported from AIChatMessageView.swift at ee39bcc (the roomier answer style of
// 0a36216 / cecb605: headings a little bigger, list items rows apart, a softer white with taller lines).
//
// Windows:
// - An answer's text part is one RichTextBlock of Runs (never a Hyperlink: no span carries a URL), one Paragraph per
//   block (a heading, a list item, a paragraph; `AIChatBlock`, ported from the Swift file's `AIChatBlock.split`).
// - While the answer streams (`SetEntry` on each `AIChatModel.TextUpdated`), the text is split again (`AIChatText.Split`,
//   linear, as the Mac does on every update), and only what changed is built again: the segments before the first one
//   that differs keep their views, a code card still open gets its text in place, and in a text part only the blocks
//   from the first changed one are parsed (`AIChatText.Spans`) and made again. While streaming that is the last block.
// - The settings card (`AIChatSettingCard`) comes with the settings tools (task 12.1 of M9): until then a settings tool
//   entry shows as a tool row.
using Histq.App.Hosting;
using Histq.App.Settings;
using Histq.App.Shell.Tabs;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace Histq.App.AI.Chat;

/// <summary>One entry of the chat. UI thread.</summary>
internal sealed partial class AIChatMessageView : Grid
{
    private const string MonoFont = SettingsRows.MonoFont;

    /// <summary>The kind of view the entry has; a new entry of another kind is built again.</summary>
    private enum Kind
    {
        User,
        Error,
        Thinking,
        Answer,
        ToolRow,
        ToolText,
    }

    private Kind _kind;

    /// <summary>The answer's segments as drawn, and their views (in the answer's stack), index for index.</summary>
    private readonly List<AIChatSegment> _segments = [];
    private readonly List<FrameworkElement> _segmentViews = [];
    private StackPanel? _answer;

    internal AIChatMessageView(AIChatEntry entry)
    {
        Entry = entry;
        Build();
        // An answer made with its text (the card's messages built after the first text update) is drawn now too.
        if (_kind == Kind.Answer)
            QaTextDrawn(entry.Id, entry.Text.Length);
    }

    /// <summary>The entry drawn.</summary>
    internal AIChatEntry Entry { get; private set; }

    /// <summary>Draws <paramref name="entry"/> (the same id, a new text: the streamed answer, a turn's end) where the old
    /// one was: an answer builds only what changed, another kind of entry is built again.</summary>
    internal void SetEntry(AIChatEntry entry)
    {
        if (ReferenceEquals(entry, Entry))
            return;
        Entry = entry;
        if (_kind == Kind.Answer && KindOf(entry) == Kind.Answer)
            ShowAnswer(entry.Text);
        else
            Build();
        QaTextDrawn(entry.Id, entry.Text.Length);
    }

    /// <summary>QA: the entry's text was drawn (a text update, or an answer's view made with its text),
    /// <paramref name="length"/> UTF-16 units of it; the chat probe stamps the next CompositionTarget.Rendering (task
    /// 7.5).</summary>
    partial void QaTextDrawn(Guid entryId, int length);

    private static Kind KindOf(AIChatEntry entry) => entry switch
    {
        { Role: AIChatEntryRole.Tool, ToolCall: not null } => Kind.ToolRow,
        { Role: AIChatEntryRole.Tool } => Kind.ToolText,
        { IsError: true } => Kind.Error,
        { Role: AIChatEntryRole.User } => Kind.User,
        _ when string.IsNullOrWhiteSpace(entry.Text) => Kind.Thinking,
        _ => Kind.Answer,
    };

    private void Build()
    {
        Children.Clear();
        _segments.Clear();
        _segmentViews.Clear();
        _answer = null;
        _kind = KindOf(Entry);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        switch (_kind)
        {
            case Kind.ToolRow:
                Children.Add(new ToolRow(Entry));
                break;
            case Kind.ToolText:
                Children.Add(PlainText(Entry.Text, secondary: true));
                break;
            case Kind.User:
                Children.Add(Bubble(PlainText(Entry.Text, secondary: false), user: true, error: false));
                break;
            case Kind.Error:
                Children.Add(Bubble(ErrorContent(Entry.Text), user: false, error: true));
                break;
            case Kind.Thinking:
                // The model's turn drops an answer that is still blank when it ends, so this shows only while it streams.
                Children.Add(Bubble(new TextBlock { Text = "Thinking…", Opacity = 0.6 }, user: false, error: false));
                break;
            default:
                _answer = new StackPanel { Spacing = 8 };
                Children.Add(Bubble(_answer, user: false, error: false));
                ShowAnswer(Entry.Text);
                break;
        }
    }

    // MARK: Bubbles

    /// <summary>The user's bubble on the right (the input fill), the others on the left (the card fill with an edge; an
    /// error's edge in the error tone). 32 epx stay free on the other side.</summary>
    private static Border Bubble(UIElement content, bool user, bool error) => new()
    {
        Child = content,
        Padding = new Thickness(10, 8, 10, 8),
        CornerRadius = new CornerRadius(12),
        Background = new SolidColorBrush(PaletteResources.Color(user ? "InputSurfaceColor" : "BgCardColor")),
        BorderBrush = error
            ? new SolidColorBrush(PrUi.WithAlpha(ErrorTone, 0.6))
            : user ? null : PaletteResources.Brush("SurfaceBorderBrush"),
        BorderThickness = new Thickness(user && !error ? 0 : 1),
        HorizontalAlignment = user ? HorizontalAlignment.Right : HorizontalAlignment.Left,
        Margin = user ? new Thickness(32, 0, 0, 0) : new Thickness(0, 0, 32, 0),
    };

    /// <summary>The tone of an error (the Mac's ErrorText: lane 6).</summary>
    internal static Color ErrorTone => PaletteResources.Color("Lane6Color");

    /// <summary>Text shown verbatim (never Markdown), selectable and wrapped.</summary>
    private static TextBlock PlainText(string text, bool secondary) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true,
        Opacity = secondary ? 0.6 : 1,
    };

    private static Grid ErrorContent(string text)
    {
        var grid = new Grid { ColumnSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var tone = new SolidColorBrush(ErrorTone);
        var icon = new FontIcon
        {
            Glyph = "",
            FontSize = 13,
            Foreground = tone,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 3, 0, 0),
        };
        AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        grid.Children.Add(icon);
        TextBlock label = PlainText(text, secondary: false);
        label.Foreground = tone;
        SetColumn(label, 1);
        grid.Children.Add(label);
        return grid;
    }

    // MARK: Answer

    /// <summary>Draws the answer <paramref name="text"/>: the segments before the first changed one keep their views; a
    /// code card of the same language takes its new text in place; a text part builds only its blocks from the first
    /// changed one.</summary>
    private void ShowAnswer(string text)
    {
        if (_answer is null)
            return;
        IReadOnlyList<AIChatSegment> segments = AIChatText.Split(text);
        int same = 0;
        while (same < segments.Count && same < _segments.Count && Equals(segments[same], _segments[same]))
            same++;
        for (int index = same; index < segments.Count; index++)
        {
            AIChatSegment segment = segments[index];
            FrameworkElement? old = index < _segmentViews.Count ? _segmentViews[index] : null;
            FrameworkElement view = (segment, old) switch
            {
                (AIChatSegment.Text part, AnswerText kept) => kept.Show(part.Value),
                (AIChatSegment.Code code, CodeCard kept) when string.Equals(kept.CodeLanguage, code.Language, StringComparison.Ordinal)
                    => kept.Show(code.Value),
                (AIChatSegment.Text part, _) => new AnswerText().Show(part.Value),
                (AIChatSegment.Code code, _) => new CodeCard(code.Language).Show(code.Value),
                _ => new Grid(),
            };
            if (old is null)
            {
                _segmentViews.Add(view);
                _answer.Children.Add(view);
            }
            else if (!ReferenceEquals(old, view))
            {
                _segmentViews[index] = view;
                _answer.Children[index] = view;
            }
        }

        // A segment gone (the answer replaced at the turn's end, a tool call clearing its step's text).
        while (_segmentViews.Count > segments.Count)
        {
            _segmentViews.RemoveAt(_segmentViews.Count - 1);
            _answer.Children.RemoveAt(_answer.Children.Count - 1);
        }

        _segments.Clear();
        _segments.AddRange(segments);
    }

    /// <summary>A text part: one RichTextBlock, a Paragraph per block, in a softer white with taller lines. Its blocks
    /// as drawn are kept, so a new text builds only the blocks from the first changed one.</summary>
    private sealed class AnswerText : Grid
    {
        private static Brush? s_body;

        private readonly List<AIChatBlock> _blocks = [];

        internal AnswerText()
        {
            Text = new RichTextBlock
            {
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 20,
                Foreground = s_body ??= new SolidColorBrush(Color.FromArgb(219, 255, 255, 255)),
            };
            Children.Add(Text);
        }

        private RichTextBlock Text { get; }

        internal AnswerText Show(string text)
        {
            List<AIChatBlock> blocks = AIChatBlock.Split(text);
            int same = 0;
            while (same < blocks.Count && same < _blocks.Count && blocks[same] == _blocks[same])
                same++;
            while (Text.Blocks.Count > same)
                Text.Blocks.RemoveAt(Text.Blocks.Count - 1);
            for (int index = same; index < blocks.Count; index++)
                Text.Blocks.Add(Paragraph(blocks[index], first: index == 0));
            _blocks.Clear();
            _blocks.AddRange(blocks);
            return this;
        }

        private static Paragraph Paragraph(AIChatBlock block, bool first)
        {
            var paragraph = new Paragraph { Margin = new Thickness(block.Indent * 14, first ? 0 : block.GapAbove, 0, 0) };
            if (block.Kind == AIChatBlockKind.Heading)
            {
                paragraph.FontSize = 15;
                paragraph.FontWeight = FontWeights.SemiBold;
                paragraph.Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
            }
            else if (block.Kind == AIChatBlockKind.Item)
            {
                paragraph.Inlines.Add(new Run { Text = block.Marker + "  ", Foreground = Secondary });
            }

            foreach (AIChatSpan span in AIChatText.Spans(block.Text))
                AddSpan(paragraph.Inlines, span);
            return paragraph;
        }

        /// <summary>A span as Runs, its line breaks as LineBreaks: bold, italic and code styles only, never a
        /// link.</summary>
        private static void AddSpan(InlineCollection inlines, AIChatSpan span)
        {
            string[] lines = span.Text.Split('\n');
            for (int index = 0; index < lines.Length; index++)
            {
                if (index > 0)
                    inlines.Add(new LineBreak());
                if (lines[index].Length == 0)
                    continue;
                var run = new Run { Text = lines[index] };
                if (span.Style.HasFlag(AIChatSpanStyle.Bold))
                    run.FontWeight = FontWeights.SemiBold;
                if (span.Style.HasFlag(AIChatSpanStyle.Italic))
                    run.FontStyle = Windows.UI.Text.FontStyle.Italic;
                if (span.Style.HasFlag(AIChatSpanStyle.Code))
                {
                    run.FontFamily = new FontFamily(MonoFont);
                    run.Foreground = CodeTone;
                }

                inlines.Add(run);
            }
        }
    }

    private static Brush? s_secondary;
    private static Brush? s_codeTone;

    private static Brush Secondary => s_secondary ??= new SolidColorBrush(Color.FromArgb(153, 255, 255, 255));

    /// <summary>Inline code: the brand blue's lighter tint (a RichTextBlock run has no fill).</summary>
    private static Brush CodeTone => s_codeTone ??= new SolidColorBrush(Color.FromArgb(255, 0x9E, 0xC8, 0xFF));

    /// <summary>A fenced code block: its language and a Copy button over the code, which scrolls sideways and never
    /// wraps.</summary>
    private sealed class CodeCard : Grid
    {
        private readonly TextBlock _code;
        private readonly Button _copy;
        private DispatcherQueueTimer? _copiedTimer;

        internal CodeCard(string? language)
        {
            CodeLanguage = language;
            Background = new SolidColorBrush(PaletteResources.Color("ModalInputColor"));
            BorderBrush = PaletteResources.Brush("SurfaceBorderBrush");
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(8);

            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var header = new Grid { Padding = new Thickness(8, 4, 4, 4) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.Children.Add(new TextBlock
            {
                Text = language ?? "code",
                FontSize = 11,
                Opacity = 0.6,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            _copy = new Button
            {
                Content = "Copy",
                FontSize = 12,
                MinHeight = 0,
                MinWidth = 0,
                Padding = new Thickness(10, 2, 10, 3),
                CornerRadius = new CornerRadius(11),
            };
            ToolTipService.SetToolTip(_copy, "Copy the code");
            AutomationProperties.SetName(_copy, "Copy the code");
            _copy.Click += (_, _) => Copy();
            SetColumn(_copy, 1);
            header.Children.Add(_copy);
            Children.Add(header);

            var divider = new Rectangle { Height = 1, Fill = PaletteResources.Brush("SurfaceBorderBrush") };
            SetRow(divider, 1);
            Children.Add(divider);

            _code = new TextBlock
            {
                FontFamily = new FontFamily(MonoFont),
                FontSize = 12,
                TextWrapping = TextWrapping.NoWrap,
                IsTextSelectionEnabled = true,
                Margin = new Thickness(8),
            };
            var scroll = new ScrollViewer
            {
                Content = _code,
                HorizontalScrollMode = ScrollMode.Enabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollMode = ScrollMode.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            };
            SetRow(scroll, 2);
            Children.Add(scroll);
        }

        internal string? CodeLanguage { get; }

        /// <summary>The code as it is now (an open fence's grows while the answer streams).</summary>
        internal CodeCard Show(string code)
        {
            if (!string.Equals(_code.Text, code, StringComparison.Ordinal))
                _code.Text = code;
            return this;
        }

        private void Copy()
        {
            PrUi.Copy(_code.Text);
            _copy.Content = "Copied";
            _copiedTimer ??= MakeTimer();
            _copiedTimer.Stop();
            _copiedTimer.Start();
        }

        private DispatcherQueueTimer MakeTimer()
        {
            DispatcherQueueTimer timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(1.5);
            timer.IsRepeating = false;
            timer.Tick += (_, _) => _copy.Content = "Copy";
            return timer;
        }
    }

    // MARK: Tool row

    /// <summary>A read-only git tool the model ran: one line, "Ran git log -S foo · 3 commits" (or "git_blame failed:
    /// …"), that expands on click to the saved output. The call's arguments are model output: plain text, never
    /// Markdown.</summary>
    private sealed class ToolRow : StackPanel
    {
        private readonly string _output;
        private readonly FontIcon _chevron;
        private FrameworkElement? _outputView;
        private bool _expanded;

        internal ToolRow(AIChatEntry entry)
        {
            Spacing = 6;
            _output = entry.ToolOutput ?? "";
            string title = AIChatModel.ToolRowTitle(entry);
            Brush tone = entry.IsError ? new SolidColorBrush(ErrorTone) : Secondary;
            _chevron = new FontIcon
            {
                Glyph = "",
                FontSize = 10,
                Width = 12,
                Opacity = _output.Length == 0 ? 0 : 1,
                Foreground = tone,
                RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
                RenderTransform = new RotateTransform(),
            };
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            line.Children.Add(_chevron);
            line.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 13,
                Foreground = tone,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            });
            var button = new Button
            {
                Content = line,
                Padding = new Thickness(0),
                MinHeight = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                IsEnabled = _output.Length > 0,
            };
            Brush clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            TabStrip.StyleButton(button, clear, clear, clear);
            ToolTipService.SetToolTip(button, title);
            AutomationProperties.SetName(button, title);
            AutomationProperties.SetItemStatus(button, "Collapsed");
            button.Click += (_, _) => Toggle(button);
            Children.Add(button);
        }

        private void Toggle(Button button)
        {
            _expanded = !_expanded;
            ((RotateTransform)_chevron.RenderTransform).Angle = _expanded ? 90 : 0;
            AutomationProperties.SetItemStatus(button, _expanded ? "Expanded" : "Collapsed");
            if (_expanded)
            {
                _outputView ??= OutputView(_output);
                Children.Add(_outputView);
            }
            else if (_outputView is not null)
            {
                Children.Remove(_outputView);
            }
        }

        /// <summary>The saved output: monospaced, selectable, scrolling sideways; from 10 lines on it also scrolls down
        /// (200 epx high).</summary>
        private static Border OutputView(string output)
        {
            bool tall = output.Count(c => c == '\n') >= 10;
            var text = new TextBlock
            {
                Text = output,
                FontFamily = new FontFamily(MonoFont),
                FontSize = 12,
                TextWrapping = TextWrapping.NoWrap,
                IsTextSelectionEnabled = true,
                Margin = new Thickness(8),
            };
            var scroll = new ScrollViewer
            {
                Content = text,
                HorizontalScrollMode = ScrollMode.Enabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollMode = tall ? ScrollMode.Enabled : ScrollMode.Disabled,
                VerticalScrollBarVisibility = tall ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
            };
            return new Border
            {
                Child = scroll,
                Height = tall ? 200 : double.NaN,
                Background = new SolidColorBrush(PaletteResources.Color("ModalInputColor")),
                BorderBrush = PaletteResources.Brush("SurfaceBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
            };
        }
    }
}

/// <summary>What a block of an answer's text part is.</summary>
internal enum AIChatBlockKind
{
    Heading,
    Item,
    Paragraph,
}

/// <summary>A block of a text part: a heading, a list item (its marker, "•" or "1.", and nesting level) or a paragraph,
/// with the space above it. Ported from AIChatMessageView.swift at ee39bcc (<c>AIChatBlock</c>, 444-520).</summary>
internal readonly record struct AIChatBlock(AIChatBlockKind Kind, string Text, string Marker, int Indent, bool AfterBlank)
{
    /// <summary>The gap above the block (none above the first).</summary>
    internal double GapAbove => Kind switch
    {
        AIChatBlockKind.Heading => 14,
        AIChatBlockKind.Item => AfterBlank ? 10 : 8,
        _ => 10,
    };

    /// <summary>The blocks of <paramref name="text"/>: "## Title" or an all-bold line is a heading, "- ", "* ", "+ " or
    /// "1. " starts an item, a line right under a paragraph or an item continues it, a blank line separates.</summary>
    internal static List<AIChatBlock> Split(string text)
    {
        var blocks = new List<AIChatBlock>();
        bool blank = false;
        foreach (string line in text.Split('\n'))
        {
            string trimmed = line.Trim(' ', '\t', '\r');
            if (trimmed.Length == 0)
            {
                blank = true;
                continue;
            }

            AIChatBlock block;
            if (Heading(trimmed) is { } heading)
            {
                block = new AIChatBlock(AIChatBlockKind.Heading, heading, "", 0, blank);
            }
            else if (Item(trimmed) is { } item)
            {
                int spaces = line.Length - line.TrimStart(' ').Length;
                block = new AIChatBlock(AIChatBlockKind.Item, item.Body, item.Marker, spaces / 2, blank);
            }
            else if (!blank && blocks.Count > 0 && blocks[^1].Kind != AIChatBlockKind.Heading)
            {
                // A line right under a paragraph or an item continues it.
                blocks[^1] = blocks[^1] with { Text = blocks[^1].Text + "\n" + trimmed };
                continue;
            }
            else
            {
                block = new AIChatBlock(AIChatBlockKind.Paragraph, trimmed, "", 0, blank);
            }

            blank = false;
            blocks.Add(block);
        }

        return blocks;
    }

    /// <summary>"## Title" → "Title"; a line that is all bold ("**Title**", "**Title:**") → "**Title**".</summary>
    private static string? Heading(string line)
    {
        int hashes = 0;
        while (hashes < line.Length && line[hashes] == '#')
            hashes++;
        if (hashes is >= 1 and <= 6 && hashes < line.Length && line[hashes] == ' ')
            return line[hashes..].Trim(' ', '\t');
        bool colon = line.EndsWith("**:", StringComparison.Ordinal);
        if (line.Length > 4 && line.StartsWith("**", StringComparison.Ordinal)
            && (colon || line.EndsWith("**", StringComparison.Ordinal))
            && !line[2..^(colon ? 3 : 2)].Contains("**", StringComparison.Ordinal))
            return line;
        return null;
    }

    /// <summary>"- text" / "* text" / "+ text" → ("•", "text"); "3. text" → ("3.", "text").</summary>
    private static (string Marker, string Body)? Item(string line)
    {
        if (line.Length >= 2 && line[0] is '-' or '*' or '+' && line[1] == ' ')
            return ("•", line[2..].Trim(' ', '\t'));
        int digits = 0;
        while (digits < line.Length && char.IsAsciiDigit(line[digits]))
            digits++;
        if (digits is >= 1 and <= 3 && line.Length >= digits + 2 && line[digits] == '.' && line[digits + 1] == ' ')
            return (line[..(digits + 1)], line[(digits + 2)..].Trim(' ', '\t'));
        return null;
    }
}
