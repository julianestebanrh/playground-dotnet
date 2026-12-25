using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Playground.App.Services;

public sealed record ParamDto(string Label, string? Doc);
public sealed record SignatureDto(string Label, string? Doc, List<ParamDto> Params);
public sealed record SignatureResult(List<SignatureDto> Signatures, int Active, int ActiveParam);

/// <summary>Signature help: the overloads of the call at the caret and which one to highlight.</summary>
public sealed partial class CodeService
{
    static readonly SymbolDisplayFormat SigFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameOnly,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeRef,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeParamsRefOut | SymbolDisplayParameterOptions.IncludeDefaultValue,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers | SymbolDisplayMiscellaneousOptions.UseAsterisksInMultiDimensionalArrays);

    public async Task<SignatureResult?> SignatureAsync(string project, string path, string text, int offset, CancellationToken ct)
    {
        var s = await BeginAsync(project, path, text, offset, ct);
        if (s is null) return null;
        try
        {
            var model = await s.Doc.GetSemanticModelAsync(ct);
            var root = await s.Doc.GetSyntaxRootAsync(ct);
            if (model is null || root is null) return null;

            var token = root.FindToken(Math.Max(0, s.Position - 1));
            for (var node = token.Parent; node is not null; node = node.Parent)
            {
                ArgumentListSyntax? args = node switch
                {
                    InvocationExpressionSyntax inv => inv.ArgumentList,
                    ObjectCreationExpressionSyntax oc => oc.ArgumentList,
                    ImplicitObjectCreationExpressionSyntax io => io.ArgumentList,
                    _ => null,
                };
                if (args is null) continue;
                if (s.Position < args.OpenParenToken.Span.End) continue; // caret before "("
                if (!args.CloseParenToken.IsMissing && s.Position > args.CloseParenToken.SpanStart) continue; // caret after ")"

                var info = model.GetSymbolInfo(node, ct);
                var group = new List<IMethodSymbol>();
                if (node is InvocationExpressionSyntax call)
                    group.AddRange(model.GetMemberGroup(call.Expression, ct).OfType<IMethodSymbol>());
                else if (info.Symbol is IMethodSymbol ctor)
                    group.AddRange(ctor.ContainingType.Constructors.Where(c => !c.IsStatic && c.DeclaredAccessibility != Accessibility.Private));
                foreach (var c in info.CandidateSymbols.OfType<IMethodSymbol>())
                    if (!group.Any(g => SymbolEqualityComparer.Default.Equals(g, c))) group.Add(c);
                if (info.Symbol is IMethodSymbol chosen && !group.Any(g => SymbolEqualityComparer.Default.Equals(g, chosen))) group.Add(chosen);
                if (group.Count == 0) return null;

                var activeParam = args.Arguments.GetSeparators().Count(sep => sep.Span.End <= s.Position);
                group = group.OrderBy(g => g.Parameters.Length).ThenBy(g => g.ToDisplayString(SigFormat), StringComparer.Ordinal).ToList();
                var sigs = group.Select(ToSignature).ToList();
                var active = info.Symbol is IMethodSymbol sel
                    ? group.FindIndex(g => SymbolEqualityComparer.Default.Equals(g, sel))
                    : BestOverload(model, group, args, activeParam, ct);
                active = Math.Max(0, active);
                return new SignatureResult(sigs, active, activeParam);
            }
            return null;
        }
        finally { s.Ctx.Gate.Release(); }
    }

    /// <summary>
    /// Picks the overload to highlight while the call is still incomplete (so the compiler has no single answer):
    /// the one whose parameters accept the arguments typed so far, preferring exact type matches, then fewer parameters.
    /// Falls back to the first overload that has room for the argument being typed.
    /// </summary>
    static int BestOverload(SemanticModel model, List<IMethodSymbol> group, ArgumentListSyntax args, int activeParam, CancellationToken ct)
    {
        var given = new List<ITypeSymbol?>();
        foreach (var a in args.Arguments)
        {
            if (a.NameColon is not null || a.Expression.IsMissing) { given.Add(null); continue; }
            given.Add(model.GetTypeInfo(a.Expression, ct).Type);
        }

        static ITypeSymbol? ParamType(IMethodSymbol m, int i)
        {
            if (i < m.Parameters.Length)
            {
                var p = m.Parameters[i];
                return p.IsParams && p.Type is IArrayTypeSymbol arr && i == m.Parameters.Length - 1 ? arr.ElementType : p.Type;
            }
            return m.Parameters.LastOrDefault() is { IsParams: true, Type: IArrayTypeSymbol last } ? last.ElementType : null;
        }

        var best = -1;
        (int Exact, int Params) bestScore = default;
        for (var i = 0; i < group.Count; i++)
        {
            var m = group[i];
            var ok = true;
            var exact = 0;
            for (var a = 0; a < given.Count && ok; a++)
            {
                var type = given[a];
                if (type is null || type.TypeKind == TypeKind.Error) continue;
                var pt = ParamType(m, a);
                if (pt is null) { ok = false; break; }
                if (HasTypeParameter(pt)) continue; // generic parameter: any argument may fit, nothing to compare
                if (SymbolEqualityComparer.Default.Equals(type, pt)) exact++;
                else if (!model.Compilation.ClassifyConversion(type, pt).IsImplicit) ok = false;
            }
            if (!ok) continue;
            if (m.Parameters.Length <= activeParam && m.Parameters.LastOrDefault()?.IsParams != true) continue;
            if (best < 0 || exact > bestScore.Exact || (exact == bestScore.Exact && m.Parameters.Length < bestScore.Params))
            {
                best = i;
                bestScore = (exact, m.Parameters.Length);
            }
        }
        return best >= 0 ? best : group.FindIndex(g => g.Parameters.Length > activeParam || g.Parameters.LastOrDefault()?.IsParams == true);
    }

    static bool HasTypeParameter(ITypeSymbol t) => t switch
    {
        ITypeParameterSymbol => true,
        IArrayTypeSymbol a => HasTypeParameter(a.ElementType),
        INamedTypeSymbol n => n.TypeArguments.Any(HasTypeParameter),
        _ => false,
    };

    static SignatureDto ToSignature(IMethodSymbol m)
    {
        var ps = m.Parameters.Select(p => new ParamDto(p.ToDisplayString(SigFormat), ParamDoc(m, p.Name))).ToList();
        var label = m.MethodKind == MethodKind.Constructor ? $"{m.ContainingType.Name}({string.Join(", ", ps.Select(p => p.Label))})" : m.ToDisplayString(SigFormat);
        return new SignatureDto(label, Summary(m), ps);
    }

    static string? Summary(ISymbol s)
    {
        var xml = s.GetDocumentationCommentXml();
        if (string.IsNullOrWhiteSpace(xml)) return null;
        try
        {
            var el = System.Xml.Linq.XDocument.Parse("<r>" + xml + "</r>").Descendants("summary").FirstOrDefault();
            return el is null ? null : System.Text.RegularExpressions.Regex.Replace(el.Value, @"\s+", " ").Trim();
        }
        catch { return null; }
    }

    static string? ParamDoc(ISymbol s, string name)
    {
        var xml = s.GetDocumentationCommentXml();
        if (string.IsNullOrWhiteSpace(xml)) return null;
        try
        {
            var el = System.Xml.Linq.XDocument.Parse("<r>" + xml + "</r>").Descendants("param").FirstOrDefault(p => (string?)p.Attribute("name") == name);
            return el is null ? null : System.Text.RegularExpressions.Regex.Replace(el.Value, @"\s+", " ").Trim();
        }
        catch { return null; }
    }
}
