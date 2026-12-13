using System;
using System.Collections.Generic;
using System.Numerics;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class PdfScanEdges
{
    private readonly List<(Vector2 A, Vector2 B, float Lower, float Upper)> _edges = [];
    private readonly List<int> _active = [];
    private int _next;

    internal void Reset(List<List<Vector2>> paths)
    {
        _next = 0;
        _edges.Clear();
        _active.Clear();
        foreach (var path in paths)
        {
            if (path.Count == 0) continue;
            var a = path[^1];
            foreach (var b in path)
            {
                if (a.Y != b.Y) _edges.Add((a, b, Math.Min(a.Y, b.Y), Math.Max(a.Y, b.Y)));
                a = b;
            }
        }
        _edges.Sort(static (x, y) => x.Lower.CompareTo(y.Lower));
    }

    internal void Intersections(float y, List<(float X, int Direction)> hits)
    {
        while (_next < _edges.Count && _edges[_next].Lower <= y)
        {
            if (_edges[_next].Upper > y) _active.Add(_next);
            _next++;
        }
        for (int i = _active.Count - 1; i >= 0; i--)
        {
            var edge = _edges[_active[i]];
            if (edge.Upper <= y)
            {
                _active[i] = _active[^1];
                _active.RemoveAt(_active.Count - 1);
                continue;
            }
            var (a, b, _, _) = edge;
            hits.Add((a.X + (y - a.Y) / (b.Y - a.Y) * (b.X - a.X), b.Y > a.Y ? 1 : -1));
        }
    }
}
