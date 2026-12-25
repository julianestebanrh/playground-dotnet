using System.Collections.Immutable;
using Microsoft.CodeAnalysis.Completion;
using Microsoft.CodeAnalysis.Tags;

namespace Playground.App.Services;

public sealed record CompletionItemDto(string Label, string Kind, string? Insert, string? Filter, string? Sort, bool? Pre, string? Detail, string? Suffix);
public sealed record CompletionResult(bool Ready, int Rid, int Start, int End, List<CompletionItemDto> Items);
public sealed record ResolvedItem(string? Detail, string? Documentation);

/// <summary>Completion, and the documentation of one of its items.</summary>
public sealed partial class CodeService
{
    public async Task<CompletionResult> CompleteAsync(string project, string path, string text, int offset, string? triggerChar, CancellationToken ct)
    {
        var s = await BeginAsync(project, path, text, offset, ct);
        if (s is null) return new CompletionResult(false, 0, 0, 0, []);
        try
        {
            var service = CompletionService.GetService(s.Doc);
            if (service is null) return new CompletionResult(false, 0, 0, 0, []);
            var trigger = triggerChar is { Length: 1 } ? CompletionTrigger.CreateInsertionTrigger(triggerChar[0]) : CompletionTrigger.Invoke;
            var list = await service.GetCompletionsAsync(s.Doc, s.Position, trigger, cancellationToken: ct);
            if (list.ItemsList.Count == 0) return new CompletionResult(true, 0, s.Position, s.Position, []);

            s.Ctx.LastList = list;
            s.Ctx.LastDoc = s.Doc;
            var rid = ++s.Ctx.Rid;
            var items = new List<CompletionItemDto>(list.ItemsList.Count);
            foreach (var item in list.ItemsList)
            {
                var insert = item.Properties.TryGetValue("InsertionText", out var ins) && ins != item.DisplayText ? ins : null;
                items.Add(new CompletionItemDto(
                    item.DisplayText,
                    KindOf(item.Tags),
                    insert,
                    item.FilterText != item.DisplayText ? item.FilterText : null,
                    item.SortText != item.DisplayText ? item.SortText : null,
                    item.Rules.MatchPriority == MatchPriority.Preselect ? true : null,
                    string.IsNullOrEmpty(item.InlineDescription) ? null : item.InlineDescription,
                    string.IsNullOrEmpty(item.DisplayTextSuffix) ? null : item.DisplayTextSuffix));
            }
            return new CompletionResult(true, rid, list.Span.Start, list.Span.End, items);
        }
        finally { s.Ctx.Gate.Release(); }
    }

    /// <summary>Lazily fetches the documentation of one item of the last completion list.</summary>
    public async Task<ResolvedItem?> ResolveAsync(string project, int rid, int index, CancellationToken ct)
    {
        var ctx = Context(project);
        await ctx.Gate.WaitAsync(ct);
        try
        {
            if (ctx.Rid != rid || ctx.LastList is null || ctx.LastDoc is null || index < 0 || index >= ctx.LastList.ItemsList.Count) return null;
            var service = CompletionService.GetService(ctx.LastDoc);
            if (service is null) return null;
            var d = await service.GetDescriptionAsync(ctx.LastDoc, ctx.LastList.ItemsList[index], ct);
            var textDesc = d?.Text;
            if (string.IsNullOrWhiteSpace(textDesc)) return null;
            var nl = textDesc.IndexOf('\n');
            return nl < 0 ? new ResolvedItem(textDesc.Trim(), null) : new ResolvedItem(textDesc[..nl].Trim(), textDesc[(nl + 1)..].Trim());
        }
        finally { ctx.Gate.Release(); }
    }

    static string KindOf(ImmutableArray<string> tags)
    {
        foreach (var t in tags)
        {
            switch (t)
            {
                case WellKnownTags.Method or WellKnownTags.ExtensionMethod: return "method";
                case WellKnownTags.Class or WellKnownTags.Delegate: return "class";
                case WellKnownTags.Structure: return "struct";
                case WellKnownTags.Interface: return "interface";
                case WellKnownTags.Enum: return "enum";
                case WellKnownTags.EnumMember: return "enummember";
                case WellKnownTags.Property: return "property";
                case WellKnownTags.Field: return "field";
                case WellKnownTags.Constant: return "constant";
                case WellKnownTags.Event: return "event";
                case WellKnownTags.Local or WellKnownTags.Parameter or WellKnownTags.RangeVariable: return "variable";
                case WellKnownTags.Keyword: return "keyword";
                case WellKnownTags.Namespace or WellKnownTags.Module: return "module";
                case WellKnownTags.TypeParameter: return "typeparameter";
                case WellKnownTags.Snippet: return "snippet";
            }
        }
        return "text";
    }
}
