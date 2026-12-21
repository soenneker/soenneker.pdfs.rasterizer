using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class PdfOptionalContent
{
    private readonly Dictionary<PdfReference,bool> _groups=[];
    internal static PdfOptionalContent Unconfigured { get; } = new();
    private PdfOptionalContent() { }

    private static ReadOnlySpan<char> PrimaryLanguage(string tag)
    {
        int separator = tag.IndexOf('-');
        return separator < 0 ? tag.AsSpan() : tag.AsSpan(0, separator);
    }

    internal PdfOptionalContent(PdfDocument document,Dictionary<string,object> properties,PdfLayerView context)
    {
        var config=document.Dictionary(properties["/D"]);
        bool initial=config.GetValueOrDefault("/BaseState") switch
        {
            null or "/ON" or "/Unchanged" => true, "/OFF" => false,
            _ => throw new InvalidDataException("Invalid optional-content base state.")
        };
        static HashSet<string> Intents(PdfDocument doc,Dictionary<string,object> dict)
        {
            if (!dict.TryGetValue("/Intent",out var entry)) return ["/View"];
            var value=doc.Resolve(entry);
            if (value is string name) return [name];
            var names=new HashSet<string>();
            foreach (var item in (List<object>)value) names.Add((string)doc.Resolve(item));
            return names;
        }
        var intents=Intents(document,config);
        var unaffected=new List<PdfReference>();
        foreach (var group in document.ArrayValue(properties["/OCGs"]))
        {
            if (group is not PdfReference id || !_groups.TryAdd(id,initial))
                throw new InvalidDataException("Invalid optional-content group index.");
            if (!intents.Contains("/All") && !Intents(document,document.Dictionary(group)).Overlaps(intents))
                unaffected.Add(id);
        }
        Set("/ON",true);
        Set("/OFF",false);
        void Set(string key,bool value)
        {
            if (!config.TryGetValue(key,out var list)) return;
            foreach (var item in document.ArrayValue(list))
            {
                if (item is not PdfReference id || !_groups.ContainsKey(id)) throw new InvalidDataException("Undefined layer.");
                _groups[id]=value;
            }
        }
        foreach (var entry in config.TryGetValue("/AS",out var usage)?document.ArrayValue(usage):[])
        {
            var settings=document.Dictionary(entry);
            if (!Equals(settings.GetValueOrDefault("/Event"),"/View")) continue;
            var categories=document.ArrayValue(settings["/Category"]);
            if (!settings.TryGetValue("/OCGs",out var list)) continue;
            var groups=new Dictionary<PdfReference,Dictionary<string,object>>();
            foreach (var item in document.ArrayValue(list))
            {
                if (item is not PdfReference id || !_groups.ContainsKey(id)) throw new InvalidDataException("Undefined layer.");
                var group=document.Dictionary(item);
                if (group.TryGetValue("/Usage",out var usageRef)) groups[id]=document.Dictionary(usageRef);
            }
            string Text(object source)
            {
                if (document.Resolve(source) is not Memory<byte> literal) throw new InvalidDataException("Invalid optional-content text string.");
                var reader=new PdfReader(literal.ToArray(),document.Budget);
                var raw=reader.ReadString(reader.Token());
                return PdfTextField.Decode(raw);
            }
            var languages=new Dictionary<PdfReference,(string Tag,bool Preferred)>();
            if (context.Language!=null && categories.Contains("/Language"))
                foreach (var (id,usageDict) in groups)
                    if (usageDict.TryGetValue("/Language",out var language))
                    {
                        var spec=document.Dictionary(language);
                        languages[id]=(Text(spec["/Lang"]),Equals(spec.GetValueOrDefault("/Preferred"),"/ON"));
                    }
            bool exact=languages.Values.Any(x=>string.Equals(x.Tag,context.Language,StringComparison.OrdinalIgnoreCase));
            foreach (var (id,usageDict) in groups)
            {
                bool? state=null;
                foreach (var category in categories)
                {
                    if (category is not string key || !usageDict.TryGetValue(key,out var detail)) continue;
                    var spec=document.Dictionary(detail);
                    bool? recommendation=null;
                    switch (key)
                    {
                        case "/Zoom":
                            double min=spec.TryGetValue("/min",out var start)?document.Number(start):0;
                            double max=spec.TryGetValue("/max",out var end)?document.Number(end):double.PositiveInfinity;
                            recommendation=context.Zoom>=min && context.Zoom<max;
                            break;
                        case "/View" when spec.TryGetValue("/ViewState",out var v):
                            recommendation=v switch {"/ON"=>true,"/OFF"=>false,_=>throw new InvalidDataException("Invalid layer view state.")};
                            break;
                        case "/Language" when context.Language!=null:
                            var language=languages[id];
                            recommendation=exact?string.Equals(language.Tag,context.Language,StringComparison.OrdinalIgnoreCase):
                                language.Preferred && PrimaryLanguage(language.Tag).Equals(PrimaryLanguage(context.Language), StringComparison.OrdinalIgnoreCase);
                            break;
                        case "/User":
                            string? subject=spec.GetValueOrDefault("/Type") switch
                            {"/Ind"=>context.UserName,"/Ttl"=>context.Title,"/Org"=>context.Organization,_=>null};
                            if (subject!=null)
                            {
                                var name=spec["/Name"];
                                recommendation=document.Resolve(name) is List<object> names?names.Any(item=>Text(item)==subject):Text(name)==subject;
                            }
                            break;
                    }
                    if (recommendation.HasValue) state=(state??true) && recommendation.Value;
                }
                if (state.HasValue) _groups[id]=state.Value;
            }
        }
        foreach (var id in unaffected) _groups[id]=true;
    }

    internal bool Visible(PdfDocument document,object item,int depth=0)
    {
        document.Budget.Value();
        if (depth>32) throw new InvalidDataException("Optional-content nesting limit exceeded.");
        if (item is PdfReference id && _groups.TryGetValue(id,out bool on)) return on;
        var resolved=document.Resolve(item);
        if (resolved is List<object> expression)
        {
            if (expression.Count<2) throw new InvalidDataException("Empty optional-content expression.");
            bool and=Equals(expression[0],"/And");
            if (Equals(expression[0],"/Not") && expression.Count==2) return !Visible(document,expression[1],depth+1);
            if (!and && !Equals(expression[0],"/Or")) throw new InvalidDataException("Invalid optional-content expression.");
            for (int i=1;i<expression.Count;i++)
                if (Visible(document,expression[i],depth+1)!=and) return !and;
            return and;
        }
        var membership=(Dictionary<string,object>)resolved;
        if (ReferenceEquals(this, Unconfigured) && Equals(membership.GetValueOrDefault("/Type"), "/OCG"))
        {
            return !membership.TryGetValue("/Usage", out var usage) || !document.Dictionary(usage).TryGetValue("/View", out var view)
                || !Equals(document.Dictionary(view).GetValueOrDefault("/ViewState"), "/OFF");
        }
        if (!Equals(membership.GetValueOrDefault("/Type"),"/OCMD")) throw new InvalidDataException("Undefined layer.");
        if (membership.TryGetValue("/VE",out var rule)) return Visible(document,rule,depth+1);
        if (!membership.TryGetValue("/OCGs",out var groups)) return true;
        var policy=membership.GetValueOrDefault("/P")??"/AnyOn";
        if (policy is not ("/AnyOn" or "/AllOn" or "/AnyOff" or "/AllOff")) throw new InvalidDataException("Invalid layer membership policy.");
        bool all=policy is "/AllOff" or "/AllOn", desired=policy is "/AllOn" or "/AnyOn";
        if (document.Resolve(groups) is not List<object> members) return Visible(document,groups,depth+1)==desired;
        if (members.Count==0) return true;
        foreach (var member in members)
            if ((Visible(document,member,depth+1)==desired)!=all) return !all;
        return all;
    }
}
