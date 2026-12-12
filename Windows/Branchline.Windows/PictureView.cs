using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;
using System.Xml.Linq;
using Branchline.Core;
using SharpVectors.Converters;
using SharpVectors.Renderers.Wpf;

namespace Branchline.Windows;

public sealed class PictureView : Grid
{
    internal static bool Supports(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp" or ".tif" or ".tiff" or ".ico" or ".heic" or ".avif" or ".svg";

    internal static ImageSource? Decode(byte[] bytes, string path)
    {
        if (bytes.Length is 0 or > 16 * 1024 * 1024) return null;
        using var stream = new MemoryStream(bytes, false);
        if (Path.GetExtension(path).Equals(".svg", StringComparison.OrdinalIgnoreCase))
        {
            if (bytes.Length > 2_097_152) return null;
            using var xml = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var doc = XElement.Load(xml);
            if (doc.Name.LocalName != "svg") return null;
            // Keep the renderer offline. Only static shapes and local paint references are supported.
            int nodes = 0;
            foreach (var node in doc.DescendantsAndSelf())
            {
                if (++nodes > 25000 || node.Ancestors().Take(80).Count() >= 80) return null;
                if (node.Name.LocalName is not ("svg" or "g" or "defs" or "path" or "rect" or "ellipse" or "circle" or
                    "line" or "polygon" or "polyline" or "linearGradient" or "radialGradient" or "stop" or "clipPath" or
                    "mask" or "title" or "desc" or "text" or "tspan" or "metadata" or "style")) return null;
                foreach (var attr in node.Attributes().Where(a => !a.IsNamespaceDeclaration))
                    if (attr.Name.LocalName is "href" or "src" or "base" || attr.Name.LocalName.StartsWith("on", StringComparison.OrdinalIgnoreCase)
                        || !StaticStyle(attr.Value)) return null;
                if (node.Name.LocalName == "style" && !StaticStyle(node.Value)) return null;
            }
            using var reader = new FileSvgReader(new WpfDrawingSettings { IncludeRuntime = false }, false);
            using var input = new StringReader(doc.ToString());
            var drawing = reader.Read(input);
            if (drawing is null || !drawing.CanFreeze) return null;
            var vector = new DrawingImage(drawing);
            vector.Freeze();
            return vector;
        }
        var header = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
        if ((long)header.PixelWidth * header.PixelHeight > 64_000_000) return null;
        stream.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        if (Math.Max(header.PixelWidth, header.PixelHeight) > 1600)
        {
            if (header.PixelWidth > header.PixelHeight) bitmap.DecodePixelWidth = 1600;
            else bitmap.DecodePixelHeight = 1600;
        }
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static bool StaticStyle(string value)
    {
        var normalized = string.Concat(value.Where(c => !char.IsWhiteSpace(c))).ToLowerInvariant().Replace("url(#", "");
        return !normalized.Contains("url(") && !normalized.Contains('@') && !normalized.Contains('\\') && !normalized.Contains("/*");
    }

    internal static async Task<ImageSource?> LoadAsync(GitRepository git, string path, string? revision, CancellationToken token)
    {
        try
        {
            byte[]? bytes;
            if (revision is null)
            {
                string full = Path.GetFullPath(path, git.Root);
                if (!MainWindow.SafeWorkingPath(git.Root, full)) return null;
                await using var file = File.OpenRead(full);
                if (file.Length > 16 * 1024 * 1024) return null;
                bytes = new byte[file.Length];
                await file.ReadExactlyAsync(bytes, token);
            }
            else bytes = await git.ImageBlobAsync(revision, path, token);
            return bytes == null ? null : await Task.Run(() => Decode(bytes, path), token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    internal void Clear()
    {
        Children.Clear();
        ColumnDefinitions.Clear();
        Visibility = Visibility.Collapsed;
    }

    internal void Show(ImageSource? before, ImageSource? after, string? left, string right)
    {
        Clear();
        Background = (Brush)FindResource("Panel");
        void AddPane(ImageSource? source, string caption)
        {
            var pane = new DockPanel { ClipToBounds = true };
            var title = new TextBlock { Text = caption, Margin = new Thickness(12, 6, 12, 6), TextTrimming = TextTrimming.CharacterEllipsis };
            SetColumn(pane, ColumnDefinitions.Count);
            ColumnDefinitions.Add(new ColumnDefinition { MinWidth = 90 });
            DockPanel.SetDock(title, Dock.Top);
            pane.Children.Add(title);
            pane.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(54, 56, 59)), Padding = new Thickness(12),
                Child = source is null ? new TextBlock { Text = "No preview", HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center } : new Image { Source = source, Stretch = Stretch.Uniform } });
            Children.Add(pane);
        }
        if (left != null)
        {
            AddPane(before, left);
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
            var splitter = new GridSplitter { HorizontalAlignment = HorizontalAlignment.Stretch, Background = Background,
                ResizeDirection = GridResizeDirection.Columns, ResizeBehavior = GridResizeBehavior.PreviousAndNext };
            SetColumn(splitter, 1);
            Children.Add(splitter);
        }
        AddPane(after, right);
        Visibility = Visibility.Visible;
    }
}
