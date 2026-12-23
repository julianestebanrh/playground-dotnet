using System.Collections.Immutable;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Text;

namespace Playground.App.Services;

/// <summary>A replacement in 1-based editor coordinates.</summary>
public sealed record TextEditDto(int L1, int C1, int L2, int C2, string Text);
public sealed record FixDto(string Title, List<TextEditDto> Edits);

/// <summary>Source edits: format the document and apply Roslyn's own code fixes.</summary>
public sealed partial class CodeService
{
    const int MaxFixes = 12;

    /// <summary>
    /// Roslyn's C# code fix providers (add using, implement interface, implement abstract members, …). They are found by
    /// their export attribute; the few that need imported services have no parameterless constructor and are left out.
    /// </summary>
    static readonly Lazy<ImmutableArray<CodeFixProvider>> Fixers = new(() =>
    {
        var list = ImmutableArray.CreateBuilder<CodeFixProvider>();
        foreach (var name in new[] { "Microsoft.CodeAnalysis.Features", "Microsoft.CodeAnalysis.CSharp.Features", "Microsoft.CodeAnalysis.Workspaces", "Microsoft.CodeAnalysis.CSharp.Workspaces" })
        {
            Type?[] types;
            try { types = Assembly.Load(name).GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types; }
            foreach (var type in types)
            {
                if (type is null || type.IsAbstract || !typeof(CodeFixProvider).IsAssignableFrom(type)) continue;
                if (type.GetCustomAttribute<ExportCodeFixProviderAttribute>()?.Languages.Contains(LanguageNames.CSharp) != true) continue;
                if (type.GetConstructor(Type.EmptyTypes) is not { } ctor) continue;
                try { list.Add((CodeFixProvider)ctor.Invoke(null)); }
                catch (TargetInvocationException) { }
            }
        }
        return list.ToImmutable();
    });

    public async Task<List<TextEditDto>?> FormatAsync(string project, string path, string text, CancellationToken ct)
    {
        var s = await BeginAsync(project, path, text, 0, ct);
        if (s is null) return null;
        try { return await EditsAsync(s.Doc, await Formatter.FormatAsync(s.Doc, cancellationToken: ct), s.Text, ct); }
        finally { s.Ctx.Gate.Release(); }
    }

    /// <summary>Fixes for the compiler errors and warnings that touch the given span.</summary>
    public async Task<List<FixDto>?> FixesAsync(string project, string path, string text, int start, int end, CancellationToken ct)
    {
        var s = await BeginAsync(project, path, text, start, ct);
        if (s is null) return null;
        try
        {
            var model = await s.Doc.GetSemanticModelAsync(ct);
            if (model is null) return null;
            var span = TextSpan.FromBounds(s.Position, Math.Clamp(end, s.Position, s.Text.Length));
            var diagnostics = model.GetDiagnostics(cancellationToken: ct)
                .Where(d => d.Location.IsInSource && d.Location.SourceSpan.IntersectsWith(span))
                .Take(8).ToList();

            var actions = new List<CodeAction>();
            foreach (var diagnostic in diagnostics)
                foreach (var fixer in Fixers.Value)
                {
                    try
                    {
                        if (!fixer.FixableDiagnosticIds.Contains(diagnostic.Id)) continue;
                        await fixer.RegisterCodeFixesAsync(new CodeFixContext(s.Doc, diagnostic, (action, _) => actions.AddRange(Leaves(action)), ct));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { /* one broken provider must not hide the others */ }
                }

            var fixes = new List<FixDto>();
            // Adding the missing using is what people want nine times out of ten, so it goes first.
            foreach (var action in actions.OrderBy(a => a.Title.StartsWith("using ", StringComparison.Ordinal) ? 0 : 1))
            {
                if (fixes.Count >= MaxFixes) break;
                if (fixes.Any(f => f.Title == action.Title)) continue;
                try
                {
                    var apply = (await action.GetOperationsAsync(ct)).OfType<ApplyChangesOperation>().FirstOrDefault();
                    if (apply is null) continue;
                    // Only fixes that stay inside this file: the editor cannot preview or undo changes elsewhere.
                    var changes = apply.ChangedSolution.GetChanges(s.Doc.Project.Solution).GetProjectChanges().ToList();
                    if (changes.Any(c => c.GetAddedDocuments().Any() || c.GetChangedDocuments().Any(id => id != s.Doc.Id))) continue;
                    if (apply.ChangedSolution.GetDocument(s.Doc.Id) is not { } changed) continue;
                    var edits = await EditsAsync(s.Doc, changed, s.Text, ct);
                    if (edits.Count > 0) fixes.Add(new FixDto(action.Title, edits));
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { }
            }
            return fixes;
        }
        finally { s.Ctx.Gate.Release(); }
    }

    static IEnumerable<CodeAction> Leaves(CodeAction action) =>
        action.NestedActions.IsDefaultOrEmpty ? [action] : action.NestedActions.SelectMany(Leaves);

    static async Task<List<TextEditDto>> EditsAsync(Document before, Document after, SourceText text, CancellationToken ct) =>
        (await after.GetTextChangesAsync(before, ct)).Select(change =>
        {
            var lines = text.Lines.GetLinePositionSpan(change.Span);
            return new TextEditDto(lines.Start.Line + 1, lines.Start.Character + 1, lines.End.Line + 1, lines.End.Character + 1, change.NewText ?? "");
        }).ToList();
}
