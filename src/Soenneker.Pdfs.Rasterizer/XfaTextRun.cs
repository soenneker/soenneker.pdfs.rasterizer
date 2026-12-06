using System.Collections.Generic;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed record XfaTextRun(float X, float Y, float Size, int Color, Dictionary<string, object> Font, string Text, float ClipX, float ClipY, float ClipWidth, float ClipHeight)
    : XfaMark(X, Y);
