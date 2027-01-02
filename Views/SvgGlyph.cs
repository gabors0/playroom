using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace playroom.Views;

/// <summary>One shape of a glyph: filled, or outlined when it has a stroke width.</summary>
internal readonly record struct GlyphLayer(Geometry Geometry, double Stroke);

/// <summary>A single-color icon that can be drawn in any color: either shapes or one character of a system font.</summary>
internal sealed record WindowGlyph(Rect ViewBox, IReadOnlyList<GlyphLayer> Layers, string? Character = null);

/// <summary>Reads the small, single-color SVG files used for window buttons.</summary>
internal static class SvgGlyph
{
    private const long MaxFileBytes = 64 * 1024;
    private const int MaxDepth = 16;

    // elements that draw nothing by themselves
    private static readonly HashSet<string> Ignored = ["defs", "style", "title", "desc", "metadata", "namedview"];

    private readonly record struct Paint(string Fill, string Stroke, double StrokeWidth, bool EvenOdd, Matrix Transform);

    // null when the file is missing, broken or can't be tinted as one color
    public static WindowGlyph? Load(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists && file.Length <= MaxFileBytes ? Parse(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static WindowGlyph? Parse(string svg)
    {
        try
        {
            using var reader = XmlReader.Create(new StringReader(svg),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            if (XDocument.Load(reader).Root is not { Name.LocalName: "svg" } root) return null;

            var layers = new List<GlyphLayer>();
            var colors = new HashSet<string>();
            var start = new Paint("#000000", "none", 1, false, Matrix.Identity);
            if (!AddChildren(root, Read(root, start), layers, colors, 0)) return null;
            return layers.Count > 0 && colors.Count == 1 ? new WindowGlyph(ReadViewBox(root), layers) : null;
        }
        catch (Exception ex) when (ex is XmlException or FormatException or InvalidDataException or ArgumentException
                                       or InvalidOperationException or OverflowException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    private static bool AddChildren(XElement parent, Paint paint, List<GlyphLayer> layers, HashSet<string> colors, int depth)
    {
        if (depth > MaxDepth) return false;
        foreach (var element in parent.Elements())
        {
            var name = element.Name.LocalName;
            if (Ignored.Contains(name)) continue;
            // partly see-through artwork loses its look in a single color
            if (Number(Value(element, "opacity"), 1) < 1) return false;

            var own = Read(element, paint);
            if (name == "g")
            {
                if (!AddChildren(element, own, layers, colors, depth + 1)) return false;
                continue;
            }

            if (ReadGeometry(element, name, own.EvenOdd) is not { } geometry) return false;
            if (own.Transform != Matrix.Identity) geometry.Transform = new MatrixTransform(own.Transform);
            if (own.Fill != "none")
            {
                layers.Add(new GlyphLayer(geometry, 0));
                colors.Add(own.Fill);
            }

            if (own.Stroke != "none")
            {
                layers.Add(new GlyphLayer(geometry, own.StrokeWidth * Math.Sqrt(Math.Abs(own.Transform.GetDeterminant()))));
                colors.Add(own.Stroke);
            }
        }

        return true;
    }

    private static Paint Read(XElement element, Paint inherited) => new(
        Value(element, "fill")?.ToLowerInvariant() ?? inherited.Fill,
        Value(element, "stroke")?.ToLowerInvariant() ?? inherited.Stroke,
        Number(Value(element, "stroke-width"), inherited.StrokeWidth),
        Value(element, "fill-rule") is { } rule ? rule == "evenodd" : inherited.EvenOdd,
        ReadTransform((string?)element.Attribute("transform")) * inherited.Transform);

    private static Geometry? ReadGeometry(XElement element, string name, bool evenOdd)
    {
        double Get(string attribute) => Number((string?)element.Attribute(attribute), 0);
        var fillRule = evenOdd ? "F0 " : "F1 ";
        switch (name)
        {
            case "path":
                return StreamGeometry.Parse(fillRule + (string?)element.Attribute("d"));
            case "polyline" or "polygon":
                var points = Numbers((string?)element.Attribute("points"));
                if (points.Length < 4 || points.Length % 2 != 0) return null;
                var pairs = points.Chunk(2).Select(p => FormattableString.Invariant($"{p[0]},{p[1]}"));
                return StreamGeometry.Parse(fillRule + "M" + string.Join(" L", pairs) + (name == "polygon" ? " Z" : ""));
            case "line":
                return new LineGeometry(new Point(Get("x1"), Get("y1")), new Point(Get("x2"), Get("y2")));
            case "circle":
                var r = Get("r");
                return new EllipseGeometry(new Rect(Get("cx") - r, Get("cy") - r, r * 2, r * 2));
            case "rect":
                return new RectangleGeometry(new Rect(Get("x"), Get("y"), Get("width"), Get("height")), Get("rx"), Get("rx"));
            default:
                return null;
        }
    }

    private static Rect ReadViewBox(XElement root)
    {
        var box = Numbers((string?)root.Attribute("viewBox"));
        var rect = box.Length == 4
            ? new Rect(box[0], box[1], box[2], box[3])
            : new Rect(0, 0, Number((string?)root.Attribute("width"), 16), Number((string?)root.Attribute("height"), 16));
        return rect is { Width: > 0, Height: > 0 } ? rect : throw new FormatException("empty view box");
    }

    private static Matrix ReadTransform(string? text)
    {
        var result = Matrix.Identity;
        foreach (var part in (text ?? "").Split(')', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var open = part.IndexOf('(');
            if (open < 0) throw new FormatException("broken transform");
            var n = Numbers(part[(open + 1)..]);
            var step = part[..open].Trim(' ', ',') switch
            {
                "matrix" => new Matrix(n[0], n[1], n[2], n[3], n[4], n[5]),
                "translate" => Matrix.CreateTranslation(n[0], n.Length > 1 ? n[1] : 0),
                "scale" => Matrix.CreateScale(n[0], n.Length > 1 ? n[1] : n[0]),
                _ => throw new FormatException("unsupported transform"),
            };
            // svg applies the last step first
            result = step * result;
        }

        return result;
    }

    // inline styles win over attributes
    private static string? Value(XElement element, string name)
    {
        foreach (var rule in ((string?)element.Attribute("style") ?? "").Split(';'))
        {
            var colon = rule.IndexOf(':');
            if (colon > 0 && rule[..colon].Trim() == name) return rule[(colon + 1)..].Trim();
        }

        return ((string?)element.Attribute(name))?.Trim();
    }

    private static double Number(string? text, double fallback)
    {
        if (text is null) return fallback;
        var value = double.Parse(text.EndsWith("px", StringComparison.Ordinal) ? text[..^2] : text,
            NumberStyles.Float, CultureInfo.InvariantCulture);
        return double.IsFinite(value) ? value : throw new FormatException("not a finite number");
    }

    private static double[] Numbers(string? text) => (text ?? "")
        .Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
        .Select(n => Number(n, 0))
        .ToArray();
}

/// <summary>Draws a window button glyph in the surrounding text color.</summary>
internal sealed class WindowGlyphIcon : Control
{
    private readonly WindowGlyph _glyph;

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<WindowGlyphIcon>();

    static WindowGlyphIcon() => AffectsRender<WindowGlyphIcon>(ForegroundProperty);

    public WindowGlyphIcon(WindowGlyph glyph, double size)
    {
        _glyph = glyph;
        Width = Height = size;
    }

    public override void Render(DrawingContext context)
    {
        var box = _glyph.ViewBox;
        var scale = Math.Min(Bounds.Width / box.Width, Bounds.Height / box.Height);
        var brush = GetValue(ForegroundProperty);
        using var _ = context.PushTransform(Matrix.CreateTranslation(-box.X, -box.Y) * Matrix.CreateScale(scale, scale));
        foreach (var layer in _glyph.Layers)
        {
            if (layer.Stroke > 0)
                context.DrawGeometry(null, new Pen(brush, layer.Stroke, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), layer.Geometry);
            else
                context.DrawGeometry(brush, null, layer.Geometry);
        }
    }
}
