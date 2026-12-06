using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class XfaPackets
{
    internal XElement? Template { get; private set; }
    internal XElement? Data { get; private set; }
    internal bool Dynamic { get; private set; }
    internal bool HasSavedOverrides { get; private set; }

    internal static XfaPackets Read(PdfDocument document, object source, bool needsLayout, ref long remaining)
    {
        var packets = new XfaPackets();
        long allowance = Math.Min(remaining, 16 * 1024 * 1024);
        long start = allowance;
        try
        {
            if (document.Resolve(source) is List<object> array)
            {
                if (array.Count % 2 != 0 || array.Count > 256) throw new InvalidDataException("Invalid XFA packet array.");
                var streams = new Dictionary<string, object>(StringComparer.Ordinal);
                for (int i = 0; i < array.Count; i += 2)
                {
                    if (document.Resolve(array[i]) is not Memory<byte> literal || literal.Length > 256)
                        throw new InvalidDataException("Invalid XFA packet name.");
                    var nameReader = new PdfReader(literal.ToArray(), document.Budget);
                    string name = nameReader.ReadString(nameReader.Token());
                    if (name is ("template" or "datasets" or "config" or "form") && !streams.TryAdd(name, array[i + 1]))
                        throw new InvalidDataException("Duplicate XFA packet.");
                }
                foreach (string name in new[] { "config", "template", "datasets", "form" })
                {
                    if (name != "config" && !needsLayout && !packets.Dynamic) break;
                    if (!streams.TryGetValue(name, out var reference)) continue;
                    var packet = Load(document, reference, ref allowance);
                    if (packet.Name.LocalName != name) throw new InvalidDataException("XFA packet name mismatch.");
                    packets.Add(packet);
                }
            }
            else
            {
                var root = Load(document, source, ref allowance);
                if (root.Name == XName.Get("xdp", "http://ns.adobe.com/xdp/"))
                {
                    foreach (var config in root.Elements().Where(e => e.Name.LocalName == "config")) packets.Add(config);
                    if (needsLayout || packets.Dynamic)
                        foreach (var element in root.Elements().Where(e => e.Name.LocalName != "config")) packets.Add(element);
                }
                else if (needsLayout) packets.Add(root);
            }
            return packets;
        }
        catch (XmlException e) { throw new InvalidDataException("Invalid XFA XML.", e); }
        finally { remaining -= start - allowance; }
    }

    private void Add(XElement packet)
    {
        switch (packet.Name.LocalName)
        {
            case "template":
                if (Template != null) throw new InvalidDataException("Duplicate XFA template.");
                if (!packet.Name.NamespaceName.StartsWith("http://www.xfa.org/schema/xfa-template/", StringComparison.Ordinal))
                    throw new NotSupportedException("Unsupported XFA template namespace.");
                Template = packet;
                break;
            case "datasets":
                if (Data != null) throw new InvalidDataException("Duplicate XFA datasets.");
                Data = packet.Element(XName.Get("data", "http://www.xfa.org/schema/xfa-data/1.0/"))
                    ?? throw new InvalidDataException("Missing XFA data element.");
                break;
            case "config":
                Dynamic |= packet.Descendants().Any(e => e.Name.LocalName == "dynamicRender" && e.Value.Trim() == "required");
                break;
            case "form":
                HasSavedOverrides |= packet.HasElements;
                break;
        }
    }

    private static XElement Load(PdfDocument document, object reference, ref long allowance)
    {
        byte[] bytes = document.ReadStream(reference, document.Budget.Cancellation, ref allowance).Bytes;
        using var stream = new MemoryStream(bytes, false);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 16 * 1024 * 1024,
            IgnoreComments = true, IgnoreProcessingInstructions = true
        });
        XElement? root = null;
        var parents = new Stack<XElement>();
        while (reader.Read())
        {
            document.Budget.Value();
            if (reader.Depth > 64) throw new InvalidDataException("XFA XML nesting limit exceeded.");
            if (reader.NodeType == XmlNodeType.Element)
            {
                var element = new XElement(XName.Get(reader.LocalName, reader.NamespaceURI));
                while (reader.MoveToNextAttribute())
                {
                    document.Budget.Value();
                    if (reader.NamespaceURI != "http://www.w3.org/2000/xmlns/")
                        element.Add(new XAttribute(XName.Get(reader.LocalName, reader.NamespaceURI), reader.Value));
                }
                reader.MoveToElement();
                if (parents.TryPeek(out var parent)) parent.Add(element);
                else root = element;
                if (!reader.IsEmptyElement) parents.Push(element);
            }
            else if (reader.NodeType == XmlNodeType.EndElement) parents.Pop();
            else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace &&
                     parents.TryPeek(out var parent))
                parent.Add(new XText(reader.Value));
        }
        return root ?? throw new InvalidDataException("Empty XFA packet.");
    }
}
