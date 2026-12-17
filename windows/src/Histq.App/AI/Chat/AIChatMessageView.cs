// One line of the AI chat (structure from Dblore's `AIMessageView`): the user's text in a bubble on the right, the
// assistant's on the left, an error in the error tone. The assistant's text is inline Markdown with links stripped
// (`AIChatText.Spans`); fenced code blocks are split out into a monospaced box that scrolls sideways, with a Copy button.
// The user's, a tool's and an error's text are shown verbatim: they hold repository names and git's messages, which must
// never turn into Markdown. A tool call is one line ("Ran git log -n 3 · 3 commits", `AIChatModel.ToolRowTitle`) that
// expands on click to its saved output. A settings tool call shows as a card (`SettingCard`) of catalog text only.
// Ported from AIChatMessageView.swift at ee39bcc (the roomier answer style of 0a36216 / cecb605: headings a little
// bigger, list items rows apart, a softer white with taller lines; AIChatSettingCard 183-333, fcbd257).
//
// Windows:
// - Each block of an answer's text part (a heading, a list item, a paragraph; `AIChatBlock`, ported from the Swift
//   file's `AIChatBlock.split`) is its own TextBlock of Runs (never a Hyperlink: no span carries a URL), as the Mac's
//   VStack of one Text per block; the parts and blocks are one stack, a part's first piece 8 epx below the one before.
// - While the answer streams (`SetEntry` on each `AIChatModel.TextUpdated`), only its tail is parsed again
//   (`AnswerParse`, M11 task 14.1): the text before its last closed fence is never split again, and in the text part
//   that grew only the lines from its next-to-last block on, with the same result as a whole parse. Then only what
//   changed is drawn again: the pieces before the first one that differs keep their views, a code card still open gets
//   its text in place, and only the changed blocks are parsed (`AIChatText.Spans`) and filled again, so a streamed
//   piece lays out the answer's last block or two, not the whole answer.
// - A settings card is drawn again when its entry changes and when the chat panel tells it to (`RefreshSettingCard`: a
//   model change, a new catalog snapshot), only when its status changed. Its texts are the catalog's, made safe to
//   show (`DisplayText.Sanitize`) all the same; its buttons act through the model (`ApplySetting`, `CancelSetting`,
//   `RevealSetting`) in the click's frame.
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
        SettingCard,
    }

    private Kind _kind;

    /// <summary>The answer's text as drawn, its parse (<see cref="AnswerParse"/>), its pieces as drawn (a text part's
    /// block, a code part) and their views (in the answer's stack), index for index.</summary>
    private string _answerText = "";
    private readonly AnswerParse _parse = new();
    private readonly List<Piece> _pieces = [];
    private readonly List<FrameworkElement> _pieceViews = [];
    private StackPanel? _answer;

    /// <summary>The chat a setting card's buttons act on; null draws a card without them.</summary>
    private readonly AIChatModel? _model;
    private SettingCard? _card;

    internal AIChatMessageView(AIChatEntry entry, AIChatModel? model = null)
    {
        Entry = entry;
        _model = model;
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
        {
            RefreshSettingCard();
            return;
        }

        Entry = entry;
        if (_kind == Kind.Answer && KindOf(entry) == Kind.Answer)
            ShowAnswer(entry.Text);
        else
            Build();
        QaTextDrawn(entry.Id, entry.Text.Length);
    }

    /// <summary>Shows <paramref name="entry"/>: the same entry's new state as <see cref="SetEntry"/> draws it, another
    /// entry built whole (the chat list reuses this view for another entry once its own went out of view).</summary>
    internal void Show(AIChatEntry entry)
    {
        if (entry.Id == Entry.Id)
        {
            SetEntry(entry);
            return;
        }

        Entry = entry;
        Build();
        if (_kind == Kind.Answer)
            QaTextDrawn(entry.Id, entry.Text.Length);
    }

    /// <summary>QA: the entry's text was drawn (a text update, or an answer's view made with its text),
    /// <paramref name="length"/> UTF-16 units of it; the chat probe stamps the next CompositionTarget.Rendering (task
    /// 7.5).</summary>
    partial void QaTextDrawn(Guid entryId, int length);

    /// <summary>A setting card checks its status again (a refused Apply, a new catalog snapshot) and is drawn again when
    /// it changed.</summary>
    internal void RefreshSettingCard() => _card?.Refresh(Entry);

    private static Kind KindOf(AIChatEntry entry) => entry switch
    {
        { Role: AIChatEntryRole.Tool, ToolCall: { } call } when SettingCard.Shows(entry, call) => Kind.SettingCard,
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
        _answerText = "";
        _parse.Reset();
        _pieces.Clear();
        _pieceViews.Clear();
        _answer = null;
        _card = null;
        _kind = KindOf(Entry);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        switch (_kind)
        {
            case Kind.SettingCard:
                _card = new SettingCard(_model);
                _card.Refresh(Entry);
                Children.Add(_card);
                break;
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
                _answer = new StackPanel();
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

    /// <summary>
    /// Draws the answer <paramref name="text"/>: parsed again only from its tail when it grew from the text drawn (the
    /// streaming case; <see cref="AnswerParse"/>), else whole; then the pieces before the first changed one keep their
    /// views, a code card of the same language takes its new text in place, and only the changed blocks are filled
    /// again, each its own text element, so a streamed piece lays out the answer's last block, not the whole answer.
    /// </summary>
    private void ShowAnswer(string text)
    {
        if (_answer is null)
            return;
        if (!text.StartsWith(_answerText, StringComparison.Ordinal))
            _parse.Reset();
        _answerText = text;
        List<Piece> pieces = _parse.Update(text);
        int same = 0;
        while (same < pieces.Count && same < _pieces.Count && pieces[same] == _pieces[same])
            same++;
        for (int index = same; index < pieces.Count; index++)
        {
            Piece piece = pieces[index];
            FrameworkElement? old = index < _pieceViews.Count ? _pieceViews[index] : null;
            FrameworkElement view = (piece.Code, old) switch
            {
                ({ } code, CodeCard kept) when string.Equals(kept.CodeLanguage, code.Language, StringComparison.Ordinal)
                    => kept.Show(code.Value),
                ({ } code, _) => new CodeCard(code.Language).Show(code.Value),
                (null, TextBlock kept) when piece.Block is { } block => FillBlock(kept, block),
                _ when piece.Block is { } block => FillBlock(new TextBlock(), block),
                _ => new Grid(),
            };
            view.Margin = PieceMargin(piece, index);
            if (old is null)
            {
                _pieceViews.Add(view);
                _answer.Children.Add(view);
            }
            else if (!ReferenceEquals(old, view))
            {
                _pieceViews[index] = view;
                _answer.Children[index] = view;
            }
        }

        // A piece gone (the answer replaced at the turn's end, a tool call clearing its step's text).
        while (_pieceViews.Count > pieces.Count)
        {
            _pieceViews.RemoveAt(_pieceViews.Count - 1);
            _answer.Children.RemoveAt(_answer.Children.Count - 1);
        }

        _pieces.Clear();
        _pieces.AddRange(pieces);
    }

    /// <summary>The space above a piece: none above the answer's first, 8 epx above a part's first (the parts' spacing),
    /// else its block's own gap (<see cref="AIChatBlock.GapAbove"/>); a block's list indent on the left.</summary>
    private static Thickness PieceMargin(Piece piece, int index)
    {
        double top = index == 0 ? 0 : piece.PartStart ? 8 : piece.Block?.GapAbove ?? 8;
        return new Thickness((piece.Block?.Indent ?? 0) * 14, top, 0, 0);
    }

    /// <summary>One piece of the answer: a block of a text part (<paramref name="Block"/>) or a code part
    /// (<paramref name="Code"/>); <paramref name="PartStart"/>: the first piece of its part.</summary>
    private readonly record struct Piece(AIChatBlock? Block, AIChatSegment.Code? Code, bool PartStart);

    /// <summary>
    /// The answer's parse, kept between updates so a growing answer is parsed only from its tail, with the same result
    /// as a whole parse (<see cref="AIChatText.Split"/>, then <see cref="AIChatBlock.Split(string)"/> per text part):
    /// <list type="bullet">
    /// <item>Parts: the text up to the end of the last closed fence (its line ended) is split once: what follows a
    /// closed fence line splits the same alone as after it, so only the text after it is split again.</item>
    /// <item>Blocks: in a text part that grew (its new value starts with the old one), only the lines from its
    /// next-to-last block's first line are split again: a line added or completed changes at most the last block and the
    /// one before it (a line that stops being a heading joins the block above), and that block's first line, complete,
    /// starts a block whatever came before, so only its blank-line flag is taken from the old parse.</item>
    /// </list>
    /// Any other change (the text replaced) is parsed whole after <see cref="Reset"/>. Pure but for its state.
    /// </summary>
    private sealed class AnswerParse
    {
        /// <summary>The end of the text's last closed fence line (after its line break); 0 for none.</summary>
        private int _fenceCut;

        /// <summary>The parts of the text before <see cref="_fenceCut"/>, each with its blocks.</summary>
        private readonly List<Part> _stable = [];

        /// <summary>The parts after <see cref="_fenceCut"/> as last parsed.</summary>
        private List<Part> _tail = [];

        internal void Reset()
        {
            _fenceCut = 0;
            _stable.Clear();
            _tail = [];
        }

        /// <summary>The pieces of <paramref name="text"/>, which starts with the text of the last update (else
        /// <see cref="Reset"/> first).</summary>
        internal List<Piece> Update(string text)
        {
            string tailText = text[_fenceCut..];
            IReadOnlyList<AIChatSegment> segments = AIChatText.Split(tailText);
            var tail = new List<Part>(segments.Count);
            for (int index = 0; index < segments.Count; index++)
            {
                Part? old = index < _tail.Count ? _tail[index] : null;
                tail.Add(segments[index] switch
                {
                    AIChatSegment.Text part => Part.OfText(part.Value, old),
                    AIChatSegment.Code code => Part.OfCode(code),
                    _ => Part.OfCode(new AIChatSegment.Code(null, "", Open: false)),
                });
            }

            _tail = tail;
            var pieces = new List<Piece>();
            foreach (Part part in _stable.Concat(_tail))
                part.AddPieces(pieces);

            // The parts up to the last closed fence line of the tail (its line ended) are final from now on.
            if (LastFenceCut(tailText) is { } cut and > 0)
            {
                int count = AIChatText.Split(tailText[..cut]).Count;
                _stable.AddRange(_tail.Take(count));
                _tail = [.. _tail.Skip(count)];
                _fenceCut += cut;
            }

            return pieces;
        }

        /// <summary>The offset after the line break of <paramref name="text"/>'s last closing fence line, scanned as
        /// <see cref="AIChatText.Split"/> scans (a line trimmed to <c>```</c> closes a fence, one starting with it opens
        /// one); null when no closed fence line has its line break yet.</summary>
        private static int? LastFenceCut(string text)
        {
            int? cut = null;
            bool inCode = false;
            int start = 0;
            while (start < text.Length)
            {
                int end = text.IndexOf('\n', start);
                if (end < 0)
                    break;
                ReadOnlySpan<char> line = text.AsSpan(start, end - start).Trim();
                if (inCode)
                {
                    if (line.SequenceEqual("```"))
                    {
                        inCode = false;
                        cut = end + 1;
                    }
                }
                else if (line.StartsWith("```", StringComparison.Ordinal))
                {
                    inCode = true;
                }

                start = end + 1;
            }

            return cut;
        }

        /// <summary>A part: a text part's value with its blocks and their first lines' offsets, or a code part.</summary>
        private sealed class Part
        {
            private readonly AIChatSegment.Code? _code;
            private readonly string _value = "";
            private readonly List<AIChatBlock> _blocks = [];
            private readonly List<int> _starts = [];

            private Part(AIChatSegment.Code code) => _code = code;

            private Part(string value, List<AIChatBlock> blocks, List<int> starts)
            {
                _value = value;
                _blocks = blocks;
                _starts = starts;
            }

            internal static Part OfCode(AIChatSegment.Code code) => new(code);

            /// <summary>A text part of <paramref name="value"/>: when it grew from <paramref name="old"/>'s, its blocks
            /// before the next-to-last are kept and only the rest is split again.</summary>
            internal static Part OfText(string value, Part? old)
            {
                if (old is { _code: null, _blocks.Count: >= 2 } grown
                    && value.StartsWith(grown._value, StringComparison.Ordinal))
                {
                    int keep = grown._blocks.Count - 2;
                    int from = grown._starts[keep];
                    (List<AIChatBlock> rest, List<int> restStarts) = AIChatBlock.SplitWithStarts(value[from..]);
                    if (rest.Count > 0)
                    {
                        List<AIChatBlock> blocks = [.. grown._blocks.Take(keep), rest[0] with { AfterBlank = grown._blocks[keep].AfterBlank }];
                        blocks.AddRange(rest.Skip(1));
                        List<int> starts = [.. grown._starts.Take(keep), .. restStarts.Select(start => start + from)];
                        return new Part(value, blocks, starts);
                    }
                }

                (List<AIChatBlock> all, List<int> allStarts) = AIChatBlock.SplitWithStarts(value);
                return new Part(value, all, allStarts);
            }

            internal void AddPieces(List<Piece> pieces)
            {
                if (_code is { } code)
                {
                    pieces.Add(new Piece(null, code, PartStart: true));
                    return;
                }

                for (int index = 0; index < _blocks.Count; index++)
                    pieces.Add(new Piece(_blocks[index], null, PartStart: index == 0));
            }
        }
    }

    private static Brush? s_body;

    private static Brush? s_heading;

    /// <summary>A block of a text part as its own text element (<paramref name="text"/>, new or the block's element
    /// before it changed), in a softer white with taller lines: a heading a little bigger, a list item's marker in the
    /// secondary tone.</summary>
    private static TextBlock FillBlock(TextBlock text, AIChatBlock block)
    {
        bool heading = block.Kind == AIChatBlockKind.Heading;
        text.IsTextSelectionEnabled = true;
        text.TextWrapping = TextWrapping.Wrap;
        text.LineHeight = 20;
        text.FontSize = heading ? 15 : 14;
        text.FontWeight = heading ? FontWeights.SemiBold : FontWeights.Normal;
        text.Foreground = heading
            ? s_heading ??= new SolidColorBrush(Microsoft.UI.Colors.White)
            : s_body ??= new SolidColorBrush(Color.FromArgb(219, 255, 255, 255));
        text.Inlines.Clear();
        if (block.Kind == AIChatBlockKind.Item)
            text.Inlines.Add(new Run { Text = block.Marker + "  ", Foreground = Secondary });

        foreach (AIChatSpan span in AIChatText.Spans(block.Text))
            AddSpan(text.Inlines, span);
        return text;
    }

    /// <summary>A span as Runs, its line breaks as LineBreaks: bold, italic and code styles only, never a link.</summary>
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

    // MARK: Setting card

    /// <summary>
    /// A settings tool call that went through (<c>propose_setting_change</c>, <c>show_setting</c>): the setting's title
    /// and Settings path, and for a proposal waiting for the user the change "3 min → 10 min" with Apply / Cancel ("Already
    /// set" once its value became the current one, Windows only). Every
    /// text comes from <see cref="AISettingsCatalog"/> (the call's arguments only pick the row; a value the catalog no
    /// longer allows makes the card "Can't be applied any more"), so no model text reaches it. A locked row shows a lock
    /// and Open in Settings. A saved chat's row the catalog does not have (a Mac row, an Appearance one) shows
    /// "Setting" and "Can't be applied any more", without buttons.
    /// </summary>
    private sealed class SettingCard : Grid
    {
        private readonly AIChatModel? _model;
        private Status? _shown;

        internal SettingCard(AIChatModel? model)
        {
            _model = model;
            Padding = new Thickness(10, 8, 10, 8);
            CornerRadius = new CornerRadius(12);
            Background = new SolidColorBrush(PaletteResources.Color("BgCardColor"));
            BorderBrush = PaletteResources.Brush("SurfaceBorderBrush");
            BorderThickness = new Thickness(1);
            HorizontalAlignment = HorizontalAlignment.Stretch;
        }

        /// <summary>What the card says.</summary>
        private enum Note
        {
            /// <summary>A proposal waiting for Apply or Cancel: <see cref="Status.Current"/> →
            /// <see cref="Status.New"/>.</summary>
            Pending,
            Applied,
            Cancelled,
            AlreadySet,
            Unavailable,
            Locked,

            /// <summary><c>show_setting</c> on a changeable row: "Currently …" (nothing before the values were
            /// read).</summary>
            Shown,
        }

        /// <summary>The card's row (null: the catalog does not have it), its note and the labels it shows.</summary>
        private sealed record Status(
            string? Id, string Title, string? Path, Note Note, string? Current = null, string? New = null);

        /// <summary>A successful settings call other than <c>get_settings</c> (a tool row "Read settings").</summary>
        internal static bool Shows(AIChatEntry entry, AIToolCall call) =>
            AISettingsTools.IsSettingsTool(call.Name)
            && !string.Equals(call.Name, "get_settings", StringComparison.Ordinal) && !entry.IsError;

        /// <summary>Draws <paramref name="entry"/>'s card when its status changed.</summary>
        internal void Refresh(AIChatEntry entry)
        {
            Status status = StatusOf(entry);
            if (status == _shown)
                return;
            _shown = status;
            Children.Clear();
            Children.Add(Content(entry.Id, status));
        }

        private Status StatusOf(AIChatEntry entry)
        {
            AIToolCall? call = entry.ToolCall;
            if (AISettingsCatalog.RowOf(AIChatModel.SettingId(call)) is not { } row)
                return new Status(null, "Setting", null, Note.Unavailable);
            string title = DisplayText.Sanitize(row.Descriptor.Title);
            string path = DisplayText.Sanitize(row.Location.Path);
            if (row.Descriptor.Locked)
                return new Status(row.Id, title, path, Note.Locked);
            string? current = AISettingsCatalog.CurrentLabel(row.Id) is { } label ? DisplayText.Sanitize(label) : null;
            switch (entry.SettingState)
            {
                case AIChatSettingState.Proposed:
                    if (_model?.IsSettingFailed(entry.Id) == true || current is null
                        || AIChatModel.Proposal(call) is not { } proposal
                        || AISettingsCatalog.Label(row.Id, proposal.Value) is not { } next)
                        return new Status(row.Id, title, path, Note.Unavailable);
                    // Windows: a proposal whose value became the current one has nothing to apply (the saved state
                    // stays proposed, so a later change of the setting offers Apply again).
                    if (AISettingsCatalog.IsCurrent(row.Id, proposal.Value))
                        return new Status(row.Id, title, path, Note.AlreadySet);
                    return new Status(row.Id, title, path, Note.Pending, current, DisplayText.Sanitize(next));
                case AIChatSettingState.Applied:
                    return new Status(row.Id, title, path, Note.Applied);
                case AIChatSettingState.Cancelled:
                    return new Status(row.Id, title, path, Note.Cancelled);
                default:
                    if (string.Equals(call?.Name, "propose_setting_change", StringComparison.Ordinal))
                    {
                        Note note = string.Equals(entry.ToolOutput, AISettingsTools.AlreadySet, StringComparison.Ordinal)
                            ? Note.AlreadySet
                            : Note.Unavailable;
                        return new Status(row.Id, title, path, note);
                    }

                    return new Status(row.Id, title, path, Note.Shown, current);
            }
        }

        private StackPanel Content(Guid entryId, Status status)
        {
            var stack = new StackPanel { Spacing = 8 };
            stack.Children.Add(Header(status));
            if (Line(status) is { } line)
                stack.Children.Add(line);
            if (status.Id is not null && _model is { } model)
                stack.Children.Add(Buttons(model, entryId, status));
            return stack;
        }

        private static Grid Header(Status status)
        {
            var grid = new Grid { ColumnSpacing = 6 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var icon = new FontIcon
            {
                // Segoe Fluent Icons: Lock, Settings.
                Glyph = status.Note == Note.Locked ? "" : "",
                FontSize = 13,
                Foreground = Secondary,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 3, 0, 0),
            };
            AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            grid.Children.Add(icon);
            var texts = new StackPanel { Spacing = 2 };
            texts.Children.Add(new TextBlock
            {
                Text = status.Title,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            });
            if (status.Path is { } path)
            {
                texts.Children.Add(new TextBlock
                {
                    Text = path,
                    FontSize = 12,
                    Foreground = Secondary,
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            SetColumn(texts, 1);
            grid.Children.Add(texts);
            return grid;
        }

        private static FrameworkElement? Line(Status status) => status.Note switch
        {
            Note.Pending => Change(status.Current ?? "", status.New ?? ""),
            Note.Applied => NoteLine("Applied", "", new SolidColorBrush(PaletteResources.Color("SuccessColor"))),
            Note.Cancelled => NoteLine("Cancelled", "", null),
            Note.AlreadySet => NoteLine("Already set", "", null),
            Note.Unavailable => NoteLine("Can't be applied any more", "", null),
            Note.Locked => NoteLine("Only you can change this in Settings", null, null),
            Note.Shown when status.Current is { } current => NoteLine($"Currently {current}", null, null),
            _ => null,
        };

        /// <summary>"Regular → Compact": the current value in the secondary tone, the new one in medium weight.</summary>
        private static TextBlock Change(string current, string next)
        {
            var text = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap };
            text.Inlines.Add(new Run { Text = current, Foreground = Secondary });
            text.Inlines.Add(new Run { Text = "  →  ", Foreground = Secondary });
            text.Inlines.Add(new Run { Text = next, FontWeight = FontWeights.Medium });
            AutomationProperties.SetName(text, $"{current} to {next}");
            return text;
        }

        private static StackPanel NoteLine(string text, string? glyph, Brush? tint)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            if (glyph is not null)
            {
                var icon = new FontIcon
                {
                    Glyph = glyph,
                    FontSize = 12,
                    Foreground = tint ?? Secondary,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
                line.Children.Add(icon);
            }

            line.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 13,
                Foreground = Secondary,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            });
            return line;
        }

        /// <summary>Apply and Cancel for a pending proposal, then Open in Settings (a locked row) or Show in Settings, in
        /// one row. Windows: the Mac stacks them when the card is too narrow; here they stay in one row.</summary>
        private static StackPanel Buttons(AIChatModel model, Guid entryId, Status status)
        {
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            if (status.Note == Note.Pending)
            {
                buttons.Children.Add(Button("Apply", "Change this setting", "Apply the setting change", prominent: true,
                    () => model.ApplySetting(entryId)));
                buttons.Children.Add(Button("Cancel", "Keep the setting as it is", "Cancel the setting change",
                    prominent: false, () => model.CancelSetting(entryId)));
            }

            bool open = status.Note == Note.Locked;
            string help = open ? "Open this setting in Settings" : "Show this setting in Settings";
            buttons.Children.Add(Button(open ? "Open in Settings" : "Show in Settings", help, help, prominent: false,
                () => model.RevealSetting(entryId)));
            return buttons;
        }

        private static Button Button(string title, string tip, string name, bool prominent, Action click)
        {
            Button button = PrUi.TextButton(title, prominent);
            ToolTipService.SetToolTip(button, tip);
            AutomationProperties.SetName(button, name);
            button.Click += (_, _) => click();
            return button;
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
    internal static List<AIChatBlock> Split(string text) => SplitWithStarts(text).Blocks;

    /// <summary><see cref="Split(string)"/>, with the offset in <paramref name="text"/> of each block's first line
    /// (Windows: what the answer's tail parse starts again from).</summary>
    internal static (List<AIChatBlock> Blocks, List<int> Starts) SplitWithStarts(string text)
    {
        var blocks = new List<AIChatBlock>();
        var starts = new List<int>();
        bool blank = false;
        int offset = 0;
        foreach (string line in text.Split('\n'))
        {
            int lineStart = offset;
            offset += line.Length + 1;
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
            starts.Add(lineStart);
        }

        return (blocks, starts);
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
