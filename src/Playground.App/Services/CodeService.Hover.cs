using System.Text;
using Microsoft.CodeAnalysis.QuickInfo;

namespace Playground.App.Services;

public sealed record HoverResult(int Start, int End, string Markdown);

/// <summary>Hover: Roslyn's quick info as Markdown.</summary>
public sealed partial class CodeService
{
    public async Task<HoverResult?> HoverAsync(string project, string path, string text, int offset, CancellationToken ct)
    {
        var s = await BeginAsync(project, path, text, offset, ct);
        if (s is null) return null;
        try
        {
            var service = QuickInfoService.GetService(s.Doc);
            if (service is null) return null;
            var qi = await service.GetQuickInfoAsync(s.Doc, s.Position, ct);
            if (qi is null) return null;

            var md = new StringBuilder();
            foreach (var section in qi.Sections)
            {
                var t = section.Text;
                if (string.IsNullOrWhiteSpace(t)) continue;
                if (section.Kind == QuickInfoSectionKinds.Description) md.Append("```csharp\n").Append(t.Trim()).Append("\n```\n");
                else md.Append(t.Trim()).Append("\n\n");
            }
            return md.Length == 0 ? null : new HoverResult(qi.Span.Start, qi.Span.End, md.ToString().TrimEnd());
        }
        finally { s.Ctx.Gate.Release(); }
    }
}
