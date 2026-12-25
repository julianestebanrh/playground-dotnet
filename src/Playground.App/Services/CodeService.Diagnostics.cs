using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Playground.App.Services;

public sealed record DiagnosticDto(string Sev, string Code, string Msg, int L1, int C1, int L2, int C2);

/// <summary>The errors and warnings of the edited file.</summary>
public sealed partial class CodeService
{
    public async Task<List<DiagnosticDto>?> DiagnosticsAsync(string project, string path, string text, CancellationToken ct)
    {
        var s = await BeginAsync(project, path, text, 0, ct);
        if (s is null) return null;
        try
        {
            var model = await s.Doc.GetSemanticModelAsync(ct);
            var tree = await s.Doc.GetSyntaxTreeAsync(ct);
            if (model is null || tree is null) return null;

            var result = new List<DiagnosticDto>();
            var seen = new HashSet<(string, TextSpan)>();
            foreach (var d in tree.GetDiagnostics(ct).Concat(model.GetDiagnostics(cancellationToken: ct)))
            {
                if (d.Severity is not (DiagnosticSeverity.Error or DiagnosticSeverity.Warning)) continue;
                if (!seen.Add((d.Id, d.Location.SourceSpan))) continue; // syntax errors are reported by both sources
                var span = d.Location.GetLineSpan().Span;
                result.Add(new DiagnosticDto(d.Severity == DiagnosticSeverity.Error ? "error" : "warning", d.Id, d.GetMessage(),
                    span.Start.Line + 1, span.Start.Character + 1, span.End.Line + 1, Math.Max(span.End.Character + 1, span.Start.Character + 2)));
                if (result.Count >= 200) break;
            }
            return result;
        }
        finally { s.Ctx.Gate.Release(); }
    }
}
