using System.Collections.Generic;
using System.Globalization;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class XfaPage(float width, float height)
{
    internal Dictionary<string, object> Page { get; } = new()
    {
        ["/MediaBox"] = new List<object> { "0", "0", width.ToString("0.######", CultureInfo.InvariantCulture), height.ToString("0.######", CultureInfo.InvariantCulture) }
    };
    internal List<XfaMark> Marks { get; } = [];
}
