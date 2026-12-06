using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class XfaBinding(XElement? record, PdfParseBudget budget)
{
    private readonly Dictionary<XElement, ILookup<string, XElement>> _children = new();

    private ILookup<string, XElement>? _globalValues;

    private IEnumerable<XElement> Children(XElement? parent, string name)
    {
        if (parent == null) return [];
        if (!_children.TryGetValue(parent, out var index))
        {
            index = parent.Elements().ToLookup(e => e.Name.LocalName, StringComparer.Ordinal);
            _children.Add(parent, index);
        }
        return index[name];
    }

    internal IEnumerable<XElement?> Instances(XElement node, XElement? scope, Dictionary<string, int> consumed)
    {
        string? name = (string?)node.Attribute("name");
        var bind = node.Element(node.Name.Namespace + "bind");
        string? match = (string?)bind?.Attribute("match");
        if (node.Name.LocalName == "draw") { yield return scope; yield break; }
        var occur = node.Element(node.Name.Namespace + "occur");
        int min = (int?)occur?.Attribute("min") ?? 1, max = (int?)occur?.Attribute("max") ?? 1;
        int initial = (int?)occur?.Attribute("initial") ?? min;
        if (min < 0 || max < -1 || max != -1 && (max < min || initial > max) || initial < min)
            throw new InvalidDataException("Invalid XFA occurrence range.");
        IEnumerable<XElement> matches = [];
        string? cursor = null;
        if (match == "dataRef")
        {
            string path = (string?)bind?.Attribute("ref") ?? throw new InvalidDataException("Missing XFA binding path.");
            XElement? parent = scope;
            if (path == "$record") matches = record == null ? [] : [record];
            else
            {
                if (path.StartsWith("$record.", StringComparison.Ordinal)) { parent = record; path = path[8..]; }
                var steps = path.Split('.');
                for (int i = 0; i < steps.Length; i++)
                {
                    var step = steps[i];
                    if (step.EndsWith("[*]", StringComparison.Ordinal) && i == steps.Length - 1) step = step[..^3];
                    if (step.Length == 0 || !step.All(c => char.IsLetterOrDigit(c) || c is '_' or '-'))
                        throw new NotSupportedException($"Unsupported XFA binding expression '{path}'.");
                    matches = Children(parent, step);
                    if (i < steps.Length - 1) parent = matches.FirstOrDefault();
                }
            }
        }
        else if (match == "global" && name != null && record != null)
        {
            _globalValues ??= record.DescendantsAndSelf().Where(e => !e.HasElements).ToLookup(e => e.Name.LocalName, StringComparer.Ordinal);
            matches = _globalValues[name].Take(1);
        }
        else if (match is (null or "once") && name != null)
        {
            cursor = name;
            matches = Children(scope, name).Skip(consumed.GetValueOrDefault(name));
        }
        else if (match is not (null or "once" or "none" or "global"))
            throw new NotSupportedException($"Unsupported XFA binding mode '{match}'.");
        int count = 0;
        foreach (var item in matches)
        {
            if (max != -1 && count == max) break;
            budget.Value();
            count++;
            if (cursor != null) consumed[cursor] = consumed.GetValueOrDefault(cursor) + 1;
            yield return item;
        }
        int required = count == 0 && record == null ? initial : min;
        while (count++ < required)
        {
            budget.Value();
            yield return node.Name.LocalName == "subform" ? scope : null;
        }
    }
}
