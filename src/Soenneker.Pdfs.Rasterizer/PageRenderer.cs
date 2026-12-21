using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class PageRenderer(PdfDocument document, CancellationToken cancellation, bool antialiasText = true)
{
    private byte[]? _groupOpacity;
    private byte[]? _groupContribution, _groupShape;
    private bool _knockout, _grayBlend;
    private RasterImage? _initialBackdrop;
    private byte[]? _initialOpacity;
    private int _initialAlpha = 255;
    private RasterImage _image = null!;
    private Matrix3x2 _transform, _defaultMatrix;
    private int _color;
    private float _flatnessSquared = .0625f;
    private (PdfPaintSpace Fill, PdfPaintSpace Stroke) _components = (new(1), new(1));
    private readonly Dictionary<object, PdfRgbProfile> _profiles = new();
    private (int Fill, int Stroke, string Blend) _alpha = (255, 255, "/Normal");
    private PdfTextStyle _style = new(null, 0, 0, 0, 0, 1, 0);
    private Matrix3x2 _textMatrix, _lineMatrix;
    private bool _inText;
    private readonly Dictionary<object, PdfFont> _fonts = new();
    private readonly Stack<(Matrix3x2 Matrix, int Color, PdfTextStyle Style, PdfStrokeStyle Stroke, PdfClip? Clip, byte[]? Mask, (int, int, string) Alpha, (PdfPaintSpace, PdfPaintSpace) Components, float Flatness)> _states = new();
    private int _pathPoints;
    private readonly List<List<Vector2>> _paths = new();
    private readonly Stack<List<Vector2>> _freeContours = new();
    private readonly List<(float X, int Direction)> _fillHits = new();
    private PdfScanEdges? _scanEdges;
    private float[]? _outlineCoverage;
    private Dictionary<string, object> _resources = new();
    private PdfClip? _clip;
    private byte[]? _textClip, _softMask;
    private bool _visible=true;
    private bool LayerVisible(object layer) => (document.Layers ?? PdfOptionalContent.Unconfigured).Visible(document, layer);
    private bool? _clipRule;
    private int _formDepth;
    private int _stateFloor;
    private PdfStrokeStyle _stroke = new(0, 1, 0, 0, 10);
    private long _streamBudget = document.Limits.MaxDecodedBytes;
    private (Dictionary<string, object> Header, byte[] Bytes) ReadStream(object value) => document.ReadStream(value, cancellation, ref _streamBudget, ResolveColorSpace);
    private long _budget = document.Limits.MaxDrawingWork;

    internal bool ReducedPageSize { get; private set; }
    internal bool UsesRgbGroupApproximation { get; private set; }

    internal RasterImage Render(int index, int dpi, int? longestEdgePixels = null, bool fitPreview = false)
    {
        if (document.DynamicLayoutFailure is { } failure) throw new NotSupportedException(failure);
        var page = document.Page(index);
        if (page.TryGetValue("/Group", out var group) && document.OptionalValue(group) is { } value && !Equals(value, "null"))
        {
            var settings = value as Dictionary<string, object> ?? throw new InvalidDataException("Invalid page group.");
            _knockout = GroupFlag(settings, "/K");
            _grayBlend = GroupGray(settings, false);
        }
        var media = Box(page["/MediaBox"]);
        var crop = page.TryGetValue("/CropBox", out var box) ? Box(box) : media;
        var origin = Vector2.Max(media.Min, crop.Min);
        var size = Vector2.Min(media.Max, crop.Max) - origin;
        float scale = dpi / 72f;
        int rotation = page.TryGetValue("/Rotate", out var angle) ? int.Parse((string)document.Resolve(angle), CultureInfo.InvariantCulture) : 0;
        rotation = (rotation % 360 + 360) % 360;
        if (page.TryGetValue("/UserUnit", out var unit)) scale *= document.Number(unit);
        if (size.X <= 0 || size.Y <= 0 || !float.IsFinite(size.X) || !float.IsFinite(size.Y) || !(scale > 0) || !float.IsFinite(scale)) throw new InvalidDataException("Invalid page geometry.");
        Matrix3x2 orient = rotation switch
        {
            0 => new(1, 0, 0, -1, 0, size.Y),
            90 => new(0, 1, 1, 0, 0, 0),
            180 => new(-1, 0, 0, 1, size.X, 0),
            270 => new(0, -1, -1, 0, size.Y, size.X),
            _ => throw new InvalidDataException("Invalid page rotation.")
        };
        if (rotation is 90 or 270) size = new(size.Y, size.X);
        int width, height;
        if (longestEdgePixels is int edge)
        {
            double fit = (double)edge / Math.Max(size.X, size.Y);
            width = Math.Max(1, checked((int)Math.Round(size.X * fit)));
            height = Math.Max(1, checked((int)Math.Round(size.Y * fit)));
            scale = (float)fit;
            if (!float.IsFinite(scale)) throw new InvalidDataException("Invalid fitted page scale.");
        }
        else
        {
            if (fitPreview && Math.Ceiling((double)size.X * scale) * Math.Ceiling((double)size.Y * scale) > document.Limits.MaxPixels)
            {
                // Search in longest-edge pixels; ceil both dimensions before accepting a scale.
                double longest = Math.Max(size.X, size.Y);
                int low = 1, high = Math.Min(2048, document.Limits.MaxPixels);
                while (low < high)
                {
                    int mid = low + (high - low + 1) / 2;
                    double area = Math.Ceiling(mid * (size.X / longest)) * Math.Ceiling(mid * (size.Y / longest));
                    if (area <= document.Limits.MaxPixels) low = mid;
                    else high = mid - 1;
                }
                scale = (float)(low / longest);
                // Rounding the affine scale upward must not add another row or column.
                if (scale > low / longest) scale = MathF.BitDecrement(scale);
                ReducedPageSize = true;
            }
            width = checked((int)Math.Ceiling(size.X * scale));
            height = checked((int)Math.Ceiling(size.Y * scale));
        }
        _transform = Matrix3x2.CreateTranslation(-origin) * orient * Matrix3x2.CreateScale(scale);
        if ((long)width * height > document.Limits.MaxPixels) throw new InvalidDataException("Page pixel limit exceeded.");
        _image = new RasterImage(width, height);
        if (page.TryGetValue("/Resources", out var resources)) _resources = document.Dictionary(resources);
        var pageTransform = _defaultMatrix = _transform;
        if (document.XfaPage(index) is { } xfa) DrawXfaPage(xfa, media.Max.Y);
        else if (page.TryGetValue("/Contents", out var content))
        {
            var parts = document.Resolve(content) as List<object>;
            if (parts != null && parts.Count != 1)
            {
                using var bytes = new MemoryStream();
                foreach (var part in parts)
                {
                    var decoded = ReadStream(part).Bytes;
                    if (bytes.Length + decoded.Length + 1 > 64 * 1024 * 1024) throw new InvalidDataException("Page content exceeds 64 MiB.");
                    bytes.Write(decoded);
                    bytes.WriteByte(10);
                }
                Execute(new PdfReader(bytes.GetBuffer(), document.Budget, end: checked((int)bytes.Length)));
            }
            else
            {
                object part = parts == null ? content : parts[0];
                var decoded = ReadStream(part).Bytes;
                if (decoded.Length >= 64 * 1024 * 1024) throw new InvalidDataException("Page content exceeds 64 MiB.");
                Execute(new PdfReader(decoded, document.Budget));
            }
        }
        if (_inText || _clipRule != null || _states.Count != 0) throw new InvalidDataException("Unbalanced graphics state.");
        if (page.TryGetValue("/Annots", out var annotations))
        {
            foreach (var annotation in document.ArrayValue(annotations))
                DrawAnnotation(document.Dictionary(annotation), pageTransform);
        }
        return _image;
    }

    private void DrawXfaPage(XfaPage xfa, float pageHeight)
    {
        _inText = true;
        foreach (var mark in xfa.Marks)
        {
            Spend(1);
            float y = pageHeight - mark.Y;
            if (mark is XfaTextRun line)
            {
                float left = line.X + line.ClipX, top = y - line.ClipY;
                float bottom = line.ClipHeight > 0 ? top - line.ClipHeight : 0;
                var lo = Point(left, top);
                var hi = Point(left + line.ClipWidth, bottom);
                _clip = new PdfClip(Boundary(lo.X, _image.Width), Boundary(lo.Y, _image.Height), Boundary(hi.X, _image.Width), Boundary(hi.Y, _image.Height));
                _color = line.Color;
                _style = _style with { Font = line.Font, Size = line.Size };
                _textMatrix = Matrix3x2.CreateTranslation(line.X, y);
                ShowText(line.Text);
                _clip = null;
            }
            else if (mark is XfaSegment segment)
            {
                StartSubpath([Point(segment.X, y), Point(segment.X + segment.Dx, y - segment.Dy)]);
                _stroke = _stroke with { Width = segment.Thickness, Color = segment.Color };
                Stroke();
            }
            else if (mark is XfaRectangle rect)
            {
                float right = rect.X + rect.Width, bottom = y - rect.Height;
                StartSubpath([Point(rect.X,y), Point(right,y), Point(right,bottom), Point(rect.X,bottom), Point(rect.X,y)]);
                if (rect.Fill is int fill) { _color = fill; Fill(false); }
                if (rect.Thickness > 0)
                {
                    _stroke = _stroke with { Width = rect.Thickness, Color = rect.Stroke };
                    Stroke();
                }
                else ClearPath();
            }
        }
        _inText = false;
    }

    private (Vector2 Min, Vector2 Max) Box(object value)
    {
        var numbers = document.ArrayValue(value);
        if (numbers.Count != 4) throw new InvalidDataException("Expected a four-number page box.");
        Vector2 a = new(document.Number(numbers[0]), document.Number(numbers[1]));
        Vector2 b = new(document.Number(numbers[2]), document.Number(numbers[3]));
        return (Vector2.Min(a, b), Vector2.Max(a, b));
    }

    private void Spend(long amount)
    {
        cancellation.ThrowIfCancellationRequested();
        _budget -= amount;
        if (_budget < 0) throw new InvalidDataException("Page drawing complexity limit exceeded.");
    }

    private Vector2 Point(float x, float y)
    {
        var result = Vector2.Transform(new(x, y), _transform);
        if (!float.IsFinite(result.X) || !float.IsFinite(result.Y)) throw new InvalidDataException("Invalid drawing coordinate.");
        return result;
    }

    private void Execute(PdfReader reader)
    {
        var args = new List<string>(6);
        string? literal = null;
        int compatibilityDepth = 0;
        Stack<bool>? marked = null;
        void BeginMarked(object? layer)
        {
            if (marked?.Count>=256) throw new InvalidDataException("Excessive marked-content nesting.");
            (marked ??= new()).Push(_visible);
            _visible=_visible && (layer==null || LayerVisible(layer));
        }
        float N(int i) => PdfDocument.ParseNumber(args[i]);
        int Component(int i) => (int)MathF.Round(Math.Clamp(N(i), 0, 1) * 255);
        int Color(PdfPaintSpace space)
        {
            Count(space.Channels);
            if (space.Palette is {} palette) return palette[(int)Math.Clamp(Math.Floor(N(0)+.5),0,palette.Length-1)];
            if (space.Calibrated is {} calibrated)
            {
                Span<double> inputs=stackalloc double[space.Channels];
                for (int i=0;i<inputs.Length;i++) inputs[i]=N(i);
                return calibrated.Convert(inputs);
            }
            if (space.Tint is {} tint)
            {
                Span<double> inputs=stackalloc double[space.Channels];
                for (int i=0;i<inputs.Length;i++) inputs[i]=Math.Clamp(N(i),0,1);
                return tint.Convert(inputs);
            }
            int color = space.Channels switch
            {
                1 => Component(0) * 0x010101,
                3 => Component(0) << 16 | Component(1) << 8 | Component(2),
                4 when space.Profile != null => (Component(0) << 24) | (Component(1) << 16) | (Component(2) << 8) | Component(3),
                4 => DeviceCmyk.ToRgb(Component(0), Component(1), Component(2), Component(3)),
                _ => throw new NotSupportedException("Unsupported painting color space.")
            };
            return space.Profile?.Convert(color) ?? color;
        }
        Vector2 P(int i) => Point(N(i), N(i + 1));
        PdfPaintSpace SelectPattern(PdfPaintSpace space, out int color)
        {
            Count(space.Channels + 1);
            object pattern = document.Dictionary(_resources["/Pattern"])[args[^1]];
            args.RemoveAt(args.Count - 1);
            color = space.Channels == 0 ? 0 : Color(space);
            return space with { Pattern = pattern };
        }
        void Count(int count)
        {
            if (args.Count != count) throw new InvalidDataException("Invalid graphics operands.");
        }
        for (string op = reader.Token(); op.Length > 0; op = reader.Token())
        {
            Spend(100);
            if (compatibilityDepth > 0 && op is ("[" or "<<" or "(" or "<") && reader.SkipExtensionOperands(op))
            {
                args.Clear();
                continue;
            }
            if (op == "<<")
            {
                if (args.Count != 1 || !args[0].StartsWith('/')) throw new InvalidDataException("Invalid marked content properties.");
                var properties=reader.Value(firstToken: op);
                string next = reader.Token();
                if (next == "BDC") BeginMarked(args[0]=="/OC"?properties:null);
                else if (next != "DP") throw new NotSupportedException("Unsupported dictionary operand.");
                args.Clear();
                continue;
            }
            if (op == "[")
            {
                Count(0);
                if (!_inText)
                {
                    var items = (List<object>)reader.Value(firstToken: "[");
                    float phase = PdfDocument.ParseNumber(reader.Token());
                    reader.Expect("d");
                    SetDash(items, phase);
                    continue;
                }
                void Shift(string number)
                {
                    float distance = -PdfDocument.ParseNumber(number) / 1000 * _style.Size;
                    if (distance != 0)
                        _textMatrix = (CurrentFont().Vertical ? Matrix3x2.CreateTranslation(0, distance) :
                            Matrix3x2.CreateTranslation(distance * _style.HorizontalScale, 0)) * _textMatrix;
                }
                string firstEntry = reader.Token();
                List<object>? numbers = null;
                while (firstEntry is not ("(" or "<" or "]"))
                {
                    if (firstEntry.Length == 0) throw new InvalidDataException("Unterminated graphics array.");
                    document.Budget.Value();
                    if (numbers?.Count >= 250_000) throw new InvalidDataException("Graphics array exceeds the item limit.");
                    (numbers ??= []).Add(firstEntry);
                    firstEntry = reader.Token();
                }
                if (firstEntry == "]")
                {
                    string next = reader.Token();
                    if (next == "TJ")
                    {
                        if (numbers != null) foreach (string number in numbers) Shift(number);
                        continue;
                    }
                    float phase = PdfDocument.ParseNumber(next);
                    reader.Expect("d");
                    SetDash(numbers ?? [], phase);
                    continue;
                }
                if (numbers != null) foreach (string number in numbers) Shift(number);
                for (string entry = firstEntry; entry != "]"; entry = reader.Token())
                {
                    Spend(10);
                    if (entry is "(" or "<") ShowText(reader.ReadString(entry));
                    else Shift(entry);
                }
                reader.Expect("TJ");
                continue;
            }
            if (op is "(" or "<")
            {
                if (literal != null) throw new InvalidDataException("Unexpected text operand.");
                literal = reader.ReadString(op);
                continue;
            }
            if (literal != null && op is not ("Tj" or "'" or "\"")) throw new NotSupportedException($"Unsupported PDF text operator '{op}'.");
            if ((compatibilityDepth > 0 && op is ("true" or "false" or "null")) || op[0] is '/' or '+' or '-' or '.' || char.IsAsciiDigit(op[0]))
            {
                if (args.Count >= 33) throw new InvalidDataException("Too many graphics operands.");
                args.Add(op);
                continue;
            }
            switch (op)
            {
                case "ri":
                    Count(1);
                    if (!args[0].StartsWith('/')) throw new InvalidDataException("Expected a rendering intent name.");
                    break;
                case "BX":
                    Count(0);
                    if (++compatibilityDepth > 256) throw new InvalidDataException("Excessive compatibility section nesting.");
                    break;
                case "EX":
                    Count(0);
                    if (--compatibilityDepth < 0) throw new InvalidDataException("Unmatched compatibility section end.");
                    break;
                case "BMC":
                case "BDC":
                case "MP":
                case "DP":
                    Count(op is "BDC" or "DP" ? 2 : 1);
                    if (op is "BDC" or "BMC")
                        BeginMarked(op=="BDC" && args[0]=="/OC"?document.Dictionary(_resources["/Properties"])[args[1]]:null);
                    break;
                case "EMC": Count(0); if (marked == null || !marked.TryPop(out _visible)) throw new InvalidDataException("Unbalanced marked content."); break;
                case "q": Count(0); if (_states.Count >= 256) throw new InvalidDataException("Graphics state nesting limit exceeded."); _states.Push((_transform, _color, _style, _stroke, _clip, _softMask, _alpha, _components, _flatnessSquared)); break;
                case "Q": Count(0); if (_states.Count <= _stateFloor || !_states.TryPop(out var state)) throw new InvalidDataException("Unbalanced Q."); (_transform, _color, _style, _stroke, _clip, _softMask, _alpha, _components, _flatnessSquared) = state; break;
                case "cm": Count(6); _transform = new Matrix3x2(N(0), N(1), N(2), N(3), N(4), N(5)) * _transform; break;
                case "cs":
                case "CS":
                    Count(1);
                    var components = PaintSpace(args[0]);
                    int initial=components.Palette?[0]??0;
                    if (components.Tint is {} ink)
                    {
                        var fullTint=new double[ink.Channels];
                        Array.Fill(fullTint,1);
                        initial=ink.Convert(fullTint);
                    }
                    if (op == "cs") { _components.Fill = components; _color = initial; }
                    else { _components.Stroke = components; _stroke = _stroke with { Color = initial }; }
                    break;
                case "g": _components.Fill = DeviceSpace("/DeviceGray",1); goto case "sc";
                case "rg": _components.Fill = DeviceSpace("/DeviceRGB",3); goto case "sc";
                case "k": _components.Fill = DeviceSpace("/DeviceCMYK",4); goto case "sc";
                case "scn" when _components.Fill.IsPattern:
                    _components.Fill = SelectPattern(_components.Fill, out _color);
                    break;
                case "scn": case "sc": _color = Color(_components.Fill); break;
                case "G": _components.Stroke = DeviceSpace("/DeviceGray",1); goto case "SC";
                case "RG": _components.Stroke = DeviceSpace("/DeviceRGB",3); goto case "SC";
                case "K": _components.Stroke = DeviceSpace("/DeviceCMYK",4); goto case "SC";
                case "SCN" when _components.Stroke.IsPattern:
                    _components.Stroke = SelectPattern(_components.Stroke, out var baseColor);
                    _stroke = _stroke with { Color = baseColor };
                    break;
                case "SCN": case "SC": _stroke = _stroke with { Color = Color(_components.Stroke) }; break;
                case "i": Count(1); SetFlatness(N(0)); break;
                case "w": Count(1); _stroke = _stroke with { Width = N(0) }; break;
                case "J": Count(1); _stroke = _stroke with { Cap = int.Parse(args[0], CultureInfo.InvariantCulture) }; break;
                case "j": Count(1); _stroke = _stroke with { Join = int.Parse(args[0], CultureInfo.InvariantCulture) }; break;
                case "M": Count(1); _stroke = _stroke with { MiterLimit = N(0) }; break;
                case "s": case "b": case "b*": LineTo(Current[0]); goto case "S";
                case "S":
                case "B":
                case "B*":
                    Count(0);
                    var strokeClip = MakePendingClip();
                    if (op is "B" or "B*" or "b" or "b*") Fill(op.EndsWith('*'));
                    Stroke();
                    if (strokeClip != null) _clip = strokeClip;
                    break;
                case "re":
                    Count(4);
                    float x = N(0), y = N(1), right = x + N(2), top = y + N(3);
                    StartSubpath([Point(x, y), Point(right, y), Point(right, top), Point(x, top), Point(x, y)]);
                    break;
                case "m": Count(2); StartSubpath([P(0)]); break;
                case "l": Count(2); LineTo(P(0)); break;
                case "h": Count(0); LineTo(Current[0]); break;
                case "c": Count(6); Curve(Current[^1], P(0), P(2), P(4), 0); break;
                case "v": Count(4); Curve(Current[^1], Current[^1], P(0), P(2), 0); break;
                case "y": Count(4); Curve(Current[^1], P(0), P(2), P(2), 0); break;
                case "W": case "W*": Count(0); _clipRule = op == "W*"; break;
                case "f":
                case "F":
                case "f*":
                case "n":
                    Count(0);
                    if (op != "n") Fill(op == "f*");
                    _clip = MakePendingClip() ?? _clip;
                    ClearPath();
                    break;
                case "BT": Count(0); if (_inText) throw new InvalidDataException("Nested text object."); _inText = true; _textMatrix = _lineMatrix = Matrix3x2.Identity; break;
                case "ET":
                    Count(0);
                    if (!_inText) throw new InvalidDataException("Unexpected ET.");
                    if (_textClip!=null)
                    {
                        if (_clip!=null)
                        {
                            Spend(_textClip.Length);
                            for (int row = 0; row < _image.Height; row++)
                                for (int column = 0; column < _image.Width; column++)
                                    if (!_clip.Contains(column, row, _image.Width)) _textClip[row * _image.Width + column] = 0;
                        }
                        _clip=new PdfClip(0, 0, _image.Width, _image.Height, _textClip);
                        _textClip=null;
                    }
                    _inText=false;
                    break;
                case "Tf": Count(2); _style = _style with { Font = document.Dictionary(_resources["/Font"])[args[0]], Size = N(1) }; break;
                case "TL": Count(1); _style = _style with { Leading = N(0) }; break;
                case "Ts": Count(1); _style = _style with { Rise = N(0) }; break;
                case "Tc": Count(1); _style = _style with { CharacterSpacing = N(0) }; break;
                case "Tw": Count(1); _style = _style with { WordSpacing = N(0) }; break;
                case "Tz": Count(1); _style = _style with { HorizontalScale = N(0) / 100 }; break;
                case "Tr":
                    Count(1);
                    int mode = int.Parse(args[0], CultureInfo.InvariantCulture);
                    if (mode is < 0 or > 7) throw new InvalidDataException("Invalid text rendering mode.");
                    _style = _style with { Mode = mode };
                    break;
                case "Tm": Count(6); _textMatrix = _lineMatrix = new(N(0), N(1), N(2), N(3), N(4), N(5)); break;
                case "Td":
                case "TD":
                    Count(2);
                    if (op == "TD") _style = _style with { Leading = -N(1) };
                    _textMatrix = _lineMatrix = Matrix3x2.CreateTranslation(N(0), N(1)) * _lineMatrix;
                    break;
                case "T*": Count(0); _textMatrix = _lineMatrix = Matrix3x2.CreateTranslation(0, -_style.Leading) * _lineMatrix; break;
                case "\"":
                case "'":
                    Count(op == "'" ? 0 : 2);
                    if (op != "'") _style = _style with { WordSpacing = N(0), CharacterSpacing = N(1) };
                    _textMatrix = _lineMatrix = Matrix3x2.CreateTranslation(0, -_style.Leading) * _lineMatrix;
                    ShowText(literal ?? throw new InvalidDataException("Missing text string."));
                    literal = null;
                    break;
                case "Tj": Count(0); ShowText(literal ?? throw new InvalidDataException("Missing text string.")); literal = null; break;
                case "sh": Count(1); Shade(args[0]); break;
                case "gs": Count(1); SetGraphicsState(document.Dictionary(document.Dictionary(_resources["/ExtGState"])[args[0]])); break;
                case "BI": Count(0); InlineImage(reader); break;
                case "Do": Count(1); DrawObject(args[0]); break;
                default: if (compatibilityDepth > 0) break; throw new NotSupportedException($"Unsupported PDF graphics operator '{op}'.");
            }
            args.Clear();
        }
        Count(0);
        if (compatibilityDepth != 0) throw new InvalidDataException("Unterminated compatibility section.");
        if (marked is { Count: > 0 }) throw new InvalidDataException("Unbalanced marked content.");
        if (literal != null) throw new InvalidDataException("Unconsumed text operand.");
    }

    private List<Vector2> Current => _paths.Count > 0 ? _paths[^1] : throw new InvalidDataException("Missing current path.");

    private void ReservePoints(int count)
    {
        _pathPoints += count;
        if (_pathPoints > 250_000) throw new InvalidDataException("Path geometry exceeds the vertex limit.");
    }

    private List<Vector2> RentContour(int capacity)
    {
        if (!_freeContours.TryPop(out var vertices))
            return new List<Vector2>(Math.Max(4, capacity));
        vertices.EnsureCapacity(capacity);
        return vertices;
    }

    private void ReturnContour(List<Vector2> vertices)
    {
        if (_freeContours.Count >= 32 || vertices.Capacity > 256) return;
        vertices.Clear();
        _freeContours.Push(vertices);
    }

    private void StartSubpath(ReadOnlySpan<Vector2> points)
    {
        var vertices = RentContour(points.Length);
        vertices.AddRange(points);
        AddSubpath(vertices);
    }

    private void AddSubpath(List<Vector2> vertices)
    {
        ReservePoints(vertices.Count);
        _paths.Add(vertices);
    }

    private void LineTo(Vector2 point)
    {
        ReservePoints(1);
        Current.Add(point);
    }

    private void ClearPath()
    {
        foreach (var path in _paths)
            ReturnContour(path);
        ResetPath();
    }

    // Saved patterns and stroke outlines retain their vertices until consumed.
    private void ResetPath()
    {
        _paths.Clear();
        _pathPoints = 0;
    }

    private void Curve(Vector2 a, Vector2 b, Vector2 c, Vector2 d, int depth)
    {
        Spend(20);
        if (depth == 12 || (Vector2.DistanceSquared(b, Vector2.Lerp(a, d, 1f / 3)) <= _flatnessSquared &&
                            Vector2.DistanceSquared(c, Vector2.Lerp(a, d, 2f / 3)) <= _flatnessSquared))
        {
            LineTo(d);
            return;
        }
        var ab = (a + b) / 2; var bc = (b + c) / 2; var cd = (c + d) / 2;
        var left = (ab + bc) / 2; var right = (bc + cd) / 2; var mid = (left + right) / 2;
        Curve(a, ab, left, mid, depth + 1);
        Curve(mid, right, cd, d, depth + 1);
    }

    private static int Boundary(float coordinate, int limit) => (int)Math.Clamp(MathF.Ceiling(coordinate - .5f), 0, limit);

    private PdfScanEdges PrepareScanEdges()
    {
        // Glyphs share the scan buffers within a page. Keep unusually large paths transient.
        PdfScanEdges edges = _pathPoints <= 4096 ? _scanEdges ??= new PdfScanEdges() : new PdfScanEdges();
        edges.Reset(_paths);
        return edges;
    }

    private void Fill(bool evenOdd, byte[]? coverage = null, PdfClip? target = null)
    {
        if (_paths.Count == 0 || (!_visible || _components.Fill.Tint?.Invisible==true) && coverage==null) return;
        if (coverage == null && _components.Fill.IsPattern)
        {
            if (_components.Fill.Pattern == null) return;
            var clip = _clip;
            _clip = PathMask(evenOdd);
            if (_clip.Left >= _clip.Right || _clip.Top >= _clip.Bottom) { _clip = clip; return; }
            int length = _clip.Mask!.Length;
            _streamBudget -= length;
            PaintPattern(_components.Fill.Pattern);
            _clip = clip;
            _streamBudget += length;
            return;
        }
        if (coverage == null && _paths.Count == 1 && FillThinRectangle(_paths[0])) return;
        var hits = _fillHits;
        float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
        foreach (var path in _paths)
        foreach (var point in path)
        {
            minY = MathF.Min(minY,point.Y);
            maxY = MathF.Max(maxY,point.Y);
        }
        int first = Boundary(minY, _image.Height), end = Boundary(maxY, _image.Height);
        int left = _clip?.Left ?? 0, right = _clip?.Right ?? _image.Width;
        first = Math.Max(first, _clip?.Top ?? 0);
        end = Math.Min(end, _clip?.Bottom ?? _image.Height);
        if (target != null)
        {
            first = Math.Max(first, target.Top);
            end = Math.Min(end, target.Bottom);
            left = Math.Max(left, target.Left);
            right = Math.Min(right, target.Right);
        }
        if (first >= end || left >= right) return;
        long visits = (long)_pathPoints * (end - first);
        PdfScanEdges? edges = null;
        if (_pathPoints >= 32 && visits > 8192)
        {
            Spend(_pathPoints * (1L + BitOperations.Log2((uint)_pathPoints)));
            edges = PrepareScanEdges();
        }
        else Spend(visits);
        for (int row = first; row < end; row++)
        {
            cancellation.ThrowIfCancellationRequested();
            float y = row + .5f;
            hits.Clear();
            if (edges != null)
            {
                edges.Intersections(y, hits);
                Spend(1 + hits.Count);
            }
            else foreach (var path in _paths)
            {
                var a = path[^1];
                foreach (var b in path)
                {
                    if ((a.Y <= y && b.Y > y) || (b.Y <= y && a.Y > y))
                        hits.Add((a.X + (y - a.Y) / (b.Y - a.Y) * (b.X - a.X), b.Y > a.Y ? 1 : -1));
                    a = b;
                }
            }
            hits.Sort();
            int winding = 0, start = left;
            foreach (var hit in hits)
            {
                int stop = Math.Clamp(Boundary(hit.X, _image.Width), left, right);
                if (evenOdd ? (winding & 1) != 0 : winding != 0)
                {
                    Spend(stop - start);
                    if (_clip?.Mask == null && coverage != null)
                        coverage.AsSpan(target?.Index(start, row, _image.Width) ?? row * _image.Width + start, stop - start).Fill(1);
                    else if (_clip?.Mask == null && coverage == null && _softMask == null && !_grayBlend && _alpha is (255, _, "/Normal"))
                    {
                        int offset = row * _image.Width + start;
                        FillRgb(_image.Buffer.AsSpan(offset * 3, (stop - start) * 3), _color);
                        _groupOpacity?.AsSpan(offset, stop - start).Fill(255);
                        _groupShape?.AsSpan(offset, stop - start).Fill(1);
                        _groupContribution?.AsSpan(offset, stop - start).Fill(255);
                    }
                    else for (int x = start; x < stop; x++)
                    {
                        int i = row * _image.Width + x;
                        if (_clip?.Mask != null && !_clip.Contains(x, row, _image.Width)) continue;
                        if (coverage != null) coverage[target?.Index(x, row, _image.Width) ?? i] = 1;
                        else Pixel(x, row, _color);
                    }
                }
                winding += hit.Direction;
                start = stop;
            }
        }
    }

    private static bool RectangleBounds(List<Vector2> path, out Vector2 lo, out Vector2 hi)
    {
        lo = hi = default;
        if (path.Count != 4 && (path.Count != 5 || path[4] != path[0]))
            return SplitRectangleBounds(path, out lo, out hi);
        var a = path[0];
        var b = path[1];
        var c = path[2];
        var d = path[3];
        if (!(a.X == b.X && b.Y == c.Y && c.X == d.X && d.Y == a.Y ||
              a.Y == b.Y && b.X == c.X && c.Y == d.Y && d.X == a.X)) return false;
        lo = Vector2.Min(a, c);
        hi = Vector2.Max(a, c);
        return true;
    }

    // Some producers split a rectangular clip at the center of each side.
    private static bool SplitRectangleBounds(List<Vector2> path, out Vector2 lo, out Vector2 hi)
    {
        lo = hi = default;
        if (path.Count is < 5 or > 32) return false;
        lo = hi = path[0];
        foreach (var point in path)
        {
            lo = Vector2.Min(lo, point);
            hi = Vector2.Max(hi, point);
        }
        if (lo.X == hi.X || lo.Y == hi.Y) return false;
        int winding = 0, first = -1, previous = -1, turns = 0;
        var a = path[^1];
        foreach (var b in path)
        {
            if (a == b) continue;
            int edge, direction;
            if (a.Y == b.Y && (a.Y == lo.Y || a.Y == hi.Y))
            {
                edge = a.Y == lo.Y ? 0 : 2;
                direction = (b.X > a.X) == (edge == 0) ? 1 : -1;
            }
            else if (a.X == b.X && (a.X == lo.X || a.X == hi.X))
            {
                edge = a.X == hi.X ? 1 : 3;
                direction = (b.Y > a.Y) == (edge == 1) ? 1 : -1;
            }
            else return false;
            if (winding != 0 && winding != direction) return false;
            winding = direction;
            if (first < 0) first = edge;
            else if (edge != previous) turns++;
            previous = edge;
            a = b;
        }
        return turns + (first == previous ? 0 : 1) == 4;
    }

    private bool FillThinRectangle(List<Vector2> path)
    {
        return RectangleBounds(path, out var lo, out var hi) && FillThinRectangle(lo, hi, _color, 255);
    }

    private bool FillThinRectangle(Vector2 lo, Vector2 hi, int color, int opacity)
    {
        if (hi.X - lo.X >= 1 && hi.Y - lo.Y >= 1) return false;
        // Preserve the ordinary center-sampled fill whenever it produces pixels.
        // Recover area coverage for rules that would disappear between samples.
        if (Boundary(lo.X, _image.Width) < Boundary(hi.X, _image.Width) &&
            Boundary(lo.Y, _image.Height) < Boundary(hi.Y, _image.Height)) return false;
        int left = (int)Math.Clamp(MathF.Floor(lo.X), 0, _image.Width);
        int right = (int)Math.Clamp(MathF.Ceiling(hi.X), 0, _image.Width);
        int top = (int)Math.Clamp(MathF.Floor(lo.Y), 0, _image.Height);
        int bottom = (int)Math.Clamp(MathF.Ceiling(hi.Y), 0, _image.Height);
        Spend((long)(right - left) * (bottom - top));
        for (int y = top; y < bottom; y++)
        {
            float height = Math.Min(hi.Y, y+1) - Math.Max(lo.Y, y);
            for (int x = left; x < right; x++)
            {
                if (_clip != null && !_clip.Contains(x, y, _image.Width)) continue;
                float width = Math.Min(hi.X, x+1) - Math.Max(lo.X, x);
                int alpha = (int)MathF.Round(opacity * width * height);
                if (alpha > 0) Pixel(x, y, color, alpha);
            }
        }
        return true;
    }

    private static void FillRgb(Span<byte> destination, int color)
    {
        if (destination.IsEmpty) return;
        byte red = (byte)(color >> 16), green = (byte)(color >> 8), blue = (byte)color;
        if (red == green && green == blue)
        {
            destination.Fill(red);
            return;
        }
        int seed = Math.Min(24, destination.Length);
        for (int i = 0; i < seed; i += 3)
        {
            destination[i] = red;
            destination[i + 1] = green;
            destination[i + 2] = blue;
        }
        for (int filled = seed; filled < destination.Length; filled *= 2)
            destination[..Math.Min(filled, destination.Length - filled)].CopyTo(destination[filled..]);
    }

    private PdfClip? MakePendingClip()
    {
        if (_clipRule is not bool rule) return null;
        _clipRule = null;
        if (_paths.Count == 1 && RectangleBounds(_paths[0], out var lo, out var hi))
        {
            int left = Boundary(lo.X, _image.Width), right = Boundary(hi.X, _image.Width);
            int top = Boundary(lo.Y, _image.Height), bottom = Boundary(hi.Y, _image.Height);
            return _clip?.Intersect(left, top, right, bottom) ?? new PdfClip(left, top, right, bottom);
        }
        return PathMask(rule);
    }

    private PdfClip PathMask(bool evenOdd)
    {
        var lo = new Vector2(float.PositiveInfinity);
        var hi = new Vector2(float.NegativeInfinity);
        foreach (var path in _paths)
        foreach (var point in path)
        {
            lo = Vector2.Min(lo, point);
            hi = Vector2.Max(hi, point);
        }
        int left = Math.Max(_clip?.Left ?? 0, Boundary(lo.X, _image.Width));
        int right = Math.Min(_clip?.Right ?? _image.Width, Boundary(hi.X, _image.Width));
        int top = Math.Max(_clip?.Top ?? 0, Boundary(lo.Y, _image.Height));
        int bottom = Math.Min(_clip?.Bottom ?? _image.Height, Boundary(hi.Y, _image.Height));
        if (right <= left || bottom <= top) return new PdfClip(left, top, left, top);
        int length = checked((right - left) * (bottom - top));
        Spend(length);
        if (length > _streamBudget) throw new InvalidDataException("Path mask exceeds render budget.");
        var mask = new byte[length];
        var clip = new PdfClip(left, top, right, bottom, mask, left, top, right - left);
        Fill(evenOdd, mask, clip);
        return clip;
    }

    private void Shade(string name)
    {
        if (!_visible) return;
        ShadeObject(document.Dictionary(_resources["/Shading"])[name]);
    }

    private void ShadeObject(object reference)
    {
        var settings = document.Dictionary(reference);
        if (settings.TryGetValue("/ColorSpace",out var shadeSpace)) settings["/ColorSpace"]=ResolveColorSpace(shadeSpace);
        if (document.Number(settings["/ShadingType"]) is 4 or 5 or 6 or 7)
        {
            var mesh = new PdfTriangleMesh(document, settings, ReadStream(reference).Bytes, f => ReadStream(f).Bytes);
            var originalClip=_clip;
            if (settings.TryGetValue("/BBox",out var bbox))
            {
                var (lo,hi)=Box(bbox);
                if (_paths.Count!=0) throw new InvalidDataException("Mesh clipping inside an unfinished path.");
                StartSubpath([Point(lo.X,lo.Y),Point(hi.X,lo.Y),Point(hi.X,hi.Y),Point(lo.X,hi.Y)]);
                _clipRule=false;
                _clip=MakePendingClip();
                ClearPath();
            }
            mesh.Draw(_transform, _image.Width, _image.Height, Spend, (x, y, color) =>
            {
                if (_clip == null || _clip.Contains(x, y, _image.Width)) Pixel(x, y, color);
            });
            _clip=originalClip;
            return;
        }
        var shading = new PdfShading(document, settings, f => ReadStream(f).Bytes);
        if (!Matrix3x2.Invert(_transform, out var inverse)) return;
        int left = _clip?.Left ?? 0, right = _clip?.Right ?? _image.Width;
        int top = _clip?.Top ?? 0, bottom = _clip?.Bottom ?? _image.Height;
        if (right <= left || bottom <= top) return;
        if ((shading.IsHorizontalAxial || shading.IsVerticalAxial) && inverse.M12 == 0 && inverse.M21 == 0 &&
            _clip?.Mask == null && _softMask == null && _alpha is (255, _, "/Normal") && !_grayBlend &&
            !_knockout && _groupOpacity == null && _groupContribution == null && _groupShape == null &&
            Finite(Vector2.Transform(new(left + .5f, top + .5f), inverse)) &&
            Finite(Vector2.Transform(new(right - .5f, bottom - .5f), inverse)))
        {
            PaintAxialRows(shading, inverse, left, top, right, bottom);
            return;
        }
        for (int y = top; y < bottom; y++)
        {
            Spend(right - left);
            for (int x = left; x < right; x++)
            {
                if (_clip != null && !_clip.Contains(x, y, _image.Width)) continue;
                var point = Vector2.Transform(new(x + .5f, y + .5f), inverse);
                if (shading.At(point) is int color) Pixel(x, y, color);
            }
        }
    }

    private static bool Finite(Vector2 point) => float.IsFinite(point.X) && float.IsFinite(point.Y);

    private void PaintAxialRows(PdfShading shading, Matrix3x2 inverse, int left, int top, int right, int bottom)
    {
        if (shading.IsVerticalAxial)
        {
            for (int y = top; y < bottom; y++)
            {
                Spend(right - left);
                if (shading.At(Vector2.Transform(new(left + .5f, y + .5f), inverse)) is int color)
                    FillRgb(_image.Buffer.AsSpan((y * _image.Width + left) * 3, (right - left) * 3), color);
            }
            return;
        }

        // Without a bounding box, an axial shading covers one continuous interval.
        // Copy only the painted interval so unextended ends keep their backdrop.
        Spend(right - left);
        int first = right, end = left;
        for (int x = left; x < right; x++)
        {
            if (shading.At(Vector2.Transform(new(x + .5f, top + .5f), inverse)) is not int color) continue;
            Pixel(x, top, color);
            first = Math.Min(first, x);
            end = x + 1;
        }
        int length = Math.Max(0, end - first) * 3;
        var row = _image.Buffer.AsSpan((top * _image.Width + first) * 3, length);
        for (int y = top + 1; y < bottom; y++)
        {
            Spend(right - left);
            row.CopyTo(_image.Buffer.AsSpan((y * _image.Width + first) * 3, length));
        }
    }

    private void SetFlatness(float value)
    {
        if (value is < 0 or > 100) throw new InvalidDataException("Invalid curve flatness.");
        float tolerance = value == 0 ? .25f : Math.Min(value, .25f);
        _flatnessSquared = tolerance * tolerance;
    }

    private void SetGraphicsState(Dictionary<string, object> state)
    {
        int Alpha(object value) => (int)MathF.Round(Math.Clamp(document.Number(value), 0, 1) * 255);
        foreach (var (key, value) in state)
        {
            switch (key)
            {
                case "/Type" or "/Name" or "/AAPL:AA": break;
                // The screen surface is continuous-tone RGB. It has no device halftone or ink separations.
                case "/OP" or "/op" when document.Resolve(value) is "true" or "false": break;
                case "/OPM" when document.Number(value) is 0 or 1: break;
                case "/HT" or "/HT2" when Equals(document.Resolve(value), "/Default"): break;
                case "/RI" when document.Resolve(value) is string intent && intent.StartsWith('/'): break;
                case "/SA" when document.Resolve(value) is "true" or "false": break;
                case "/TR" when Equals(document.Resolve(value), "/Identity"): break;
                case "/TR2" when document.Resolve(value) is "/Identity" or "/Default": break;
                // Black generation and undercolor removal apply when converting into process CMYK;
                // the output surface uses RGB. Shadings are sampled directly at pixel centers.
                case "/BG" or "/BG2" or "/UCR" or "/UCR2": break;
                case "/SM" when document.Number(value) is >= 0 and <= 1: break;
                case "/ca": _alpha.Fill = Alpha(value); break;
                case "/CA": _alpha.Stroke = Alpha(value); break;
                case "/D":
                    var dash = document.ArrayValue(value);
                    if (dash.Count != 2) throw new InvalidDataException("Invalid graphics state dash.");
                    SetDash(document.ArrayValue(dash[0]), document.Number(dash[1]));
                    break;
                case "/Font":
                    var selection = document.ArrayValue(value);
                    if (selection.Count != 2) throw new InvalidDataException("Invalid graphics state font selection.");
                    _style = _style with { Font = document.Dictionary(selection[0]), Size = document.Number(selection[1]) };
                    break;
                case "/FL": SetFlatness(document.Number(value)); break;
                case "/LW": _stroke = _stroke with { Width = document.Number(value) }; break;
                case "/ML": _stroke = _stroke with { MiterLimit = document.Number(value) }; break;
                case "/LC": _stroke = _stroke with { Cap = checked((int)document.Number(value)) }; break;
                case "/LJ": _stroke = _stroke with { Join = checked((int)document.Number(value)) }; break;
                case "/BM": _alpha.Blend = PdfBlendMode.Select(document, value); break;
                case "/SMask":
                    _softMask = Equals(document.Resolve(value), "/None") ? null : RenderSoftMask(document.Dictionary(value));
                    break;
                case "/AIS" when Equals(document.Resolve(value), "false"): break;
                case "/TK" when Equals(document.Resolve(value), "true"): break;
                default: throw new NotSupportedException($"Unsupported graphics state parameter {key}.");
            }
        }
    }

    private byte[] RenderSoftMask(Dictionary<string, object> mask)
    {
        bool luminosity = mask.GetValueOrDefault("/S") switch
        {
            "/Alpha" => false, "/Luminosity" => true,
            _ => throw new InvalidDataException("Invalid soft-mask subtype.")
        };
        var (header, contents) = ReadStream(mask["/G"]);
        if (!Equals(header.GetValueOrDefault("/Subtype"), "/Form") || !header.TryGetValue("/Group", out var group))
            throw new InvalidDataException("Expected a transparency group for a soft mask.");
        var settings = document.Dictionary(group);
        var space = settings.TryGetValue("/CS", out var cs) ? ResolveColorSpace(cs) : "/DeviceRGB";
        bool gray = Equals(space, "/DeviceGray");
        if (!gray && !Equals(space, "/DeviceRGB")) throw new NotSupportedException("Unsupported soft-mask blending space.");
        int pixels = checked(_image.Width * _image.Height);
        long bytes = 4L * pixels;
        if (bytes > _streamBudget) throw new InvalidDataException("Soft mask exceeds render budget.");
        Spend(pixels);
        var child = new PageRenderer(document, cancellation, antialiasText)
        {
            _image = new RasterImage(_image.Width, _image.Height), _transform = _transform, _resources = _resources,
            _formDepth = _formDepth, _budget = _budget, _streamBudget = _streamBudget - bytes,
            _groupOpacity = luminosity ? null : new byte[pixels]
        };
        if (luminosity)
        {
            int backdrop = 0;
            if (mask.TryGetValue("/BC", out var bc))
            {
                var components = PdfShadingFunction.Numbers(document, bc, gray ? 1 : 3);
                foreach (double component in components)
                    backdrop = backdrop * 256 + (int)Math.Round(255 * Math.Clamp(component, 0, 1));
                if (gray) backdrop *= 0x010101;
            }
            FillRgb(child._image.Buffer, backdrop);
        }
        child.DrawForm(header, contents);
        UsesRgbGroupApproximation |= child.UsesRgbGroupApproximation;
        _budget = child._budget;
        _streamBudget = child._streamBudget + 3L * pixels;
        var coverage = child._groupOpacity ?? new byte[pixels];
        var rgb = child._image.Buffer;
        Span<byte> transfer = stackalloc byte[256];
        bool mapped = mask.TryGetValue("/TR", out var tr) && !Equals(document.Resolve(tr), "/Identity");
        if (mapped)
        {
            var function = new PdfShadingFunction(v => ReadStream(v).Bytes).Parse(document, tr!, 1);
            Span<double> output = stackalloc double[1];
            for (int i = 0; i < 256; i++)
            {
                function(i / 255d, output);
                transfer[i] = (byte)Math.Round(255 * Math.Clamp(output[0], 0, 1));
            }
        }
        for (int i = 0; i < coverage.Length; i++)
        {
            if ((i & 4095) == 0) cancellation.ThrowIfCancellationRequested();
            int v = luminosity ? (30 * rgb[3*i] + 59 * rgb[3*i+1] + 11 * rgb[3*i+2] + 50) / 100 : coverage[i];
            coverage[i] = mapped ? transfer[v] : (byte)v;
        }
        return coverage;
    }

    private static int Luma(int r,int g,int b) => (30*r+59*g+11*b+50)/100;

    private void Pixel(int x, int y, int color, int maskAlpha = 255)
    {
        int pixel = y * _image.Width + x;
        int i = pixel * 3;
        int alpha = (_alpha.Fill * maskAlpha + 127) / 255;
        if (_grayBlend) color=Luma((color>>16)&255,(color>>8)&255,color&255)*0x010101;
        if (_softMask != null) alpha = (alpha * _softMask[pixel] + 127) / 255;
        if (_groupShape != null) _groupShape[pixel] = 1;
        if (_knockout)
        {
            // Each covered pixel replaces the preceding object's contribution at
            // that point, including when the new object has zero opacity.
            if (_groupContribution != null) _groupContribution[pixel] = 0;
            if (_groupOpacity != null) _groupOpacity[pixel] = (byte)(_initialOpacity?[pixel] ?? _initialAlpha);
            if (_initialBackdrop == null) _image.Buffer.AsSpan(i, 3).Fill(255);
            else if (_grayBlend)
            {
                var rgb = _initialBackdrop.Buffer;
                _image.Buffer.AsSpan(i,3).Fill((byte)Luma(rgb[i],rgb[i+1],rgb[i+2]));
            }
            else _initialBackdrop.Buffer.AsSpan(i, 3).CopyTo(_image.Buffer.AsSpan(i, 3));
        }
        if (alpha == 0) return;
        if (_groupContribution != null)
        {
            _groupContribution[pixel] = (byte)(alpha + ((255 - alpha) * _groupContribution[pixel] + 127) / 255);
        }
        if (alpha == 255 && _alpha.Blend == "/Normal")
        {
            _image.Buffer[i] = (byte)(color >> 16);
            _image.Buffer[i + 1] = (byte)(color >> 8);
            _image.Buffer[i + 2] = (byte)color;
            if (_groupOpacity != null) _groupOpacity[pixel] = 255;
            return;
        }
        int backdropAlpha = _groupOpacity?[pixel] ?? 255;
        int blended = _alpha.Blend == "/Normal" || backdropAlpha == 0 ? color :
            PdfBlendMode.Apply(_alpha.Blend, _image.Buffer.AsSpan(i, 3), color);
        if (backdropAlpha == 255)
        {
            for (int channel = 0; channel < 3; channel++)
            {
                int mixed = (byte)(blended >> (16 - 8 * channel));
                int backdrop = _image.Buffer[i + channel];
                _image.Buffer[i + channel] = (byte)((alpha * mixed + (255 - alpha) * backdrop + 127) / 255);
            }
            return;
        }
        int coverage = alpha * 255 + backdropAlpha * (255 - alpha);
        for (int channel = 0; channel < 3; channel++)
        {
            int shift = 16 - channel * 8;
            int source = (byte)(color >> shift), mixed = (byte)(blended >> shift);
            int backdrop = _image.Buffer[i + channel];
            int premultiplied = alpha * ((255 - backdropAlpha) * source + backdropAlpha * mixed) + (255 - alpha) * backdropAlpha * backdrop;
            _image.Buffer[i + channel] = (byte)((premultiplied + coverage / 2) / coverage);
        }
        if (_groupOpacity != null) _groupOpacity[pixel] = (byte)((coverage + 127) / 255);
    }

    private void SetDash(List<object> items, float phase)
    {
        if (items.Count > 256 || phase < 0)
            throw new InvalidDataException("Invalid PDF dash pattern.");
        bool repeat = (items.Count & 1) != 0;
        float[] pattern = items.Count == 0 ? [] : new float[repeat ? items.Count * 2 : items.Count];
        bool nonzero = false;
        for (int i = 0; i < items.Count; i++)
        {
            float length = document.Number(items[i]);
            if (length < 0)
                throw new InvalidDataException("Invalid PDF dash pattern.");
            nonzero |= length != 0;
            pattern[i] = length;
        }
        if (!nonzero && items.Count != 0)
            throw new InvalidDataException("Invalid PDF dash pattern.");
        if (repeat) pattern.AsSpan(0, items.Count).CopyTo(pattern.AsSpan(items.Count));
        _stroke = _stroke with { Dash = pattern, Phase = phase };
    }

    private List<List<Vector2>> DashedPaths(List<Vector2> path, float[] pattern, Matrix3x2 inverse, double phase)
    {
        if (path.Count < 2) return [];
        var pieces = new List<List<Vector2>>();
        int index = 0;
        while (phase > 0 && phase >= pattern[index]) { phase -= pattern[index]; index = (index + 1) % pattern.Length; }
        double remaining = pattern[index] - phase;
        List<Vector2>? piece = null;
        for (int i = 1; i < path.Count; i++)
        {
            var delta = path[i] - path[i - 1];
            double length = Vector2.TransformNormal(delta, inverse).Length();
            if (!double.IsFinite(length)) throw new InvalidDataException("Invalid dashed segment length.");
            double position = 0;
            while (position < length)
            {
                Spend(1000);
                double end = Math.Min(length, position + remaining);
                if (remaining > 0 && end == position) throw new InvalidDataException("Dash length below drawing precision.");
                if ((index & 1) == 0)
                {
                    if (piece == null)
                    {
                        piece = [Vector2.Lerp(path[i - 1], path[i], (float)(position / length))];
                        pieces.Add(piece);
                    }
                    piece.Add(end == length ? path[i] : Vector2.Lerp(path[i - 1], path[i], (float)(end / length)));
                }
                remaining -= end - position;
                position = end;
                if (remaining <= 0)
                {
                    index = (index + 1) % pattern.Length;
                    remaining = pattern[index];
                    if ((index & 1) != 0 && remaining > 0) piece = null;
                }
            }
        }
        return pieces;
    }

    private void StrokeOutline(Matrix3x2 transform, Action? flush = null)
    {
        if (_stroke.Width < 0 || _stroke.MiterLimit < 1 || _stroke.Cap is < 0 or > 2 || _stroke.Join is < 0 or > 2)
            throw new InvalidDataException("Invalid line style.");
        if (_paths.Count == 0)
            return;
        var outlines = _paths.ToArray();
        ResetPath();
        // A zero-width hairline occupies one device pixel even under a scaled CTM.
        Matrix3x2 matrix = _stroke.Width == 0 ? Matrix3x2.Identity : transform;
        if (!Matrix3x2.Invert(matrix, out var inverse)) return;
        float radius = _stroke.Width == 0 ? .5f : _stroke.Width / 2;

        void Polygon(params ReadOnlySpan<Vector2> points)
        {
            if (_pathPoints > 240_000) flush?.Invoke();
            Spend(points.Length);
            double area = 0;
            for (int i = 0; i < points.Length; i++)
            {
                Vector2 a = points[i], b = points[(i + 1) % points.Length];
                area += (double)a.X * b.Y - (double)a.Y * b.X;
            }
            var vertices = RentContour(points.Length);
            for (int i = 0; i < points.Length; i++)
            {
                int index = area < 0 ? points.Length - 1 - i : i;
                vertices.Add(Vector2.Transform(points[index], matrix));
            }
            AddSubpath(vertices);
        }

        float deviceRadius = radius * (new Vector2(matrix.M11, matrix.M12).Length() + new Vector2(matrix.M21, matrix.M22).Length());
        // Four sides keep radial error below a tenth of a pixel for a subpixel join.
        int minimum = deviceRadius <= .5f ? 4 : 12;
        int steps = (int)Math.Clamp(MathF.Ceiling(MathF.PI * MathF.Sqrt(deviceRadius * 2)), minimum, 512);
        void Disk(Vector2 center)
        {
            Span<Vector2> vertices = stackalloc Vector2[steps];
            for (int i = 0; i < steps; i++)
            {
                var (sine, cosine) = MathF.SinCos(2 * MathF.PI * i / steps);
                vertices[i] = center + radius * new Vector2(cosine, sine);
            }
            Polygon(vertices);
        }

        var pattern = _stroke.Dash;
        Matrix3x2 userSpace = default;
        double phase = 0;
        if (pattern is { Length: > 0 })
        {
            if (!Matrix3x2.Invert(_transform, out userSpace)) return;
            double period = 0;
            foreach (float length in pattern) period += length;
            phase = _stroke.Phase % period;
        }
        // Round joins span at most half a circle. Reuse the scratch space for every join.
        Span<Vector2> fanBuffer = _stroke.Join == 1 ? stackalloc Vector2[(steps + 1) / 2 + 3] : default;
        foreach (var outline in outlines)
        {
            if (pattern is { Length: > 0 })
            {
                foreach (var piece in DashedPaths(outline, pattern, userSpace, phase))
                    StrokePath(piece, fanBuffer);
            }
            else
                StrokePath(outline, fanBuffer);
            ReturnContour(outline);
        }

        void StrokePath(List<Vector2> path, Span<Vector2> fanBuffer)
        {
            if (path.Count < 2) return;
            Span<Vector2> points = path.Count <= 64 ? stackalloc Vector2[path.Count] : new Vector2[path.Count];
            int count = 0;
            foreach (var device in path)
            {
                var p = Vector2.Transform(device, inverse);
                if (count == 0 || p != points[count - 1]) points[count++] = p;
            }
            points = points[..count];
            if (count == 1)
            {
                if (_stroke.Cap == 1) Disk(points[0]);
                return;
            }
            bool closed = points[0] == points[^1];
            int segments = points.Length - 1;
            Span<Vector2> normals = segments <= 64 ? stackalloc Vector2[segments] : new Vector2[segments];
            for (int i = 0; i < segments; i++)
            {
                var a = points[i];
                var b = points[i + 1];
                var dir = Vector2.Normalize(b - a);
                var n = radius * new Vector2(-dir.Y, dir.X);
                normals[i] = n;
                if (!closed && _stroke.Cap == 2)
                {
                    if (i == 0) a -= radius * dir;
                    if (i == segments - 1) b += radius * dir;
                }
                Polygon(a + n, b + n, b - n, a - n);
            }
            if (!closed && _stroke.Cap == 1) { Disk(points[0]); Disk(points[^1]); }
            for (int i = closed ? 0 : 1; i < segments; i++)
            {
                var p = points[i];
                var before = normals[(i + segments - 1) % segments];
                var after = normals[i];
                if (before == after) continue;
                float cross = before.X * after.Y - before.Y * after.X;
                if (cross > 0) { before = -before; after = -after; }
                if (_stroke.Join == 1)
                {
                    if (cross == 0) { Disk(p); continue; }
                    float sweep = MathF.Atan2(cross, Vector2.Dot(before, after));
                    int pieces = Math.Max(1, (int)MathF.Ceiling(Math.Abs(sweep) * steps / MathF.Tau));
                    Span<Vector2> fan = fanBuffer[..(pieces + 2)];
                    fan[0] = p;
                    fan[1] = p + before;
                    for (int j = 1; j < pieces; j++)
                    {
                        var (sin, cos) = MathF.SinCos(sweep * j / pieces);
                        fan[j + 1] = p + new Vector2(before.X * cos - before.Y * sin, before.X * sin + before.Y * cos);
                    }
                    fan[^1] = p + after;
                    Polygon(fan);
                    continue;
                }
                var mid = (before + after) / 2;
                float squared = mid.LengthSquared();
                if (_stroke.Join == 0 && squared > 0 && radius / MathF.Sqrt(squared) <= _stroke.MiterLimit)
                    Polygon(p, p + before, p + mid * (radius * radius / squared), p + after);
                else Polygon(p, p + before, p + after);
            }
        }
    }

    private void Stroke()
    {
        bool cappedSegment = _stroke.Cap == 1 && _stroke.Dash is not { Length: > 0 } &&
            _paths.Count == 1 && _paths[0].Count == 2;
        byte[]? strokeMask = null;
        void FlushOutline()
        {
            // Stroke polygons share a winding. Union each batch before applying opacity once.
            if (strokeMask == null)
            {
                int length = checked(_image.Width * _image.Height);
                if (length > _streamBudget) throw new InvalidDataException("Stroke mask exceeds render budget.");
                _streamBudget -= length;
                Spend(length);
                strokeMask = new byte[length];
            }
            Fill(false, strokeMask);
            ClearPath();
        }
        StrokeOutline(_transform, _pathPoints > 1000 && !_components.Stroke.IsPattern ? FlushOutline : null);
        var fillSpace = _components.Fill;
        _components.Fill = _components.Stroke;
        int fillColor = _color;
        int fillAlpha = _alpha.Fill;
        _alpha.Fill = _alpha.Stroke;
        _color = _stroke.Color;
        // The two round caps are separate outlines. Preserve a subpixel rule even when its
        // body and both caps miss every pixel center.
        float width = _stroke.Width * MathF.Max(new Vector2(_transform.M11, _transform.M12).Length(),
            new Vector2(_transform.M21, _transform.M22).Length());
        if (strokeMask != null)
        {
            FlushOutline();
            if (_visible && _components.Fill.Tint?.Invisible != true)
                for (int y = 0; y < _image.Height; y++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    for (int x = 0; x < _image.Width; x++)
                        if (strokeMask[y * _image.Width + x] != 0) Pixel(x, y, _color);
                }
            _streamBudget += strokeMask.Length;
        }
        else if (width is > 0 and < 1 && _visible && !_components.Fill.IsPattern &&
            _components.Fill.Tint?.Invisible != true && _paths.Count > 0 && _image.Width <= 32768)
            FillAntialiasedOutline();
        else if (!(cappedSegment && _paths.Count == 3 && _visible && !_components.Fill.IsPattern &&
              _components.Fill.Tint?.Invisible != true && FillThinRectangle(_paths[0])))
            Fill(false);
        _alpha.Fill = fillAlpha;
        _color = fillColor;
        _components.Fill = fillSpace;
        ClearPath();
    }

    // Integrate horizontal coverage of the complete outline so overlapping caps and joins paint only once.
    private void FillAntialiasedOutline()
    {
        const int samples = 8;
        int left = _clip?.Left ?? 0, right = _clip?.Right ?? _image.Width;
        if (left >= right) return;
        float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
        foreach (var path in _paths)
        foreach (var point in path)
        {
            minY = Math.Min(minY, point.Y);
            maxY = Math.Max(maxY, point.Y);
        }
        int first = (int)Math.Clamp(MathF.Floor(minY), _clip?.Top ?? 0, _clip?.Bottom ?? _image.Height);
        int end = (int)Math.Clamp(MathF.Ceiling(maxY), _clip?.Top ?? 0, _clip?.Bottom ?? _image.Height);
        if (first >= end) return;
        Spend(_pathPoints * (1L + BitOperations.Log2((uint)_pathPoints)));
        var edges = PrepareScanEdges();
        var area = _outlineCoverage;
        if (area == null || area.Length < right) area = _outlineCoverage = new float[right];
        for (int y = first; y < end; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            int lo = right, hi = left;
            for (int sample = 0; sample < samples; sample++)
            {
                _fillHits.Clear();
                edges.Intersections(y + (sample + .5f) / samples, _fillHits);
                Spend(1 + _fillHits.Count);
                _fillHits.Sort();
                int winding = 0;
                float start = 0;
                foreach (var (x, direction) in _fillHits)
                {
                    if (winding == 0) start = Math.Clamp(x, left, right);
                    winding += direction;
                    if (winding != 0) continue;
                    float stop = Math.Clamp(x, left, right);
                    if (stop <= start) continue;
                    int from = (int)start, until = (int)MathF.Ceiling(stop);
                    Spend(until - from);
                    lo = Math.Min(lo, from);
                    hi = Math.Max(hi, until);
                    for (int col = from; col < until; col++)
                        area[col] += MathF.Min(stop, col + 1) - MathF.Max(start, col);
                }
            }
            Spend(Math.Max(0, hi - lo));
            for (int x = lo; x < hi; x++)
            {
                int opacity = (int)MathF.Round(area[x] * (255f / samples));
                area[x] = 0;
                if (opacity > 0 && (_clip == null || _clip.Contains(x, y, _image.Width)))
                    Pixel(x, y, _color, Math.Min(255, opacity));
            }
        }
    }

    private PdfFont CurrentFont()
    {
        if (!_inText || _style.Font == null) throw new InvalidDataException("Missing PDF text state.");
        var fontObject = _style.Font is string name ? document.Dictionary(_resources["/Font"])[name] : _style.Font;
        if (!_fonts.TryGetValue(fontObject, out var font))
        {
            font = new PdfFont(document, document.Dictionary(fontObject), value => ReadStream(value).Bytes);
            _fonts.Add(fontObject, font);
        }
        return font;
    }

    private void ShowText(string text)
    {
        var font = CurrentFont();
        if (_paths.Count > 0) throw new NotSupportedException("Text inside an unfinished vector path is unsupported.");
        for (int i = 0; i < text.Length;)
        {
            Spend(50);
            int start = i;
            int code = font.ReadCode(text, ref i);
            if (font.Type3 is {} type3)
            {
                if (_style.Mode!=3 && _visible && type3.Procedure(code) is {} program)
                {
                    var saved=(_transform,_textMatrix,_lineMatrix,_textClip);
                    _transform=type3.Matrix * Matrix3x2.CreateScale(_style.Size*_style.HorizontalScale,_style.Size) *
                        Matrix3x2.CreateTranslation(0,_style.Rise) * _textMatrix * _transform;
                    _inText=false;
                    _textClip=null;
                    DrawForm(type3.Form,program,true);
                    (_transform,_textMatrix,_lineMatrix,_textClip)=saved;
                    _inText=true;
                }
                float step=font.Width(code)*_style.Size/1000+_style.CharacterSpacing+(code==32?_style.WordSpacing:0);
                _textMatrix=Matrix3x2.CreateTranslation(step*_style.HorizontalScale,0)*_textMatrix;
                continue;
            }
            float scale = _style.Size / font.UnitsPerEm;
            var vertical = font.Vertical ? font.VerticalMetrics(code) : default;
            var origin = new Vector2(-vertical.X * _style.Size * _style.HorizontalScale / 1000, _style.Rise - vertical.Y * _style.Size / 1000);
            var matrix = Matrix3x2.CreateScale(scale * _style.HorizontalScale * font.OutlineWidthScale, scale) * Matrix3x2.CreateTranslation(origin) * _textMatrix * _transform;
            Vector2 Map(Vector2 p) => Vector2.Transform(p, matrix);
            if (_style.Mode != 3)
            {
                void Move(Vector2 p)
                {
                    Spend(1);
                    var contour = RentContour(8);
                    contour.Add(Map(p));
                    AddSubpath(contour);
                }
                void Line(Vector2 p) { Spend(1); LineTo(Map(p)); }
                if (font.Cff is { } cff)
                    cff.Draw(font.Glyph(code), Move, Line, (b, c, d) => Curve(Current[^1], Map(b), Map(c), Map(d), 0));
                else if (font.Type1 is { } type1)
                    type1.Draw(font.Glyph(code), Move, Line, (b,c,d) => Curve(Current[^1], Map(b), Map(c), Map(d), 0));
                else font.TrueType.Draw(font.Glyph(code), Move, Line, (control, end) =>
                {
                    var a = Current[^1]; var b = Map(control); var d = Map(end);
                    Curve(a, Vector2.Lerp(a, b, 2f / 3), Vector2.Lerp(d, b, 2f / 3), d, 0);
                });
            }
            if (font.Type1 is { Stroked: true } stroked && _style.Mode != 3)
            {
                var savedStroke=_stroke;
                _stroke=new(0,stroked.StrokeWidth,0,0,10);
                StrokeOutline(stroked.FontMatrix*matrix);
                _stroke=savedStroke;
            }
            if (_style.Mode>=4)
            {
                if (_textClip==null)
                {
                    int pixels=checked(_image.Width*_image.Height);
                    if (pixels>_streamBudget) throw new InvalidDataException("Text clip exceeds render budget.");
                    Spend(pixels);
                    _streamBudget-=pixels;
                    _textClip=new byte[pixels];
                }
                Fill(false,_textClip);
            }
            int paint=_style.Mode&3;
            if (paint is 0 or 2)
            {
                if (antialiasText && _visible && !_components.Fill.IsPattern && _components.Fill.Tint?.Invisible != true &&
                    !_knockout && _paths.Count > 0 && _image.Width <= 32768)
                    FillAntialiasedOutline();
                else
                    Fill(false);
            }
            if (paint is 1 or 2)
            {
                foreach (var path in _paths)
                    if (path.Count>1 && path[^1]!=path[0]) path.Add(path[0]);
                Stroke();
            }
            ClearPath();
            float advance = (font.Vertical ? vertical.Advance : font.Width(code)) / 1000 * _style.Size + _style.CharacterSpacing;
            if (i == start + 1 && text[start] == 32) advance += _style.WordSpacing;
            _textMatrix = (font.Vertical ? Matrix3x2.CreateTranslation(0, advance) : Matrix3x2.CreateTranslation(advance * _style.HorizontalScale, 0)) * _textMatrix;
        }
    }

    private void DrawAnnotation(Dictionary<string, object> annotation, Matrix3x2 pageTransform)
    {
        int flags = annotation.TryGetValue("/F", out var f) ? checked((int)document.Number(f)) : 0;
        if ((flags & (2 | 32)) != 0 || Equals(annotation.GetValueOrDefault("/Subtype"), "/Popup")) return;
        if (annotation.TryGetValue("/OC",out var layer) && !LayerVisible(layer)) return;
        // Raster DPI changes output resolution. The page is viewed at its nominal zoom.
        if ((flags & 16)!=0)
        {
            var (lo,hi)=Box(annotation["/Rect"]);
            var pivot=new Vector2(lo.X,hi.Y);
            var anchor=Vector2.Transform(pivot,pageTransform);
            float scale=new Vector2(pageTransform.M11,pageTransform.M12).Length();
            pageTransform=Matrix3x2.CreateTranslation(-pivot)*Matrix3x2.CreateScale(scale,-scale)*Matrix3x2.CreateTranslation(anchor);
        }
        if (!annotation.TryGetValue("/AP", out var appearance))
        {
            if (Equals(annotation.GetValueOrDefault("/Subtype"), "/Link"))
            {
                if (annotation.TryGetValue("/BS", out var style))
                {
                    var borderStyle = document.Dictionary(style);
                    if (borderStyle.TryGetValue("/W", out var width) && document.Number(width) == 0) return;
                }
                else if (annotation.TryGetValue("/Border", out var border) && document.ArrayValue(border) is { Count: >= 3 } values && document.Number(values[2]) == 0) return;
            }
            if (Equals(annotation.GetValueOrDefault("/Subtype"),"/FreeText"))
            {
                DrawFreeText(annotation,pageTransform);
                return;
            }
            if (Equals(annotation.GetValueOrDefault("/Subtype"), "/Widget"))
                DrawTextWidget(annotation, pageTransform);
            else DrawSimpleAnnotation(annotation, pageTransform);
            return;
        }
        object normal = document.Dictionary(appearance)["/N"];
        var dictionary = document.Dictionary(normal);
        if (!dictionary.ContainsKey("/BBox") && !Equals(dictionary.GetValueOrDefault("/Subtype"), "/Form"))
        {
            string? state = annotation.TryGetValue("/AS", out var entry) ? document.Resolve(entry) as string : null;
            if (state == "/Off" && !dictionary.ContainsKey(state) && Equals(annotation.GetValueOrDefault("/Subtype"), "/Widget"))
                return;
            if (state == null || !dictionary.TryGetValue(state, out var selected))
                throw new NotSupportedException("Missing selected annotation appearance.");
            normal = selected;
        }
        var (header, bytes) = ReadStream(normal);
        if (header.TryGetValue("/Subtype", out var subtype) && !Equals(subtype, "/Form")) throw new InvalidDataException("Invalid appearance stream.");
        var (a, b) = Box(header["/BBox"]);
        var matrix = FormMatrix(header);
        Vector2[] corners = [Vector2.Transform(a,matrix),Vector2.Transform(b,matrix),
            Vector2.Transform(new(a.X,b.Y),matrix),Vector2.Transform(new(b.X,a.Y),matrix)];
        Vector2 min = new(corners.Min(p => p.X), corners.Min(p => p.Y)), max = new(corners.Max(p => p.X), corners.Max(p => p.Y));
        var (lower, upper) = Box(annotation["/Rect"]);
        if (max.X == min.X || max.Y == min.Y || lower.X == upper.X || lower.Y == upper.Y) return;
        ClearPath();
        _clip = null;
        _color = 0;
        _softMask = null;
        _alpha = (255, 255, "/Normal");
        _components = (new(1), new(1));
        _style = new(null, 0, 0, 0, 0, 1, 0);
        _stroke = new(0, 1, 0, 0, 10);
        _transform = Matrix3x2.CreateTranslation(-min) * Matrix3x2.CreateScale((upper - lower) / (max - min)) *
            Matrix3x2.CreateTranslation(lower) * pageTransform;
        DrawForm(header, bytes);
    }

    private void DrawButtonIcon(object icon,Dictionary<string,object> appearance,Vector2 lower,Vector2 upper,float border)
    {
        var (header,contents)=ReadStream(icon);
        if (!Equals(header.GetValueOrDefault("/Subtype"),"/Form")) throw new InvalidDataException("Invalid button icon form.");
        var fit=appearance.TryGetValue("/IF",out var entry)?document.Dictionary(entry):new();
        if (!GroupFlag(fit,"/FB")) {lower+=new Vector2(border);upper-=new Vector2(border);}
        var area=upper-lower;
        if (area.X<=0 || area.Y<=0) return;
        var (min,max)=Box(header["/BBox"]);
        var matrix=FormMatrix(header);
        var p=Vector2.Transform(min,matrix);
        Vector2 origin=p,end=p;
        foreach (var corner in new Vector2[]{max,new(min.X,max.Y),new(max.X,min.Y)})
        {
            p=Vector2.Transform(corner,matrix);
            origin=Vector2.Min(origin,p);end=Vector2.Max(end,p);
        }
        var extent=end-origin;
        if (extent.X==0 || extent.Y==0) return;
        var scale=area/extent;
        bool resize=fit.GetValueOrDefault("/SW") switch
        {
            null or "/A" => true, "/B" => scale.X<1 || scale.Y<1,
            "/S" => scale.X>1 && scale.Y>1, "/N" => false,
            _ => throw new InvalidDataException("Invalid icon scaling policy.")
        };
        if (!resize) scale=Vector2.One;
        else if (fit.GetValueOrDefault("/S") is null or "/P") scale=new(Math.Min(scale.X,scale.Y));
        else if (!Equals(fit["/S"],"/A")) throw new InvalidDataException("Invalid icon scaling type.");
        var alignment=new Vector2(.5f);
        if (fit.TryGetValue("/A",out var align))
        {
            var fractions=document.ArrayValue(align);
            if (fractions.Count!=2) throw new InvalidDataException("Invalid icon alignment.");
            alignment=new(document.Number(fractions[0]),document.Number(fractions[1]));
            if (alignment!=Vector2.Clamp(alignment,Vector2.Zero,Vector2.One)) throw new InvalidDataException("Invalid icon alignment.");
        }
        var saved=(_transform,_clip);
        StartSubpath([Point(lower.X,lower.Y),Point(upper.X,lower.Y),Point(upper.X,upper.Y),Point(lower.X,upper.Y)]);
        _clipRule=false;
        _clip=MakePendingClip();
        ClearPath();
        var offset=lower+(area-extent*scale)*alignment-origin*scale;
        _transform=Matrix3x2.CreateScale(scale)*Matrix3x2.CreateTranslation(offset)*_transform;
        DrawForm(header,contents);
        (_transform,_clip)=saved;
    }

    private void DrawFreeText(Dictionary<string,object> annotation,Matrix3x2 pageTransform)
    {
        var field=new Dictionary<string,object>(annotation) {["/FT"]="/Tx",["/Ff"]="4096"};
        if (annotation.TryGetValue("/Contents",out var contents)) field["/V"]=contents;
        if (annotation.TryGetValue("/RC",out var rich))
        {
            field["/RV"]=rich;
            field["/Ff"]="33558528";
        }
        var appearance=new Dictionary<string,object>();
        if (annotation.TryGetValue("/C",out var fill)) appearance["/BG"]=fill;
        if (annotation.TryGetValue("/Rotate",out var rotation)) appearance["/R"]=rotation;
        float width=annotation.TryGetValue("/BS",out var borderStyle) &&
            document.Dictionary(borderStyle).TryGetValue("/W",out var w)?document.Number(w):1;
        if (!annotation.ContainsKey("/BS") && annotation.TryGetValue("/Border",out var border) && document.ArrayValue(border) is {Count:>=3} b)
            width=document.Number(b[2]);
        if (width<0) throw new InvalidDataException("Invalid free text border.");
        var textField=new PdfTextField(document,field,v=>ReadStream(v).Bytes);
        var (fontName,_,color)=textField.Appearance();
        var ink=color.Select(c=>(object)c.ToString(CultureInfo.InvariantCulture)).ToList();
        if (width>0) appearance["/BC"]=ink;
        if (annotation.TryGetValue("/CL",out var callout))
        {
            var vertices=document.ArrayValue(callout);
            if (vertices.Count is not (4 or 6)) throw new InvalidDataException("Invalid free text callout.");
            var leader=new Dictionary<string,object>(annotation) {["/Subtype"]="/PolyLine",["/Vertices"]=vertices,
                ["/C"]=ink,["/IC"]=ink,["/LE"]=new List<object> {annotation.GetValueOrDefault("/LE")??"/None","/None"}};
            DrawSimpleAnnotation(leader,pageTransform);
        }
        if (annotation.TryGetValue("/RD",out var rd))
        {
            var (lo,hi)=Box(annotation["/Rect"]);
            var delta=PdfShadingFunction.Numbers(document,rd,4);
            if (delta.Any(v=>v<0)) throw new InvalidDataException("Negative free text inset.");
            field["/Rect"]=new[]{lo.X+delta[0],lo.Y+delta[3],hi.X-delta[2],hi.Y-delta[1]}
                .Select(v=>(object)v.ToString(CultureInfo.InvariantCulture)).ToList();
        }
        if (!field.ContainsKey("/BS")) field["/BS"]=new Dictionary<string,object> {["/W"]=width.ToString(CultureInfo.InvariantCulture)};
        field["/MK"]=appearance;
        var resources=new Dictionary<string,object>(_resources);
        var fonts=resources.TryGetValue("/Font",out var faces)?new Dictionary<string,object>(document.Dictionary(faces)):new();
        if (!fonts.ContainsKey(fontName))
        {
            string face=fontName switch {"/Helv"=>"/Helvetica","/TiRo"=>"/Times-Roman","/Cour"=>"/Courier",_=>fontName};
            fonts[fontName]=new Dictionary<string,object> {["/Subtype"]="/Type1",["/BaseFont"]=face,["/Encoding"]="/WinAnsiEncoding"};
        }
        resources["/Font"]=fonts;
        DrawTextWidget(field,pageTransform,resources);
    }

    private void DrawTextWidget(Dictionary<string, object> widget, Matrix3x2 pageTransform,Dictionary<string,object>? freeTextResources=null)
    {
        var field = new PdfTextField(document, widget, value=>ReadStream(value).Bytes);
        var (lo, hi) = Box(widget["/Rect"]);
        if (lo.X == hi.X || lo.Y == hi.Y) return;
        ClearPath();
        _transform = pageTransform;
        _clip = null;
        _softMask = null;
        _alpha = (255, 255, "/Normal");
        if (widget.TryGetValue("/CA",out var opacity)) _alpha.Fill=_alpha.Stroke=(int)Math.Round(255*Math.Clamp(document.Number(opacity),0,1));
        _components = (new(1), new(1));
        void Rect(Vector2 min, Vector2 max) =>
            StartSubpath([Point(min.X,min.Y), Point(max.X,min.Y), Point(max.X,max.Y), Point(min.X,max.Y), Point(min.X,min.Y)]);
        Rect(lo,hi);
        _clipRule = false;
        _clip = MakePendingClip();
        ClearPath();
        var mk = widget.TryGetValue("/MK", out var appearance) ? document.Dictionary(appearance) : new();
        if (mk.TryGetValue("/R",out var rotation))
        {
            float angle=document.Number(rotation);
            if (angle%90!=0) throw new InvalidDataException("Invalid widget rotation.");
            int turn=((checked((int)angle)%360)+360)%360;
            if (turn!=0)
            {
                var dimensions=hi-lo;
                var local=turn switch
                {
                    90 => new Matrix3x2(0,1,-1,0,hi.X,lo.Y),
                    180 => new Matrix3x2(-1,0,0,-1,hi.X,hi.Y),
                    _ => new Matrix3x2(0,-1,1,0,lo.X,hi.Y)
                };
                _transform=local*pageTransform;
                lo=Vector2.Zero;
                hi=turn==180?dimensions:new(dimensions.Y,dimensions.X);
            }
        }
        void Outline(Vector2 min,Vector2 max)
        {
            if (!field.Radio) { Rect(min,max); return; }
            Circle((min+max)/2,Math.Min(max.X-min.X,max.Y-min.Y)/2);
        }
        void Circle(Vector2 center,float radius)
        {
            Vector2 At(float x,float y)=>Point(center.X+x*radius,center.Y+y*radius);
            const float k=.55228475f;
            StartSubpath([At(1,0)]);
            Curve(Current[^1],At(1,k),At(k,1),At(0,1),0);
            Curve(Current[^1],At(-k,1),At(-1,k),At(-1,0),0);
            Curve(Current[^1],At(-1,-k),At(-k,-1),At(0,-1),0);
            Curve(Current[^1],At(k,-1),At(1,-k),At(1,0),0);
        }
        int Color(float[] values)
        {
            int B(int i) => (int)MathF.Round(Math.Clamp(values[i], 0, 1) * 255);
            return values.Length switch
            {
                1 => B(0) * 0x010101, 3 => B(0) << 16 | B(1) << 8 | B(2), 4 => DeviceCmyk.ToRgb(B(0), B(1), B(2), B(3)),
                _ => throw new InvalidDataException("Invalid widget color.")
            };
        }
        if (mk.TryGetValue("/BG", out var background) && document.ArrayValue(background) is { Count: > 0 } bg)
        {
            _color = Color(bg.Select(document.Number).ToArray());
            Outline(lo,hi); Fill(false); ClearPath();
        }
        float border = 0;
        if (mk.TryGetValue("/BC", out var borderColor) && document.ArrayValue(borderColor) is { Count: > 0 } bc)
        {
            border = 1;
            string borderKind="/S";
            List<object>? dash=null;
            if (widget.TryGetValue("/BS", out var borderStyle))
            {
                var bs = document.Dictionary(borderStyle);
                if (bs.TryGetValue("/S",out var style)) borderKind=(string)document.Resolve(style);
                if (borderKind=="/D") dash=bs.TryGetValue("/D",out var pattern)?document.ArrayValue(pattern):["3"];
                if (bs.TryGetValue("/W", out var width)) border = document.Number(width);
            }
            if (border < 0) throw new InvalidDataException("Negative widget border.");
            if (border > 0)
            {
                _stroke = new(Color(bc.Select(document.Number).ToArray()), border, 0, 0, 10);
                if (dash!=null) SetDash(dash,0);
                if (borderKind=="/U")
                    StartSubpath([Point(lo.X,lo.Y),Point(hi.X,lo.Y)]);
                else if (borderKind is "/S" or "/D")
                    Outline(lo + new Vector2(border / 2), hi - new Vector2(border / 2));
                else if (borderKind is not ("/B" or "/I")) throw new InvalidDataException("Invalid widget border style.");
                if (borderKind is not ("/B" or "/I")) Stroke();
                if (borderKind is "/B" or "/I")
                {
                    float w=Math.Min(border,Math.Min(hi.X-lo.X,hi.Y-lo.Y)/4);
                    var a=lo;var b=hi;
                    int dark=(_stroke.Color>>1)&0x7f7f7f;
                    int light=dark+0x808080;
                    bool inset=borderKind=="/I";
                    _color=inset?dark:light;
                    StartSubpath([Point(a.X,a.Y),Point(a.X,b.Y),Point(b.X,b.Y),Point(b.X-w,b.Y-w),Point(a.X+w,b.Y-w),Point(a.X+w,a.Y+w)]);
                    Fill(false);ClearPath();
                    _color=inset?light:dark;
                    StartSubpath([Point(a.X,a.Y),Point(b.X,a.Y),Point(b.X,b.Y),Point(b.X-w,b.Y-w),Point(b.X-w,a.Y+w),Point(a.X+w,a.Y+w)]);
                    Fill(false);ClearPath();
                    border*=2;
                }
            }
        }
        string text;
        if (field.Button)
        {
            string caption = mk.TryGetValue("/CA",out var label) ? field.Label(label) : "";
            if (field.Push)
            {
                int layout=mk.TryGetValue("/TP",out var position)?checked((int)document.Number(position)):0;
                if (layout is <0 or >6) throw new InvalidDataException("Invalid button caption position.");
                text=layout==1?"":caption;
                if (layout!=0 && mk.TryGetValue("/I",out var icon))
                {
                    var iconLo=lo;
                    var iconHi=hi;
                    if (text.Length>0)
                    {
                        float em=field.Appearance().Size;
                        if (em<=0) em=Math.Min(12,hi.Y-lo.Y);
                        float labelHeight=Math.Min((hi.Y-lo.Y)/2,1.2f*em+border*2);
                        float labelWidth=Math.Min((hi.X-lo.X)*.75f,text.Length*em*.6f+border*2+4);
                        switch (layout)
                        {
                            case 2: iconLo.Y=hi.Y=lo.Y+labelHeight;break;
                            case 3: iconHi.Y=lo.Y=hi.Y-labelHeight;break;
                            case 4: iconHi.X=lo.X=hi.X-labelWidth;break;
                            case 5: iconLo.X=hi.X=lo.X+labelWidth;break;
                        }
                    }
                    DrawButtonIcon(icon,mk,iconLo,iconHi,border);
                }
            }
            else
            {
                if (!field.Checked(widget)) return;
                if (field.Radio && caption.Length==0)
                {
                    _color=0;
                    Circle((hi+lo)/2,Math.Max(0,Math.Min(hi.X-lo.X,hi.Y-lo.Y)/4-border/2));
                    Fill(false); ClearPath(); return;
                }
                text=caption.Length==0?"3":caption;
            }
        }
        else text=field.IsList?"":field.Text;
        if (text.Length == 0 && !field.IsList) return;
        var (fontName, size, color) = field.Appearance();
        _color = Color(color);
        var previousResources = _resources;
        _resources = freeTextResources??field.Resources;
        if (field.Button && !field.Push)
        {
            fontName="/ButtonMark";
            _resources=new() { ["/Font"]=new Dictionary<string,object> { [fontName]=new Dictionary<string,object>
                { ["/Type"]="/Font",["/Subtype"]="/Type1",["/BaseFont"]="/ZapfDingbats" } } };
        }
        if (field.Push && fontName=="/Helv" && (!_resources.TryGetValue("/Font",out var faces) ||
            !document.Dictionary(faces).ContainsKey(fontName)))
            _resources=new() { ["/Font"]=new Dictionary<string,object> { [fontName]=new Dictionary<string,object>
                { ["/Type"]="/Font",["/Subtype"]="/Type1",["/BaseFont"]="/Helvetica" } } };
        if (field.Styled)
        {
            DrawRichText(field,text,fontName,size,lo,hi,border);
            _resources=previousResources;
            return;
        }
        var fontSettings = document.Dictionary(document.Dictionary(_resources["/Font"])[fontName]);
        _style = new(fontName, size, 0, 0, 0, 1, 0);
        _inText = true;
        var font = CurrentFont();
        var encoding=field.Button && !field.Push?null:new PdfWidgetEncoding(document,fontSettings,font,v=>ReadStream(v).Bytes);
        char[] Encode(string label)=>encoding?.Encode(label,field.Multiline)??label.ToCharArray();
        float Width(char token)=>encoding?.Width(token)??font.Width(token);
        void PaintLabel(string label)=>ShowText(encoding?.Bytes(label)??label);
        var codes=Encode(text);
        float margin = freeTextResources==null?Math.Max(1,border)*2:border;
        float available = Math.Max(0, hi.X - lo.X - 2 * margin);
        float height = hi.Y - lo.Y - 2 * margin;
        if (size == 0)
        {
            float ems = 0;
            foreach (char c in codes) ems += Width(c) / 1000;
            size = field.Multiline || field.IsList ? Math.Min(height, 12) : Math.Min(height, ems > 0 ? available / ems : height);
        }
        if (size > 0 && available > 0 && height > 0)
        {
            if (border > 0)
            {
                Rect(lo + new Vector2(border), hi - new Vector2(border));
                _clipRule = false;
                _clip = MakePendingClip();
                ClearPath();
            }
            _style = _style with { Size = size };
            float baseline = field.Multiline ? hi.Y - margin - size - (freeTextResources==null?border:0) : (hi.Y + lo.Y) / 2 - .375f * size;
            int start = 0;
            if (field.IsList)
            {
                int normal = _color;
                float top = hi.Y - border - margin, rowHeight = 1.1f * size;
                foreach (var item in field.ListItems())
                {
                    if (top <= lo.Y + border) break;
                    if (item.Selected)
                    {
                        _color = 0;
                        Rect(new(lo.X + border, top - rowHeight), new(hi.X-border, top));
                        Fill(false);
                        ClearPath();
                    }
                    _color = item.Selected ? 0xffffff : normal;
                    var label = new string(Encode(item.Text));
                    float width = 0;
                    foreach (char c in label) width += Width(c)*size/1000;
                    float x = field.Alignment switch { 0 => lo.X + margin + border, 1 => (lo.X + hi.X-width)/2,
                        2 => hi.X-margin-border-width, _ => throw new InvalidDataException("Invalid list field alignment.") };
                    _textMatrix = Matrix3x2.CreateTranslation(x,top - .9f*size);
                    PaintLabel(label);
                    top -= rowHeight;
                }
            }
            if (field.Cells > 0)
            {
                float cell = (hi.X - lo.X - 2 * border) / field.Cells;
                int visible = Math.Min(field.Cells, codes.Length);
                int first = field.Alignment switch { 0 => 0, 1 => (field.Cells-visible)/2, 2 => field.Cells-visible,
                    _ => throw new InvalidDataException("Invalid comb field alignment.") };
                for (int i = 0; i < visible; i++)
                {
                    float center = lo.X + border + (first + i + .5f) * cell;
                    _textMatrix = Matrix3x2.CreateTranslation(center - Width(codes[i])*size/2000, baseline);
                    PaintLabel(codes[i].ToString());
                }
                start = codes.Length;
            }
            while (start < codes.Length && baseline + size >= lo.Y)
            {
                int end = start, space = -1;
                float width = 0, beforeSpace = 0;
                while (end < codes.Length && (!field.Multiline || codes[end] != '\n'))
                {
                    float advance = Width(codes[end]) * size / 1000;
                    if (field.Multiline && end > start && width + advance > available)
                    {
                        if (space >= start) { end = space; width = beforeSpace; }
                        break;
                    }
                    if (codes[end] == ' ') { space = end; beforeSpace = width; }
                    width += advance;
                    end++;
                }
                float x = (field.Button ? 1 : field.Alignment) switch
                {
                    0 => lo.X + margin, 1 => (hi.X + lo.X - width) / 2, 2 => hi.X - margin - width,
                    _ => throw new InvalidDataException("Invalid widget alignment.")
                };
                _textMatrix = Matrix3x2.CreateTranslation(x, baseline);
                if (end > start) PaintLabel(new string(codes, start, end - start));
                start = end;
                if (start < codes.Length && codes[start] is '\n' or ' ') start++;
                baseline -= size;
            }
        }
        _inText = false;
        _resources = previousResources;
    }

    private void DrawRichText(PdfTextField field,string text,string defaultName,float defaultSize,Vector2 lo,Vector2 hi,float border)
    {
        float margin=Math.Max(1,border)*2;
        float available=hi.X-lo.X-2*margin;
        if (available<=0) return;
        int defaultColor=_color;
        var faces=new Dictionary<string,object>(document.Dictionary(_resources["/Font"]));
        _resources=new(_resources) {["/Font"]=faces};
        _inText=true;
        var cache=new Dictionary<(string?,bool,bool),(string Name,PdfWidgetEncoding Encoding)>();
        (string Name,PdfWidgetEncoding Encoding) Face(PdfRichStyle style)
        {
            var key=(style.Family,style.Bold,style.Italic);
            if (cache.TryGetValue(key,out var found)) return found;
            string name=defaultName;
            if (style.Family!=null || style.Bold || style.Italic)
            {
                string family=style.Family??((string)document.Dictionary(faces[defaultName])["/BaseFont"]).TrimStart('/').ToLowerInvariant();
                string baseName=family switch
                {
                    "helvetica" or "arial" or "sans-serif"=>"Helvetica",
                    "courier" or "courier new" or "monospace"=>"Courier",
                    "times" or "times-roman" or "times new roman" or "serif"=>"Times",
                    _=>family
                };
                var suffix=(style.Bold?"Bold":"")+(style.Italic?(baseName=="Times"?"Italic":"Oblique"):"");
                string requested=baseName+(suffix.Length>0?"-"+suffix:baseName=="Times"?"-Roman":"");
                name="/"+requested;
                if (!faces.ContainsKey(name))
                {
                    object? matched=null;
                    foreach (var entry in faces.Values)
                        if (string.Equals(document.Dictionary(entry).GetValueOrDefault("/BaseFont") as string,name,StringComparison.OrdinalIgnoreCase))
                        {matched=entry;break;}
                    faces[name]=matched??new Dictionary<string,object> {["/Subtype"]="/Type1",["/BaseFont"]=name,["/Encoding"]="/WinAnsiEncoding"};
                }
            }
            var dict=document.Dictionary(faces[name]);
            _style=new(name,0,0,0,0,1,0);
            found=(name,new(document,dict,CurrentFont(),v=>ReadStream(v).Bytes));
            cache.Add(key,found);
            return found;
        }
        if ((long)text.Length*40>_streamBudget) throw new InvalidDataException("Rich text layout exceeds render budget.");
        var glyphs=new (PdfRichStyle Style,string Font,float Size,string Code,float Width)[text.Length];
        for (int i=0,run=0;i<text.Length;i++)
        {
            Spend(1);
            while (run+1<field.Runs.Count && field.Runs[run+1].Start<=i) run++;
            var style=field.Runs[run].Style;
            var face=Face(style);
            float size=(style.Size??(defaultSize>0?defaultSize:12))*(style.Baseline==0?1:.7f);
            if (text[i]=='\n') glyphs[i]=(style,face.Name,size,"",0);
            else
            {
                int length=char.IsSurrogatePair(text,i)?2:1;
                char token=face.Encoding.Encode(text.Substring(i,length),false)[0];
                glyphs[i]=(style,face.Name,size,face.Encoding.Bytes(token.ToString()),face.Encoding.Width(token)*size/1000);
                if (length==2) glyphs[++i]=(style,face.Name,size,"",0);
            }
        }
        _clipRule=false;
        StartSubpath([Point(lo.X+border,lo.Y+border),Point(hi.X-border,lo.Y+border),Point(hi.X-border,hi.Y-border),Point(lo.X+border,hi.Y-border)]);
        _clip=MakePendingClip();
        ClearPath();
        float top=hi.Y-margin-border;
        for (int start=0;start<glyphs.Length && top>lo.Y;)
        {
            int end=start,lastSpace=-1;
            float width=0;
            while (end<glyphs.Length && text[end]!='\n')
            {
                if (field.Multiline && end>start && width+glyphs[end].Width>available)
                {
                    if (lastSpace>=start) end=lastSpace;
                    break;
                }
                if (text[end]==' ') lastSpace=end;
                width+=glyphs[end++].Width;
            }
            width=0;
            float lineSize=end==start?(defaultSize>0?defaultSize:12):0;
            for (int i=start;i<end;i++) {width+=glyphs[i].Width;lineSize=Math.Max(lineSize,glyphs[i].Size);}
            int alignment=glyphs[start].Style.Alignment??field.Alignment;
            float x=alignment==1?(lo.X+hi.X-width)/2:alignment==2?hi.X-margin-width:lo.X+margin;
            float baseline=field.Multiline?top-lineSize:(lo.Y+hi.Y)/2-.375f*lineSize;
            for (int i=start;i<end;i++)
            {
                var g=glyphs[i];
                float y=baseline+g.Style.Baseline*g.Size*.45f;
                _style=new(g.Font,g.Size,0,0,0,1,0);
                _textMatrix=Matrix3x2.CreateTranslation(x,y);
                _color=g.Style.Color??defaultColor;
                if (g.Code.Length!=0) ShowText(g.Code);
                void Decorate(float offset)
                {
                    float bottom=y+offset,upper=bottom+g.Size*.06f;
                    StartSubpath([Point(x,bottom),Point(x+g.Width,bottom),Point(x+g.Width,upper),Point(x,upper)]);
                    Fill(false);ClearPath();
                }
                if (g.Style.Underline) Decorate(-g.Size*.13f);
                if (g.Style.Strike) Decorate(g.Size*.3f);
                x+=g.Width;
            }
            start=end;
            if (start<glyphs.Length && text[start] is ' ' or '\n') start++;
            top-=lineSize*1.1f;
        }
        _inText=false;
    }

    private void DrawSimpleAnnotation(Dictionary<string, object> annotation, Matrix3x2 pageTransform)
    {
        _components = (new(1), new(1));
        var subtype = document.Resolve(annotation["/Subtype"]);
        if (subtype is not ("/Square" or "/Circle" or "/Line" or "/Ink" or "/Polygon" or "/PolyLine" or "/Link" or "/Highlight" or "/Underline" or "/StrikeOut" or "/Squiggly"))
            throw new NotSupportedException("Visible annotation requires a normal appearance stream.");
        PdfDocument.Reject(annotation, "/BE");
        if (GroupFlag(annotation,"/Cap")) throw new NotSupportedException("Captioned line annotation.");
        var (lo, hi) = Box(annotation["/Rect"]);
        ClearPath();
        _transform = pageTransform;
        _clip = null;
        _softMask = null;
        _alpha = (255, 255, "/Normal");
        if (annotation.TryGetValue("/CA", out var opacity))
            _alpha.Fill = _alpha.Stroke = (int)MathF.Round(255 * Math.Clamp(document.Number(opacity), 0, 1));
        StartSubpath([Point(lo.X, lo.Y), Point(hi.X, lo.Y), Point(hi.X, hi.Y), Point(lo.X, hi.Y)]);
        _clipRule = false;
        _clip = MakePendingClip();
        ClearPath();

        int? Color(string key, int? fallback)
        {
            if (!annotation.TryGetValue(key, out var entry)) return fallback;
            var v = document.ArrayValue(entry);
            int Byte(int index) => (int)MathF.Round(255 * Math.Clamp(document.Number(v[index]), 0, 1));
            return v.Count switch
            {
                0 => null,
                1 => Byte(0) * 0x010101,
                3 => (Byte(0) << 16) | (Byte(1) << 8) | Byte(2),
                4 => DeviceCmyk.ToRgb(Byte(0), Byte(1), Byte(2), Byte(3)),
                _ => throw new InvalidDataException("Invalid annotation color.")
            };
        }
        int? line = Color("/C", 0), fill = Color("/IC", null);
        float radiusX=0,radiusY=0;
        bool underline=false;
        _stroke = new(line ?? 0, 1, 0, 0, 10);
        if (annotation.TryGetValue("/BS", out var style))
        {
            var bs = document.Dictionary(style);
            if (bs.TryGetValue("/W", out var width)) _stroke = _stroke with { Width = document.Number(width) };
            if (bs.TryGetValue("/S", out var borderStyle) && document.Resolve(borderStyle) is not "/S")
            {
                if (Equals(document.Resolve(borderStyle),"/U")) underline=true;
                else if (Equals(document.Resolve(borderStyle),"/D")) SetDash(bs.TryGetValue("/D",out var d)?document.ArrayValue(d):["3"],0);
                else throw new NotSupportedException("Unsupported annotation border style.");
            }
        }
        else if (annotation.TryGetValue("/Border", out var border))
        {
            var b = document.ArrayValue(border);
            if (b.Count is < 3 or > 4) throw new InvalidDataException("Invalid annotation border.");
            radiusX=document.Number(b[0]); radiusY=document.Number(b[1]);
            if (radiusX<0 || radiusY<0) throw new InvalidDataException("Negative annotation corner radius.");
            _stroke = _stroke with { Width = document.Number(b[2]) };
            if (b.Count == 4) SetDash(document.ArrayValue(b[3]), 0);
        }
        if (_stroke.Width < 0) throw new InvalidDataException("Negative annotation border.");
        void Path(object entry, bool closed)
        {
            var coords = document.ArrayValue(entry);
            if (coords.Count < 4 || coords.Count % 2 != 0) throw new InvalidDataException("Invalid annotation vertices.");
            StartSubpath([Point(document.Number(coords[0]), document.Number(coords[1]))]);
            for (int i = 2; i < coords.Count; i += 2) LineTo(Point(document.Number(coords[i]), document.Number(coords[i + 1])));
            if (closed) LineTo(Current[0]);
        }

        if (subtype is "/Highlight" or "/Underline" or "/StrikeOut" or "/Squiggly")
        {
            var coords = document.ArrayValue(annotation["/QuadPoints"]);
            if (coords.Count % 8 != 0) throw new InvalidDataException("Invalid markup quadrilaterals.");
            if (line == null) return;
            _color = line.Value;
            if (Equals(subtype, "/Highlight")) _alpha.Blend = "/Multiply";
            Vector2 Vertex(int n) => new(document.Number(coords[n]), document.Number(coords[n+1]));
            Vector2 Map(Vector2 p) => Vector2.Transform(p, _transform);
            for (int i=0; i<coords.Count; i+=8)
            {
                Vector2 a=Vertex(i), b=Vertex(i+2), c=Vertex(i+4), d=Vertex(i+6);
                Vector2 axis=b-a;
                // Accept both Acrobat's top-edge-first Z order and PDF's counterclockwise order.
                if (axis.X*(c.Y-a.Y)-axis.Y*(c.X-a.X)>0) (a,b,c,d)=(d,c,a,b);
                float length=Vector2.Distance(c,d), height=Vector2.Distance(a,c);
                if (length==0 || height==0) continue;
                Vector2 direction=(d-c)/length;
                if (Equals(subtype,"/Highlight"))
                {
                    var cap=direction*(height*.25f);
                    StartSubpath([Map(a),Map(b)]);
                    Curve(Current[^1],Map(b+cap),Map(d+cap),Map(d),0);
                    LineTo(Map(c));
                    Curve(Current[^1],Map(c-cap),Map(a-cap),Map(a),0);
                    Fill(false);
                }
                else if (Equals(subtype,"/Squiggly"))
                {
                    float step=height/8;
                    if (step<=0 || length/step>100000) throw new InvalidDataException("Markup wave exceeds path limit.");
                    int segments=(int)MathF.Ceiling(length/step);
                    Vector2 up=(a-c)*.15f;
                    StartSubpath([Map(c+up)]);
                    for (int j=1; j<=segments; j++)
                    {
                        float position=Math.Min(j*step,length);
                        float phase=(position-(j-1)*step)/step;
                        LineTo(Map(c+direction*position+up*((j&1)==0?phase:1-phase)));
                    }
                    Stroke();
                }
                else
                {
                    bool middle=Equals(subtype,"/StrikeOut");
                    StartSubpath([Map(middle?(a+c)/2:c), Map(middle?(b+d)/2:d)]);
                    Stroke();
                }
                ClearPath();
            }
            return;
        }
        if (subtype is "/Square" or "/Circle" or "/Link")
        {
            if (subtype is "/Square" or "/Circle" && annotation.TryGetValue("/RD",out var differences))
            {
                var inset=document.ArrayValue(differences);
                if (inset.Count!=4) throw new InvalidDataException("Invalid annotation rectangle differences.");
                var lowerInset=new Vector2(document.Number(inset[0]),document.Number(inset[3]));
                var upperInset=new Vector2(document.Number(inset[2]),document.Number(inset[1]));
                if (lowerInset.X<0 || lowerInset.Y<0 || upperInset.X<0 || upperInset.Y<0)
                    throw new InvalidDataException("Negative annotation rectangle differences.");
                lo+=lowerInset;
                hi-=upperInset;
            }
            lo += new Vector2(_stroke.Width / 2);
            hi -= new Vector2(_stroke.Width / 2);
            if (hi.X <= lo.X || hi.Y <= lo.Y) return;
            if (subtype is "/Circle")
            {
                var center = (lo + hi) / 2;
                var radius = (hi - lo) / 2;
                Vector2 At(float x, float y) => Point(center.X + x * radius.X, center.Y + y * radius.Y);
                const float k = .55228475f;
                StartSubpath([At(1, 0)]);
                Curve(Current[^1], At(1, k), At(k, 1), At(0, 1), 0);
                Curve(Current[^1], At(-k, 1), At(-1, k), At(-1, 0), 0);
                Curve(Current[^1], At(-1, -k), At(-k, -1), At(0, -1), 0);
                Curve(Current[^1], At(k, -1), At(1, -k), At(1, 0), 0);
            }
            else if (underline) StartSubpath([Point(lo.X,lo.Y),Point(hi.X,lo.Y)]);
            else if (radiusX>0 && radiusY>0)
            {
                float rx=Math.Min(radiusX,(hi.X-lo.X)/2),ry=Math.Min(radiusY,(hi.Y-lo.Y)/2);
                const float k=.55228475f;
                StartSubpath([Point(lo.X+rx,lo.Y),Point(hi.X-rx,lo.Y)]);
                Curve(Current[^1],Point(hi.X-rx+k*rx,lo.Y),Point(hi.X,lo.Y+ry-k*ry),Point(hi.X,lo.Y+ry),0);
                LineTo(Point(hi.X,hi.Y-ry));
                Curve(Current[^1],Point(hi.X,hi.Y-ry+k*ry),Point(hi.X-rx+k*rx,hi.Y),Point(hi.X-rx,hi.Y),0);
                LineTo(Point(lo.X+rx,hi.Y));
                Curve(Current[^1],Point(lo.X+rx-k*rx,hi.Y),Point(lo.X,hi.Y-ry+k*ry),Point(lo.X,hi.Y-ry),0);
                LineTo(Point(lo.X,lo.Y+ry));
                Curve(Current[^1],Point(lo.X,lo.Y+ry-k*ry),Point(lo.X+rx-k*rx,lo.Y),Current[0],0);
            }
            else StartSubpath([Point(lo.X, lo.Y), Point(hi.X, lo.Y), Point(hi.X, hi.Y), Point(lo.X, hi.Y), Point(lo.X, lo.Y)]);
        }
        else if (subtype is "/Ink")
        {
            foreach (var stroke in document.ArrayValue(annotation["/InkList"])) Path(stroke, false);
        }
        else if (Equals(subtype,"/Line") && (annotation.ContainsKey("/LL") || annotation.ContainsKey("/LLE")))
        {
            var coords=PdfShadingFunction.Numbers(document,annotation["/L"],4);
            Vector2 a=new((float)coords[0],(float)coords[1]),b=new((float)coords[2],(float)coords[3]);
            if (a==b) return;
            var direction=Vector2.Normalize(b-a);
            var normal=new Vector2(-direction.Y,direction.X);
            float leader=annotation.TryGetValue("/LL",out var ll)?document.Number(ll):0;
            float extension=annotation.TryGetValue("/LLE",out var lle)?document.Number(lle):0;
            float offset=annotation.TryGetValue("/LLO",out var llo)?document.Number(llo):0;
            if (extension<0 || offset<0) throw new InvalidDataException("Invalid annotation leader length.");
            normal*=Math.Sign(leader);
            float length=Math.Abs(leader);
            Vector2 Map(Vector2 pt)=>Vector2.Transform(pt,_transform);
            StartSubpath([Map(a+normal*(length+offset)),Map(b+normal*(length+offset))]);
            foreach (var pt in new[]{a,b}) StartSubpath([Map(pt+normal*offset),Map(pt+normal*(length+extension+offset))]);
        }
        else Path(annotation[subtype is "/Line" ? "/L" : "/Vertices"], subtype is "/Polygon");
        if (fill.HasValue && subtype is ("/Circle" or "/Square" or "/Polygon")) { _color = fill.Value; Fill(false); }
        if (line.HasValue && _stroke.Width > 0) Stroke();
        ClearPath();
        if (annotation.TryGetValue("/LE",out var endings) && subtype is "/Line" or "/PolyLine")
        {
            var pair=document.ArrayValue(endings);
            var points=document.ArrayValue(annotation[subtype is "/Line"?"/L":"/Vertices"]);
            if (pair.Count!=2 || points.Count<4) throw new InvalidDataException("Invalid annotation line endings.");
            Vector2 At(int i)=>new(document.Number(points[i]),document.Number(points[i+1]));
            Vector2 a=At(0),b=At(points.Count-2),an=At(2),bn=At(points.Count-4);
            if (subtype is "/Line" && annotation.TryGetValue("/LL",out var ll) && a!=b)
            {
                var d=Vector2.Normalize(b-a);
                float length=document.Number(ll);
                float offset=annotation.TryGetValue("/LLO",out var llo)?document.Number(llo):0;
                var shift=new Vector2(-d.Y,d.X)*(length+Math.Sign(length)*offset);
                a+=shift;b+=shift;an+=shift;bn+=shift;
            }
            DrawLineEnding((string)document.Resolve(pair[0]),a,an,line,fill);
            DrawLineEnding((string)document.Resolve(pair[1]),b,bn,line,fill);
        }
    }

    private void DrawLineEnding(string kind,Vector2 end,Vector2 inside,int? stroke,int? fill)
    {
        if (kind=="/None" || end==inside) return;
        Vector2 direction=Vector2.Normalize(inside-end);
        if (kind is "/ROpenArrow" or "/RClosedArrow") direction=-direction;
        var normal=new Vector2(-direction.Y,direction.X);
        float scale=Math.Max(1,_stroke.Width)*3;
        if (kind is "/Circle" or "/Square" or "/Diamond") end+=direction*scale;
        Vector2 P(float x,float y)=>Vector2.Transform(end+scale*(direction*x+normal*y),_transform);
        bool closed=true;
        switch (kind)
        {
            case "/OpenArrow": case "/ROpenArrow": closed=false;goto case "/ClosedArrow";
            case "/ClosedArrow": case "/RClosedArrow":
                StartSubpath([P(2,-1.1547f),P(0,0),P(2,1.1547f)]);break;
            case "/Square": StartSubpath([P(-1,-1),P(1,-1),P(1,1),P(-1,1)]);break;
            case "/Diamond": StartSubpath([P(-1,0),P(0,-1),P(1,0),P(0,1)]);break;
            case "/Circle":
                const float k=.55228475f;
                StartSubpath([P(1,0)]);
                Curve(Current[^1],P(1,k),P(k,1),P(0,1),0);
                Curve(Current[^1],P(-k,1),P(-1,k),P(-1,0),0);
                Curve(Current[^1],P(-1,-k),P(-k,-1),P(0,-1),0);
                Curve(Current[^1],P(k,-1),P(1,-k),P(1,0),0);break;
            case "/Butt": closed=false;StartSubpath([P(0,-1),P(0,1)]);break;
            case "/Slash": closed=false;StartSubpath([P(-.55f,-1),P(.55f,1)]);break;
            default: throw new InvalidDataException("Invalid line ending style.");
        }
        if (closed)
        {
            LineTo(Current[0]);
            if (fill is int color) {_color=color;Fill(false);}
        }
        if (stroke.HasValue && _stroke.Width>0)
        {
            var saved=_stroke;
            _stroke=_stroke with {Color=stroke.Value,Dash=null};
            Stroke();
            _stroke=saved;
        }
        ClearPath();
    }

    private Matrix3x2 FormMatrix(Dictionary<string, object> header)
    {
        if (!header.TryGetValue("/Matrix", out var matrix)) return Matrix3x2.Identity;
        var m = document.ArrayValue(matrix);
        if (m.Count != 6) throw new InvalidDataException("Invalid form matrix.");
        return new Matrix3x2(document.Number(m[0]), document.Number(m[1]), document.Number(m[2]),
            document.Number(m[3]), document.Number(m[4]), document.Number(m[5]));
    }

    private bool GroupGray(Dictionary<string, object> settings, bool inherited)
    {
        if (!Equals(settings.GetValueOrDefault("/S"), "/Transparency"))
            throw new NotSupportedException("Unsupported group type.");
        if (!settings.TryGetValue("/CS", out var entry)) return inherited;
        object space = ResolveColorSpace(entry);
        if (Equals(space, "/DeviceGray")) return true;
        if (Equals(space, "/DeviceRGB")) return false;
        if (Equals(space, "/DeviceCMYK") && document.PreviewSubstitutions != null)
        {
            UsesRgbGroupApproximation = true;
            return false;
        }
        if (space is List<object> { Count: 2 } icc && Equals(icc[0], "/ICCBased") &&
            PdfSampledImage.ChannelCount(document, space) == 3)
        {
            if (ColorProfile(icc[1], 3).IsSrgb) return false;
            if (document.PreviewSubstitutions != null)
            {
                UsesRgbGroupApproximation = true;
                return false;
            }
        }
        throw new NotSupportedException("Unsupported transparency group blending space.");
    }

    private PdfRgbProfile ColorProfile(object reference, int channels)
    {
        if (_profiles.TryGetValue(reference, out var profile)) return profile;
        if (_profiles.Count >= 256) throw new InvalidDataException("Page ICC profile limit exceeded.");
        profile = PdfRgbProfile.Load(document, reference, channels, v => ReadStream(v).Bytes);
        _profiles.Add(reference, profile);
        return profile;
    }

    private bool GroupFlag(Dictionary<string,object> settings, string key) =>
        settings.TryGetValue(key, out var entry) && document.Resolve(entry) switch
        {
            "true" => true, "false" => false, _ => throw new InvalidDataException("Invalid transparency group flag.")
        };

    private void DrawForm(Dictionary<string, object> header, byte[] contents, bool glyph = false)
    {
        if (header.TryGetValue("/OC",out var layer) && !LayerVisible(layer)) return;
        // A reference XObject carries its printable proxy in this form stream (ISO 32000-1, 8.10.4).
        bool isolated = false, knockout = false, gray = _grayBlend;
        if (header.TryGetValue("/Group", out var group))
        {
            var settings = document.Dictionary(group);
            isolated = GroupFlag(settings, "/I");
            knockout = GroupFlag(settings, "/K");
            gray = GroupGray(settings, gray);
        }
        if (++_formDepth > 32) throw new InvalidDataException("Form nesting limit exceeded.");
        if (_inText || _paths.Count > 0 || _clipRule != null) throw new NotSupportedException("Form inside an unfinished drawing operation.");
        var saved = (_transform, _color, _stroke, _style, _resources, _clip, _softMask, _stateFloor, _alpha, _components, _flatnessSquared);
        _stateFloor = _states.Count;
        if (header.TryGetValue("/Resources", out var resources)) _resources = document.Dictionary(resources);
        var defaultMatrix = _defaultMatrix;
        _defaultMatrix = _transform = FormMatrix(header) * _transform;
        if (!glyph)
        {
            var (min, max) = Box(header["/BBox"]);
            StartSubpath([Point(min.X, min.Y), Point(max.X, min.Y), Point(max.X, max.Y), Point(min.X, max.Y)]);
            _clipRule = false;
            _clip = MakePendingClip();
            ClearPath();
        }
        if (group != null) DrawTransparencyGroup(contents, isolated, knockout, gray);
        else
        {
            var reader=new PdfReader(contents,document.Budget);
            if (glyph)
            {
                // A Type 3 CharProc begins with its width and optional glyph bounds.
                int count=0;
                for (string token=reader.Token();;token=reader.Token())
                {
                    if (count == 0 && token.Length == 0) break; // An empty CharProc paints no marks.
                    if (token=="d0" && count==2 || token=="d1" && count==6) break;
                    if (++count>6) throw new InvalidDataException("Invalid Type 3 glyph metrics.");
                    PdfDocument.ParseNumber(token);
                }
            }
            Execute(reader);
        }
        if (_inText || _states.Count != _stateFloor || _clipRule != null) throw new InvalidDataException("Unbalanced form graphics state.");
        ClearPath();
        (_transform, _color, _stroke, _style, _resources, _clip, _softMask, _stateFloor, _alpha, _components, _flatnessSquared) = saved;
        _defaultMatrix = defaultMatrix;
        _formDepth--;
    }

    private void DrawTransparencyGroup(byte[] contents, bool isolated, bool knockout, bool gray)
    {
        var backdrop = _image;
        var backdropOpacity = _groupOpacity;
        var parentContribution = _groupContribution;
        var groupState = (_alpha, _softMask, _grayBlend);
        var parentShape = _groupShape;
        var parentState = (_knockout, _initialBackdrop, _initialOpacity, _initialAlpha);
        var baseImage = isolated ? null : _knockout ? _initialBackdrop : backdrop;
        var baseOpacity = isolated ? null : _knockout ? _initialOpacity : backdropOpacity;
        int baseAlpha = isolated ? 0 : _knockout ? _initialAlpha : 255;
        bool needShape = _knockout || parentShape != null;
        // Knockout groups retain the original coordinate system for their initial backdrop.
        var savedClip = _clip;
        var savedTransform = _transform;
        var savedDefault = _defaultMatrix;
        bool crop = !knockout && !_knockout && _clip != null;
        int left = crop ? _clip!.Left : 0, top = crop ? _clip!.Top : 0;
        int width = crop ? _clip!.Right - left : backdrop.Width;
        int height = crop ? _clip!.Bottom - top : backdrop.Height;
        if (width <= 0 || height <= 0) return;
        int pixels = checked(width * height);
        if (crop)
        {
            _clip = savedClip!.LocalMask(backdrop.Width);
            _transform *= Matrix3x2.CreateTranslation(-left, -top);
            _defaultMatrix *= Matrix3x2.CreateTranslation(-left, -top);
        }
        // Count every concurrent offscreen surface against the page stream allocation ceiling.
        bool independentAlpha = !isolated && (baseOpacity != null || baseAlpha != 255);
        long bytes = (4L + (needShape ? 1 : 0) + (independentAlpha ? 1 : 0)) * pixels;
        if (_streamBudget < bytes) throw new InvalidDataException("Transparency group exceeds render budget.");
        _streamBudget -= bytes;
        Spend(pixels);
        var surface = new RasterImage(width, height, whiteBackground: baseImage == null);
        var opacity = new byte[pixels];
        var shape = needShape ? new byte[pixels] : null;
        _groupShape = shape;
        (_knockout, _initialBackdrop, _initialOpacity, _initialAlpha) = (knockout, baseImage, baseOpacity, baseAlpha);
        _image = surface;
        if (isolated)
        {
            _groupOpacity = opacity;
            _groupContribution = null;
        }
        else
        {
            _groupOpacity = independentAlpha ? new byte[pixels] : null;
            for (int y = 0; y < height; y++)
            {
                cancellation.ThrowIfCancellationRequested();
                int offset = (top + y) * backdrop.Width + left;
                if (baseImage != null) baseImage.Buffer.AsSpan(offset * 3, width * 3).CopyTo(surface.Buffer.AsSpan(y * width * 3));
                if (baseOpacity != null) baseOpacity.AsSpan(offset, width).CopyTo(_groupOpacity.AsSpan(y * width));
            }
            _groupContribution = opacity;
        }
        _softMask = null;
        _alpha = (255, 255, "/Normal");
        _grayBlend = gray;
        if (gray && !isolated)
            for (int i=0;i<surface.Buffer.Length;i+=3)
                surface.Buffer[i]=surface.Buffer[i+1]=surface.Buffer[i+2]=(byte)Luma(surface.Buffer[i],surface.Buffer[i+1],surface.Buffer[i+2]);
        Execute(new PdfReader(contents, document.Budget));
        _clip = savedClip;
        _transform = savedTransform;
        _defaultMatrix = savedDefault;
        _groupShape = parentShape;
        (_knockout, _initialBackdrop, _initialOpacity, _initialAlpha) = parentState;
        _image = backdrop;
        _groupOpacity = backdropOpacity;
        _groupContribution = parentContribution;
        (_alpha, _softMask, _grayBlend) = groupState;
        for (int y = 0; y < surface.Height; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            for (int x = 0; x < surface.Width; x++)
            {
                int pixel = y * surface.Width + x;
                if (opacity[pixel] == 0)
                {
                    if (shape?[pixel] == 1) Pixel(x + left, y + top, 0, 0);
                    continue;
                }
                int i = 3 * pixel;
                int color = (surface.Buffer[i] << 16) | (surface.Buffer[i + 1] << 8) | surface.Buffer[i + 2];
                if (!isolated && opacity[pixel] != 255)
                {
                    // Remove the initial backdrop contribution before applying the group alpha.
                    int alpha = opacity[pixel];
                    int parentPixel = (y + top) * backdrop.Width + x + left;
                    int weight = (baseOpacity?[parentPixel] ?? baseAlpha) * (255 - alpha);
                    int divisor = 255 * alpha;
                    color = 0;
                    for (int channel = 0; channel < 3; channel++)
                    {
                        int composite = surface.Buffer[i + channel];
                        int background = baseImage == null ? 255 : gray
                            ? Luma(baseImage.Buffer[3*parentPixel],baseImage.Buffer[3*parentPixel+1],baseImage.Buffer[3*parentPixel+2]) : baseImage.Buffer[3*parentPixel+channel];
                        int numerator = composite * divisor + (composite - background) * weight;
                        color = (color << 8) | Math.Clamp((numerator + divisor / 2) / divisor, 0, 255);
                    }
                }
                Pixel(x + left, y + top, color, opacity[pixel]);
            }
        }
        _streamBudget += bytes;
    }

    private void PaintPattern(object reference)
    {
        var header = document.Dictionary(reference);
        var matrix = FormMatrix(header) * _defaultMatrix;
        var transform = _transform;
        if (document.Number(header["/PatternType"]) == 2)
        {
            var patternState = (_softMask, _alpha, _stroke, _flatnessSquared);
            _transform = matrix;
            if (header.TryGetValue("/ExtGState", out var state)) SetGraphicsState(document.Dictionary(state));
            ShadeObject(header["/Shading"]);
            (_softMask, _alpha, _stroke, _flatnessSquared) = patternState;
            _transform = transform;
            return;
        }
        if (document.Number(header["/PatternType"]) != 1) throw new NotSupportedException("Unsupported pattern type.");
        int paint = checked((int)document.Number(header["/PaintType"]));
        if (paint != (_components.Fill.Channels == 0 ? 1 : 2)) throw new InvalidDataException("Pattern paint type and color space differ.");
        if (!Matrix3x2.Invert(matrix, out var inverse)) return;
        float dx = Math.Abs(document.Number(header["/XStep"])), dy = Math.Abs(document.Number(header["/YStep"]));
        if (dx == 0 || dy == 0) throw new InvalidDataException("Invalid tiling pattern steps.");
        var (lo, hi) = Box(header["/BBox"]);
        int left = _clip?.Left ?? 0, top = _clip?.Top ?? 0, right = _clip?.Right ?? _image.Width, bottom = _clip?.Bottom ?? _image.Height;
        Vector2[] corners = [new(left, top), new(right, top), new(left, bottom), new(right, bottom)];
        var points = corners.Select(p => Vector2.Transform(p, inverse)).ToArray();
        int x0 = checked((int)Math.Floor((points.Min(p => p.X) - hi.X) / dx)), x1 = checked((int)Math.Ceiling((points.Max(p => p.X) - lo.X) / dx));
        int y0 = checked((int)Math.Floor((points.Min(p => p.Y) - hi.Y) / dy)), y1 = checked((int)Math.Ceiling((points.Max(p => p.Y) - lo.Y) / dy));
        long tiles = checked(((long)x1 - x0) * ((long)y1 - y0));
        if (tiles > 100000) throw new InvalidDataException("Tiling pattern exceeds render budget.");
        var cell = new Dictionary<string, object>(header);
        cell.Remove("/Matrix");
        var contents = ReadStream(reference).Bytes;
        var paths = _paths.ToArray();
        var saved = (_components, _stroke, _inText, _clipRule, _pathPoints, _textMatrix, _lineMatrix);
        _components = (new(3), new(3));
        _stroke = _stroke with { Color = _color };
        _inText = false;
        _clipRule = null;
        ResetPath();
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                Spend(100);
                _transform = Matrix3x2.CreateTranslation(x * dx, y * dy) * matrix;
                DrawForm(cell, contents);
            }
        _transform = transform;
        (_components, _stroke, _inText, _clipRule, _pathPoints, _textMatrix, _lineMatrix) = saved;
        _paths.AddRange(paths);
    }

    private PdfPaintSpace PaintSpace(string name) => PaintSpace(ResolveColorSpace(name), true);

    private PdfPaintSpace PaintSpace(object value, bool allowPattern)
    {
        if (value is List<object> {Count:4} indexed && Equals(indexed[0],"/Indexed"))
            return new(1,Palette:PdfSampledImage.Palette(document,indexed,v=>ReadStream(v).Bytes));
        if (value is List<object> {Count:2} cie && cie[0] is "/Lab" or "/CalGray" or "/CalRGB")
        {
            var calibrated=new PdfCalibratedColor(document,cie);
            return new(calibrated.Channels,Calibrated:calibrated);
        }
        if (value is List<object> tint && tint.Count>=4 && tint[0] is "/Separation" or "/DeviceN")
        {
            var ink=new PdfTintSpace(document,tint,v=>ReadStream(v).Bytes);
            return new(ink.Channels,Tint:ink);
        }
        if (allowPattern && (Equals(value, "/Pattern") || value is List<object> { Count: 1 } colored && Equals(colored[0], "/Pattern")))
            return new(0, IsPattern: true);
        if (allowPattern && value is List<object> { Count: 2 } patternSpace && Equals(patternSpace[0], "/Pattern"))
            return PaintSpace(ResolveColorSpace(patternSpace[1]), false) with { IsPattern = true };
        if (value is List<object> { Count: 2 } list && Equals(list[0], "/ICCBased"))
        {
            int channels = PdfSampledImage.ChannelCount(document, list);
            return new(channels, ColorProfile(list[1], channels));
        }
        return value switch
        {
            "/DeviceGray" => new(1),
            "/DeviceRGB" => new(3),
            "/DeviceCMYK" => new(4),
            _ => throw new NotSupportedException("Unsupported painting color space.")
        };
    }

    private PdfPaintSpace DeviceSpace(string name,int channels) =>
        _resources.ContainsKey("/ColorSpace")?PaintSpace(name):new(channels);

    private object ResolveColorSpace(object value)
    {
        object space=document.Resolve(value);
        if (space is not string name || !_resources.TryGetValue("/ColorSpace",out var entry)) return space;
        var spaces=document.Dictionary(entry);
        if (name is not ("/DeviceGray" or "/DeviceRGB" or "/DeviceCMYK" or "/Pattern") &&
            spaces.TryGetValue(name,out var named))
        {
            space=document.Resolve(named);
            if (space is not string device) return space;
            name=device;
        }
        string? key=name switch {"/DeviceRGB"=>"/DefaultRGB","/DeviceGray"=>"/DefaultGray","/DeviceCMYK"=>"/DefaultCMYK",_=>null};
        return key!=null && spaces.TryGetValue(key,out var replacement)?document.Resolve(replacement):space;
    }

    private void InlineImage(PdfReader reader)
    {
        var header = new Dictionary<string, object> { ["/Subtype"] = "/Image" };
        for (string key = reader.Token(); key != "ID"; key = reader.Token())
        {
            if (!key.StartsWith('/') || header.Count > 32) throw new InvalidDataException("Invalid inline image dictionary.");
            object value = reader.Value();
            key = key switch
            {
                "/W" => "/Width",
                "/H" => "/Height",
                "/BPC" => "/BitsPerComponent",
                "/CS" => "/ColorSpace",
                "/D" => "/Decode",
                "/IM" => "/ImageMask",
                "/I" => "/Interpolate",
                "/F" => "/Filter",
                "/DP" => "/DecodeParms",
                _ => key
            };
            if (key == "/ColorSpace")
                value = ResolveColorSpace(value switch { "/G" => "/DeviceGray", "/RGB" => "/DeviceRGB", "/CMYK" => "/DeviceCMYK", _ => value });
            if (key == "/Filter")
                value = value is List<object> chain ? chain.Select(ExpandFilter).ToList() : ExpandFilter(value);
            header.Add(key, value);
        }
        int Number(string key) => int.Parse((string)header[key], CultureInfo.InvariantCulture);
        int? length;
        string? outerFilter = null;
        if (header.TryGetValue("/Length", out var explicitLength)) length = int.Parse((string)explicitLength, CultureInfo.InvariantCulture);
        else if (header.TryGetValue("/Filter", out var filter))
        {
            length = null;
            outerFilter = (string)(filter is List<object> chain && chain.Count > 0 ? chain[0] : filter);
        }
        else
        {
            bool stencil = Equals(header.GetValueOrDefault("/ImageMask"), "true");
            int channels = stencil ? 1 : PdfSampledImage.ChannelCount(document, header["/ColorSpace"]);
            int bits = stencil ? 1 : Number("/BitsPerComponent");
            int width = Number("/Width"), height = Number("/Height");
            if (width < 1 || height < 1 || bits is not (1 or 2 or 4 or 8 or 16)) throw new InvalidDataException("Invalid inline image shape.");
            length = checked((int)((((long)width * channels * bits + 7) / 8) * height));
        }
        var raw = reader.InlineSamples(document, header, length, outerFilter, _streamBudget, out var decodedFirst);
        if (!_visible)
        {
            if (decodedFirst != null) _streamBudget -= decodedFirst.Length;
            return;
        }
        var decoded = PdfStreamFilters.Decode(document, header, raw, cancellation, ref _streamBudget, decodedFirst);
        DrawImage(header, decoded);
    }

    private static object ExpandFilter(object value) => value switch
    {
        "/Fl" => "/FlateDecode",
        "/AHx" => "/ASCIIHexDecode",
        "/A85" => "/ASCII85Decode",
        "/RL" => "/RunLengthDecode",
        "/DCT" => "/DCTDecode",
        "/LZW" => "/LZWDecode",
        "/CCF" => "/CCITTFaxDecode",
        _ => value
    };

    private void DrawObject(string name)
    {
        var objects = document.Dictionary(_resources["/XObject"]);
        if (!_visible) return;
        var reference=objects[name];
        var metadata = document.Dictionary(reference);
        if (metadata.TryGetValue("/OC",out var layer) && !LayerVisible(layer)) return;
        bool reduce = false;
        if (Equals(metadata.GetValueOrDefault("/Filter"), "/DCTDecode") && Equals(metadata.GetValueOrDefault("/Subtype"), "/Image") &&
            !metadata.ContainsKey("/SMask") && !metadata.ContainsKey("/Mask"))
        {
            double w = document.Number(metadata["/Width"]), h = document.Number(metadata["/Height"]);
            reduce = w * h >= 2_000_000 && w >= 16 * new Vector2(_transform.M11, _transform.M12).Length() &&
                h >= 16 * new Vector2(_transform.M21, _transform.M22).Length();
            if (reduce) Spend(checked((long)(w * h / 64)));
        }
        var (header, samples) = document.ReadStream(reference, cancellation, ref _streamBudget, ResolveColorSpace, reduce);
        if (Equals(header["/Subtype"], "/Form")) { DrawForm(header, samples); return; }
        if (!Equals(header["/Subtype"], "/Image")) throw new NotSupportedException("Unsupported XObject subtype.");
        DrawImage(header, samples);
    }

    private void DrawImage(Dictionary<string, object> header, byte[] samples)
    {
        var image = new PdfSampledImage(document, header, samples, v => ReadStream(v).Bytes);
        PdfSampledImage? mask = null;
        bool soft = header.TryGetValue("/SMask", out var maskRef) && !Equals(maskRef, "/None");
        if (soft || header.TryGetValue("/Mask", out maskRef) && document.Resolve(maskRef) is not List<object>)
        {
            var (maskHeader, maskBytes) = ReadStream(maskRef!);
            PdfDocument.Reject(maskHeader, "/SMask", "/Mask");
            mask = new PdfSampledImage(document, maskHeader, maskBytes, v => ReadStream(v).Bytes);
            if (!Equals(maskHeader["/Subtype"], "/Image") || mask.Channels != 1 || mask.Stencil == soft)
                throw new InvalidDataException("Invalid PDF image mask.");
            if (soft && maskHeader.TryGetValue("/Matte",out var matte))
                image.SetMatte(PdfShadingFunction.Numbers(document,matte,image.Channels),mask);
        }
        if (!Matrix3x2.Invert(_transform, out var inverse)) return;
        var origin = Point(0, 0);
        var across = Point(1, 0);
        var down = Point(0, 1);
        var opposite = Point(1, 1);
        // TeX and printer drivers use a stretched one-pixel stencil for table borders.
        if (image.Width == 1 && image.Height == 1 && mask == null && _transform.M12 == 0 && _transform.M21 == 0 &&
            (Math.Abs(_transform.M11) < 1 || Math.Abs(_transform.M22) < 1))
        {
            int solid = image.Color(.5f, .5f, out int coverage);
            if (coverage == 0 || FillThinRectangle(Vector2.Min(origin, opposite), Vector2.Max(origin, opposite),
                    image.Stencil ? _color : solid, coverage)) return;
        }
        var lo = Vector2.Min(Vector2.Min(origin, opposite), Vector2.Min(across, down));
        var hi = Vector2.Max(Vector2.Max(origin, opposite), Vector2.Max(across, down));
        int left = Boundary(lo.X, _image.Width), right = Boundary(hi.X, _image.Width);
        int top = Boundary(lo.Y, _image.Height), bottom = Boundary(hi.Y, _image.Height);
        if (_clip != null)
        {
            left = Math.Max(left, _clip.Left);
            right = Math.Min(right, _clip.Right);
            top = Math.Max(top, _clip.Top);
            bottom = Math.Min(bottom, _clip.Bottom);
        }
        if (left >= right || top >= bottom) return;
        Spend((long)(right - left) * (bottom - top));
        if (mask == null && _transform.M12 == 0 && _transform.M21 == 0 &&
            left == 0 && top == 0 && right == _image.Width && bottom == _image.Height)
            image.ReduceForDisplay(Math.Abs(_transform.M11), Math.Abs(_transform.M22), _streamBudget, _budget, cancellation, Spend);
        if (image.CanCopyOpaqueRows && mask == null && _softMask == null && _clip?.Mask == null &&
            _alpha is (255, _, "/Normal") && !_grayBlend && _groupOpacity == null && _groupShape == null &&
            _groupContribution == null && _transform.M12 == 0 && _transform.M21 == 0 &&
            _transform.M11 > 0 && _transform.M22 < 0 && right - left <= 16384)
        {
            CopyOpaqueRows(image, inverse, left, top, right, bottom);
            return;
        }
        for (int y = top; y < bottom; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            for (int x = left; x < right; x++)
            {
                if (_clip != null && !_clip.Contains(x, y, _image.Width)) continue;
                var uv = Vector2.Transform(new(x + .5f, y + .5f), inverse);
                if (uv.X < 0 || uv.Y < 0 || uv.X >= 1 || uv.Y >= 1) continue;
                int color=image.Color(uv.X,uv.Y,out int opacity,soft);
                if (opacity==0 && image.HasShapeMask && !soft) continue;
                if (mask!=null)
                {
                    int level=mask.Color(uv.X,uv.Y,out int maskCoverage);
                    opacity=(opacity*(soft?(level&255):maskCoverage)+127)/255;
                    if (!soft && maskCoverage==0) continue;
                }
                Pixel(x, y, image.Stencil ? _color : color, opacity);
            }
        }
    }

    private void CopyOpaqueRows(PdfSampledImage image, Matrix3x2 inverse, int left, int top, int right, int bottom)
    {
        // For an axis-aligned image the source column is independent of the destination row.
        // Use the same pixel centers and rounding as the general sampler.
        int columnCount = right - left;
        Span<int> columns = (uint)columnCount <= 256 ? stackalloc int[columnCount] : new int[columnCount];
        for (int x = left; x < right; x++)
        {
            float u = Vector2.Transform(new(x + .5f, top + .5f), inverse).X;
            columns[x - left] = u >= 0 && u < 1 ? Math.Min((int)(u * image.Width), image.Width - 1) : -1;
        }
        int first = 0, end = columns.Length;
        while (first < end && columns[first] < 0) first++;
        while (end > first && columns[end - 1] < 0) end--;
        if (first == end) return;

        bool contiguous = true;
        for (int x = first + 1; x < end; x++)
            if (columns[x] != columns[first] + x - first) { contiguous = false; break; }
        var rgb = image.PackedRgb;
        int previousRow = -1, previousTarget = 0;
        int rowBytes = (end - first) * 3;
        for (int y = top; y < bottom; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            float v = Vector2.Transform(new(left + .5f, y + .5f), inverse).Y;
            if (!(v >= 0 && v < 1)) continue;
            int sourceRow = Math.Min((int)((1 - v) * image.Height), image.Height - 1);
            int target = (y * _image.Width + left + first) * 3;
            if (sourceRow == previousRow)
            {
                _image.Buffer.AsSpan(previousTarget, rowBytes).CopyTo(_image.Buffer.AsSpan(target));
                continue;
            }
            previousRow = sourceRow;
            previousTarget = target;
            if (rgb == null)
            {
                int lastSource = -1, color = 0;
                for (int x = first; x < end; x++, target += 3)
                {
                    int source = columns[x];
                    if (source != lastSource)
                    {
                        color = image.OpaqueTexel(source, sourceRow);
                        lastSource = source;
                    }
                    _image.Buffer[target] = (byte)(color >> 16);
                    _image.Buffer[target + 1] = (byte)(color >> 8);
                    _image.Buffer[target + 2] = (byte)color;
                }
                continue;
            }
            int rowOffset = sourceRow * image.Width * 3;
            if (contiguous)
            {
                rgb.AsSpan(rowOffset + columns[first] * 3, rowBytes).CopyTo(_image.Buffer.AsSpan(target));
                continue;
            }
            for (int x = first; x < end; x++, target += 3)
            {
                int source = rowOffset + columns[x] * 3;
                _image.Buffer[target] = rgb[source];
                _image.Buffer[target + 1] = rgb[source + 1];
                _image.Buffer[target + 2] = rgb[source + 2];
            }
        }
    }

}
