using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PCLCS.Ai;

internal sealed class AiSkinEditor : Window
{
    private readonly bool _english;
    private readonly Stack<byte[]> _undo = new();
    private readonly Stack<byte[]> _redo = new();
    private readonly TextBox _color = new() { Text = "#202020", Width = 100, Margin = new Thickness(4) };
    private readonly CheckBox _eraser = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4) };
    private readonly CheckBox _slim = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8) };
    private readonly Image _canvas = new() { Stretch = Stretch.Fill, Cursor = Cursors.Cross };
    private readonly Image _preview = new() { Width = 256, Height = 256, Stretch = Stretch.Fill };
    private byte[] _pixels = new byte[64 * 64 * 4];

    internal bool Slim => _slim.IsChecked == true;
    private string T(string zh, string en) => _english ? en : zh;

    internal AiSkinEditor(Window owner, bool english, string? path, bool slim)
    {
        Owner = owner;
        _english = english;
        Title = T("皮肤像素编辑器", "Skin pixel editor");
        Width = 830;
        Height = 650;
        MinWidth = 560;
        MinHeight = 480;
        FontFamily = owner.FontFamily;
        FontSize = owner.FontSize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _eraser.Content = T("橡皮", "Eraser");
        _slim.Content = T("细手臂 (Alex)", "Slim arms (Alex)");
        _slim.IsChecked = slim;
        var root = new DockPanel { Margin = new Thickness(12) };
        var toolbar = new WrapPanel();
        DockPanel.SetDock(toolbar, Dock.Top);
        root.Children.Add(toolbar);
        Add(toolbar, T("打开 PNG", "Open PNG"), Open);
        Add(toolbar, T("空白", "Blank"), () => { Remember(); _pixels = new byte[_pixels.Length]; Refresh(); });
        Add(toolbar, T("撤销", "Undo"), () => Travel(_undo, _redo));
        Add(toolbar, T("重做", "Redo"), () => Travel(_redo, _undo));
        toolbar.Children.Add(_color);
        toolbar.Children.Add(_eraser);
        toolbar.Children.Add(_slim);
        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        Add(footer, T("另存为 PNG", "Export PNG"), SaveAs);
        Add(footer, T("完成", "Done"), () => DialogResult = true);
        Add(footer, T("取消", "Cancel"), () => DialogResult = false);
        var previewPanel = new StackPanel { Width = 270, Margin = new Thickness(10, 0, 0, 0) };
        DockPanel.SetDock(previewPanel, Dock.Right);
        root.Children.Add(previewPanel);
        previewPanel.Children.Add(new TextBlock { Text = T("正面与背面预览", "Front and back preview"), Margin = new Thickness(8) });
        previewPanel.Children.Add(_preview);
        previewPanel.Children.Add(new TextBlock
        {
            Text = T("使用十六进制颜色。右键可取色。编辑完成后可另存，或在 AI 对话里应用。",
                "Use a hex color. Right-click to sample a pixel. Export the finished skin or apply it in AI chat."),
            Margin = new Thickness(8), TextWrapping = TextWrapping.Wrap
        });
        var view = new Viewbox { Stretch = Stretch.Uniform, Margin = new Thickness(0, 8, 0, 8) };
        view.Child = new Border { Width = 512, Height = 512, Background = Checkerboard(), Child = _canvas };
        root.Children.Add(view);
        Content = root;
        RenderOptions.SetBitmapScalingMode(_canvas, BitmapScalingMode.NearestNeighbor);
        RenderOptions.SetBitmapScalingMode(_preview, BitmapScalingMode.NearestNeighbor);
        _slim.Click += (_, _) => Refresh();
        _canvas.MouseLeftButtonDown += (_, e) => { Remember(); _canvas.CaptureMouse(); Paint(e); };
        _canvas.MouseMove += (_, e) => { if (_canvas.IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed) Paint(e); };
        _canvas.MouseLeftButtonUp += (_, _) => _canvas.ReleaseMouseCapture();
        _canvas.MouseRightButtonDown += (_, e) =>
        {
            var i = Pixel(e);
            _color.Text = $"#{_pixels[i + 2]:X2}{_pixels[i + 1]:X2}{_pixels[i]:X2}";
            _eraser.IsChecked = false;
        };
        if (path != null) Load(path);
        else Refresh();
    }

    private static void Add(Panel panel, string label, Action click)
    {
        var button = new Button { Content = label, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(4) };
        button.Click += (_, _) => click();
        panel.Children.Add(button);
    }

    private static Brush Checkerboard()
    {
        var drawing = new DrawingGroup();
        drawing.Children.Add(new GeometryDrawing(Brushes.Gainsboro, null, new RectangleGeometry(new Rect(0, 0, 16, 16))));
        drawing.Children.Add(new GeometryDrawing(Brushes.White, null, new RectangleGeometry(new Rect(0, 0, 8, 8))));
        drawing.Children.Add(new GeometryDrawing(Brushes.White, null, new RectangleGeometry(new Rect(8, 8, 8, 8))));
        return new DrawingBrush(drawing)
        {
            ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, 16, 16), TileMode = TileMode.Tile
        };
    }

    private void Open()
    {
        var dialog = new OpenFileDialog { Filter = "PNG|*.png" };
        if (dialog.ShowDialog(this) != true) return;
        try { Load(dialog.FileName); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, Title); }
    }

    private void Load(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length > 1024 * 1024) throw new InvalidDataException("Skin PNG is too large.");
        var image = new PngBitmapDecoder(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        if (image.PixelWidth != 64 || image.PixelHeight is not (32 or 64))
            throw new InvalidDataException("Choose a 64×64 or 64×32 PNG skin.");
        var pixels = new byte[_pixels.Length];
        new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, 64 * 4, 0);
        if (image.PixelHeight == 32)
        {
            MirrorLegacyLimb(pixels, 0, 16, 16, 48);
            MirrorLegacyLimb(pixels, 40, 16, 32, 48);
        }
        Remember();
        _pixels = pixels;
        Refresh();
    }

    private static void MirrorLegacyLimb(byte[] pixels, int sx, int sy, int dx, int dy)
    {
        foreach (var (source, dest, top, width, height) in new[]
        {
            (4, 4, 0, 4, 4), (8, 8, 0, 4, 4), (0, 8, 4, 4, 12),
            (4, 4, 4, 4, 12), (8, 0, 4, 4, 12), (12, 12, 4, 4, 12)
        })
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    Array.Copy(pixels, ((sy + top + y) * 64 + sx + source + width - x - 1) * 4,
                        pixels, ((dy + top + y) * 64 + dx + dest + x) * 4, 4);
    }

    private void Remember()
    {
        if (_undo.Count >= 50)
        {
            var recent = _undo.Take(49).Reverse().ToArray();
            _undo.Clear();
            foreach (var frame in recent) _undo.Push(frame);
        }
        _undo.Push((byte[])_pixels.Clone());
        _redo.Clear();
    }

    private void Travel(Stack<byte[]> from, Stack<byte[]> to)
    {
        if (from.Count == 0) return;
        to.Push(_pixels);
        _pixels = from.Pop();
        Refresh();
    }

    private int Pixel(MouseEventArgs e)
    {
        var point = e.GetPosition(_canvas);
        int x = Math.Max(0, Math.Min(63, (int)(point.X * 64 / _canvas.ActualWidth)));
        int y = Math.Max(0, Math.Min(63, (int)(point.Y * 64 / _canvas.ActualHeight)));
        return (y * 64 + x) * 4;
    }

    private void Paint(MouseEventArgs e)
    {
        var index = Pixel(e);
        Color color;
        try { color = _eraser.IsChecked == true ? Color.FromArgb(0, 0, 0, 0) : (Color)ColorConverter.ConvertFromString(_color.Text); }
        catch (FormatException) { return; }
        _pixels[index] = color.B;
        _pixels[index + 1] = color.G;
        _pixels[index + 2] = color.R;
        _pixels[index + 3] = color.A;
        Refresh();
    }

    internal void ReplaceColor(Color from, Color to)
    {
        Remember();
        for (int i = 0; i < _pixels.Length; i += 4)
            if (_pixels[i + 3] != 0 && _pixels[i] == from.B && _pixels[i + 1] == from.G && _pixels[i + 2] == from.R)
            {
                _pixels[i] = to.B;
                _pixels[i + 1] = to.G;
                _pixels[i + 2] = to.R;
            }
        Refresh();
    }

    private BitmapSource Bitmap() => BitmapSource.Create(64, 64, 96, 96, PixelFormats.Bgra32, null, _pixels, 64 * 4);

    private void Refresh()
    {
        _canvas.Source = Bitmap();
        const int w = 36;
        var result = new byte[w * 36 * 4];
        var arm = Slim ? 3 : 4;
        void Copy(int sx, int sy, int width, int height, int x, int y)
        {
            for (int row = 0; row < height; row++)
                for (int col = 0; col < width; col++)
                {
                    var source = ((sy + row) * 64 + sx + col) * 4;
                    var destination = ((y + row) * w + x + col) * 4;
                    var alpha = _pixels[source + 3] / 255.0;
                    if (alpha == 0) continue;
                    var baseAlpha = result[destination + 3] / 255.0;
                    var blendedAlpha = alpha + baseAlpha * (1 - alpha);
                    for (int channel = 0; channel < 3; channel++)
                        result[destination + channel] = (byte)((_pixels[source + channel] * alpha +
                            result[destination + channel] * baseAlpha * (1 - alpha)) / blendedAlpha);
                    result[destination + 3] = (byte)(blendedAlpha * 255);
                }
        }
        for (int back = 0; back <= 1; back++)
        {
            var x = 4 + back * 18;
            var armOffset = back * (arm + 4);
            Copy(8 + back * 16, 8, 8, 8, x, 2);
            Copy(40 + back * 16, 8, 8, 8, x, 2);
            Copy(20 + back * 12, 20, 8, 12, x, 10);
            Copy(20 + back * 12, 36, 8, 12, x, 10);
            Copy(44 + armOffset, 20, arm, 12, back == 0 ? x - arm : x + 8, 10);
            Copy(44 + armOffset, 36, arm, 12, back == 0 ? x - arm : x + 8, 10);
            Copy(36 + armOffset, 52, arm, 12, back == 0 ? x + 8 : x - arm, 10);
            Copy(52 + armOffset, 52, arm, 12, back == 0 ? x + 8 : x - arm, 10);
            Copy(4 + back * 8, 20, 4, 12, back == 0 ? x : x + 4, 22);
            Copy(4 + back * 8, 36, 4, 12, back == 0 ? x : x + 4, 22);
            Copy(20 + back * 8, 52, 4, 12, back == 0 ? x + 4 : x, 22);
            Copy(4 + back * 8, 52, 4, 12, back == 0 ? x + 4 : x, 22);
        }
        _preview.Source = BitmapSource.Create(w, 36, 96, 96, PixelFormats.Bgra32, null, result, w * 4);
    }

    private void SaveAs()
    {
        var dialog = new SaveFileDialog { Filter = "PNG|*.png", FileName = "skin.png" };
        if (dialog.ShowDialog(this) != true) return;
        try { WritePng(dialog.FileName); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, Title); }
    }

    private void WritePng(string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(Bitmap()));
        using var output = File.Create(path);
        encoder.Save(output);
    }

    internal string ExportTemporary()
    {
        var path = Path.Combine(Path.GetTempPath(), "PCL-AI-skin-" + Guid.NewGuid().ToString("N") + ".png");
        WritePng(path);
        return path;
    }
}
