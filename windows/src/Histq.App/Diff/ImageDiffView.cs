using System.Globalization;
using System.Numerics;
using Histq.App.Detail;
using Histq.App.Repo;
using Histq.App.Support;
using Histq.App.Theme;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace Histq.App.Diff;

/// <summary>
/// One side of an image's diff in the file's card, in the lines' place (ImageDiffCard, ImagePane and Checkerboard in
/// App/Diff/DiffView.swift at fa39b0c): Before and After next to each other, one pane when the file exists (or decodes)
/// on one side only. Each pane has its label (Before or After, the pixel size and the file size) centred above the
/// image, which is scaled down to fit, never up (one image pixel per epx), top-aligned over a checkerboard that shows
/// transparency, with a thin edge in its side's colour. Drawn with Win2D from pixels decoded off the UI thread
/// (<see cref="ImageDecode"/>); the bitmaps are made on the first draw and dropped by <see cref="Clear"/> and
/// <see cref="Release"/>. Mac's stacking of the panes one above the other in a narrow, tall panel is not ported.
/// </summary>
public sealed partial class ImageDiffView : UserControl
{
    private const double Spacing = 12;

    private readonly Grid _grid;
    private readonly ImagePane _before;
    private readonly ImagePane _after;

    public ImageDiffView()
    {
        _grid = new Grid { Padding = new Thickness(12), ColumnSpacing = Spacing };
        _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _before = new ImagePane("Before", PaletteResources.Color("DiffRemovedSignColor"));
        _after = new ImagePane("After", PaletteResources.Color("DiffAddedSignColor"));
        Grid.SetColumn(_after.Root, 1);
        _grid.Children.Add(_before.Root);
        _grid.Children.Add(_after.Root);
        Content = _grid;
    }

    /// <summary>Shows <paramref name="side"/>'s versions (a missing one's pane hidden). UI thread.</summary>
    internal void Show(ImageDiffSide side)
    {
        _before.Show(side.Before);
        _after.Show(side.After);
        bool both = side.Before is not null && side.After is not null;
        _grid.ColumnSpacing = both ? Spacing : 0;
        _grid.ColumnDefinitions[0].Width = side.Before is null ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        _grid.ColumnDefinitions[1].Width = side.After is null ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
    }

    /// <summary>Drops the images and their bitmaps (another file, a notice, the diff closed). UI thread.</summary>
    internal void Clear()
    {
        _before.Show(null);
        _after.Show(null);
    }

    /// <summary>The view is gone for good: its bitmaps are dropped and its Win2D canvases leave the tree.</summary>
    internal void Release()
    {
        _before.Release();
        _after.Release();
    }

    /// <summary>One image with its label: a label row over a Win2D canvas.</summary>
    private sealed class ImagePane
    {
        /// <summary>A checkerboard square, in epx.</summary>
        private const float Cell = 8;

        private readonly string _title;
        private readonly Color _edge;
        private readonly CanvasControl _canvas;
        private readonly TextBlock _detail;

        private DecodedImage? _image;
        private CanvasBitmap? _bitmap;
        private CanvasRenderTarget? _checkerTile;
        private CanvasImageBrush? _checker;
        private bool _released;

        public ImagePane(string title, Color tint)
        {
            _title = title;
            _edge = Color.FromArgb(153, tint.R, tint.G, tint.B);
            Root = new Grid { RowSpacing = 8, Visibility = Visibility.Collapsed };
            Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var label = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            label.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(tint),
            });
            _detail = new TextBlock
            {
                FontSize = 12,
                Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            label.Children.Add(_detail);
            Root.Children.Add(label);
            _canvas = new CanvasControl();
            Grid.SetRow(_canvas, 1);
            Root.Children.Add(_canvas);
            _canvas.Draw += OnDraw;
            _canvas.CreateResources += OnCreateResources;
        }

        public Grid Root { get; }

        /// <summary>Shows <paramref name="image"/> (null: hides the pane and drops its bitmap).</summary>
        public void Show(DecodedImage? image)
        {
            if (ReferenceEquals(image, _image) || _released)
                return;
            _image = image;
            DropBitmap();
            Root.Visibility = image is null ? Visibility.Collapsed : Visibility.Visible;
            if (image is not null)
            {
                CultureInfo culture = CultureInfo.CurrentCulture;
                string width = image.PixelWidth.ToString(culture);
                string height = image.PixelHeight.ToString(culture);
                _detail.Text = width + " × " + height + " · " + FileListView.FormatSize(image.ByteCount);
                AutomationProperties.SetName(_canvas, _title + ": " + width + " by " + height + " pixels");
            }

            _canvas.Invalidate();
        }

        public void Release()
        {
            if (_released)
                return;
            _released = true;
            _image = null;
            _canvas.Draw -= OnDraw;
            _canvas.CreateResources -= OnCreateResources;
            DropBitmap();
            DropChecker();
            _canvas.RemoveFromVisualTree();
        }

        /// <summary>A new device (or the first): the bitmaps are made again on the next draw.</summary>
        private void OnCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
        {
            DropBitmap();
            DropChecker();
        }

        private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
        {
            if (_image is not { } image || image.PixelWidth <= 0 || image.PixelHeight <= 0)
                return;
            double width = sender.ActualWidth;
            double height = sender.ActualHeight;
            if (width <= 1 || height <= 1)
                return;
            double scale = Math.Min(1, Math.Min(width / image.PixelWidth, height / image.PixelHeight));
            float drawnWidth = (float)Math.Max(1, image.PixelWidth * scale);
            float drawnHeight = (float)Math.Max(1, image.PixelHeight * scale);
            float x = (float)Math.Round((width - drawnWidth) / 2);
            var rect = new Rect(x, 0, drawnWidth, drawnHeight);

            _bitmap ??= CanvasBitmap.CreateFromBytes(
                sender, image.Pixels, image.Width, image.Height, DirectXPixelFormat.B8G8R8A8UIntNormalized, 96,
                CanvasAlphaMode.Premultiplied);
            CanvasImageBrush checker = _checker ?? MakeChecker(sender);
            checker.Transform = Matrix3x2.CreateTranslation(x, 0);
            CanvasDrawingSession ds = args.DrawingSession;
            ds.FillRectangle(rect, checker);
            ds.DrawImage(_bitmap, rect, _bitmap.Bounds, 1, CanvasImageInterpolation.HighQualityCubic);
            ds.DrawRectangle(x + 0.5f, 0.5f, drawnWidth - 1, drawnHeight - 1, _edge, 1);
        }

        /// <summary>Grey squares behind the image (white 0.4 and 0.55, as the Mac's), a 2 × 2 tile repeated.</summary>
        private CanvasImageBrush MakeChecker(ICanvasResourceCreator creator)
        {
            var tile = new CanvasRenderTarget(creator, 2 * Cell, 2 * Cell, 96);
            using (CanvasDrawingSession ds = tile.CreateDrawingSession())
            {
                ds.Clear(Color.FromArgb(255, 102, 102, 102));
                Color light = Color.FromArgb(255, 140, 140, 140);
                ds.FillRectangle(0, 0, Cell, Cell, light);
                ds.FillRectangle(Cell, Cell, Cell, Cell, light);
            }

            _checkerTile = tile;
            _checker = new CanvasImageBrush(creator, tile)
            {
                ExtendX = CanvasEdgeBehavior.Wrap,
                ExtendY = CanvasEdgeBehavior.Wrap,
            };
            return _checker;
        }

        private void DropBitmap()
        {
            _bitmap?.Dispose();
            _bitmap = null;
        }

        private void DropChecker()
        {
            _checker?.Dispose();
            _checker = null;
            _checkerTile?.Dispose();
            _checkerTile = null;
        }
    }
}
